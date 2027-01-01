using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// ADR-034 consumer migration: period-correct cash-flow generation. A schedule row takes the terms that
/// were valid at its accrual start (as known now), so a back-dated coupon correction changes the rows it
/// covers and leaves earlier rows on the terms that applied to them.
/// </summary>
public sealed partial class SecurityMasterCashFlowService
{
    /// <summary>Refusal code when a term change cannot be composed into one period-correct schedule.</summary>
    public const string ValidTimeCompositionUnsupportedCode = "ValidTimeCompositionUnsupported";

    /// <summary>
    /// Recomposes a calculated projection from the security's valid-time term periods. Returns
    /// <paramref name="latestProjection"/> unchanged when no timeline is available. A single
    /// economic period adds only coverage evidence, even after identifier-only amendments.
    /// </summary>
    internal async Task<StructuredCashFlowProjectionDto> ComposeValidTimeProjectionAsync(
        SecurityDetailDto latest,
        StructuredCashFlowProjectionDto latestProjection,
        DateTimeOffset asOf,
        Func<SecurityDetailDto, StructuredCashFlowProjectionDto> project,
        CancellationToken ct)
    {
        if (_validTime is null)
            return latestProjection;

        var timeline = await _validTime.GetTimelineAsync(latest.SecurityId, knownAt: null, ct).ConfigureAwait(false);
        var periods = MergeEconomicallyEqualPeriods(timeline);
        if (periods.Count == 0)
            return latestProjection;
        if (periods.Any(period => !string.Equals(period.Definition.Currency.Trim(), latest.Currency.Trim(), StringComparison.OrdinalIgnoreCase)))
            return Refuse(latestProjection, $"{ValidTimeCompositionUnsupportedCode}: the security currency changes between term periods. FX conversion is not inferred.");
        if (periods.Count == 1)
            return WithCoverage(latestProjection, periods[0].ValidFrom);

        var projections = new List<(SecurityTermsValidTimeSegment Period, StructuredCashFlowProjectionDto Projection, DateOnly? ScalarDate)>(periods.Count);
        foreach (var period in periods)
        {
            // The period carrying the projection row's version keeps the projection row itself, so its
            // terms are read exactly as the single-terms path reads them.
            var detail = period.StreamVersion == latest.Version
                ? latest
                : SecurityMasterValidTimeQuery.ToDetail(period.Definition);
            var periodProjection = project(detail);
            if (periodProjection.BlockedReason is { } blocked)
            {
                return Refuse(latestProjection,
                    $"The terms valid from {period.ValidFrom:yyyy-MM-dd} (version {period.StreamVersion}) cannot be projected: {blocked}",
                    periodProjection.Blocker);
            }

            // TermsUsed contains the scalar value but its effective date lives on this revision's detail.
            var scalarDate = periodProjection.TermsUsed?.CurrentFactor is null ? null : SecurityPrincipalBalance.ReadScalarFactorDate(detail);
            projections.Add((period, periodProjection, scalarDate));
        }

        if (projections.Select(static item => item.Projection.StripKind).Distinct().Skip(1).Any())
            return Refuse(latestProjection, $"{ValidTimeCompositionUnsupportedCode}: the strip kind changes between term periods, so one schedule would mix a strip's leg with the pool's.");

        // Whole-row selection cannot undo an old maturity redemption or rescale a
        // hypothetical per-100 schedule to actual principal from another period.
        var terms = projections.Select(item => item.Projection.TermsUsed).OfType<StructuredCashFlowTerms>().ToArray();
        if (terms.Select(t => t.MaturityDate).Distinct().Skip(1).Any())
            return Refuse(latestProjection, $"{ValidTimeCompositionUnsupportedCode}: a maturity change requires reconciliation of principal repayments.");
        if (terms.Select(UsesNormalizedBasis).Distinct().Skip(1).Any())
            return Refuse(latestProjection, $"{ValidTimeCompositionUnsupportedCode}: actual and normalized per-100 amounts cannot be combined.");

        var governing = projections.LastOrDefault(item => item.Period.ValidFrom <= asOf);
        if (governing.Projection is null)
            governing = projections[0];

        // A subsequent version projects its own opening balance. A missing prior
        // repayment in that version can silently re-issue principal already selected
        // from an older version, even if all the interest periods line up.
        var selectedRows = new List<StructuredCashFlowScheduleEntry>();
        DateOnly? earnedThrough = null;
        StructuredCashFlowTerms? previous = null;
        DateOnly? previousScalarDate = null;
        foreach (var (period, projection, scalarDate) in projections)
        {
            if (previous is not null && projection.TermsUsed is { } next
                && !HasCompatiblePrincipalHistory(previous, next, previousScalarDate, scalarDate, period.ValidFrom, earnedThrough))
                return Refuse(latestProjection, $"{ValidTimeCompositionUnsupportedCode}: principal or notional history differs at the term boundary on {period.ValidFrom:yyyy-MM-dd}. Reconcile prior repayments and factors first.");

            previous = projection.TermsUsed;
            previousScalarDate = scalarDate;
            foreach (var row in projection.Schedule)
            {
                if (!Covers(projections, period, RowKey(row)))
                    continue;
                // Only the governing revision's evidence can accompany the result.
                // Losing a declared row's evidence would bypass the ledger gate.
                if ((projection.ScheduleEvidence is null) != (governing.Projection.ScheduleEvidence is null))
                    return Refuse(latestProjection, $"{ValidTimeCompositionUnsupportedCode}: declared and undeclared schedule evidence cannot be combined.");
                selectedRows.Add(row);
                // One coupon can span several revisions. Only a selected coupon extends
                // the principal history that later versions must preserve.
                if ((row.InterestSegments is { Count: > 0 } || projection.ScheduleEvidence is not null)
                    && row.InterestAccrualEnd is { } end
                    && (earnedThrough is null || end > earnedThrough))
                    earnedThrough = end;
            }
        }

        // A composed leg exposes one direction, rate kind and rate source for its entire schedule.
        // Joining solely by ID could present a payable as a receivable after an amendment.
        var firstLegs = LegSignatures(projections[0].Projection);
        if (firstLegs.Select(static leg => leg.LegId).Distinct(StringComparer.Ordinal).Count() != firstLegs.Length
            || projections.Skip(1).Any(item => !firstLegs.SequenceEqual(LegSignatures(item.Projection))))
        {
            return Refuse(latestProjection,
                $"{ValidTimeCompositionUnsupportedCode}: the legs differ between term periods or have ambiguous IDs, so their rows cannot be joined into one schedule.");
        }

        var schedule = selectedRows.OrderBy(static row => row.PeriodDate).ToArray();

        var legSchedules = governing.Projection.LegSchedules is { Count: > 0 } governingLegs
            ? governingLegs
                .Select(leg => leg with
                {
                    Schedule = projections
                        .SelectMany(item => (item.Projection.LegSchedules ?? [])
                            .Where(candidate => string.Equals(candidate.LegId, leg.LegId, StringComparison.Ordinal))
                            .SelectMany(candidate => candidate.Schedule)
                            .Where(row => Covers(projections, item.Period, RowKey(row))))
                        .OrderBy(static row => row.PeriodDate)
                        .ToArray()
                })
                .ToArray()
            : governing.Projection.LegSchedules;

        // An amendment can move the coupon grid. Selecting whole rows by accrual start
        // must not count part of a year twice or silently skip part of it.
        if (legSchedules is { Count: > 0 })
        {
            foreach (var leg in legSchedules)
            {
                var governingLeg = governing.Projection.LegSchedules!.Single(candidate => candidate.LegId == leg.LegId);
                if (Discontinuity(leg.Schedule, governingLeg.Schedule, asOf) is { } reason)
                    return Refuse(latestProjection, $"{ValidTimeCompositionUnsupportedCode}: leg '{leg.LegId}' {reason}");
            }

            // The net schedule has only payment dates. For a multi-leg structure, first
            // select each leg's earned periods, then net those same amounts by payment date.
            // A declared bond coupon keeps its measured row and fixing evidence intact.
            if (legSchedules.Count > 1 || governing.Projection.Schedule.All(static row => row.InterestAccrualStart is null))
            {
                schedule = legSchedules.Count == 1 || legSchedules.All(static leg => leg.Direction is not null)
                    ? BuildNetSchedule(legSchedules)
                        .Select(static row => row with { RowVersion = SecurityCashFlowScheduleRowCodec.CurrentVersion }).ToArray()
                    : [];
            }
        }
        else if (schedule.Sum(row => row.PrincipalAmount) != governing.Projection.Schedule.Sum(row => row.PrincipalAmount))
        {
            // Amendments can change payment dates but cannot change the amount owed at the cutoff.
            return Refuse(latestProjection, $"{ValidTimeCompositionUnsupportedCode}: composed principal differs from the remaining principal of the governing terms.");
        }
        else if (Discontinuity(schedule, governing.Projection.Schedule, asOf) is { } reason)
        {
            return Refuse(latestProjection, $"{ValidTimeCompositionUnsupportedCode}: {reason}");
        }

        var factorSchedule = governing.Projection.FactorSchedule is null
            ? null
            : projections
                .SelectMany(item => (item.Projection.FactorSchedule ?? [])
                    .Where(row => Covers(projections, item.Period, row.AsOfDate)))
                .OrderBy(static row => row.AsOfDate)
                .ToArray();

        return WithCoverage(governing.Projection with
        {
            Schedule = schedule,
            LegSchedules = legSchedules,
            FactorSchedule = factorSchedule,
            TermsPeriods = projections
                .Select(static item => new StructuredCashFlowTermsPeriod(item.Period.StreamVersion, item.Period.ValidFrom, item.Period.ValidTo))
                .ToArray()
        }, periods[0].ValidFrom);
    }

    private static bool HasCompatiblePrincipalHistory(StructuredCashFlowTerms previous,
        StructuredCashFlowTerms next, DateOnly? previousScalarDate, DateOnly? nextScalarDate,
        DateTimeOffset boundary, DateOnly? earnedThrough)
    {
        bool Earlier(DateOnly date) => UtcStart(date) < boundary;
        // An earned coupon belongs to the terms at its start, including any paydown
        // on its last day. Mixing in another version's principal inside that interval can
        // pay twice even when the two versions agree on the closing factor.
        bool InPriorCoupon(DateOnly date) => Earlier(date) || date <= earnedThrough;
        if (previousScalarDate != nextScalarDate
            && (previousScalarDate is null || nextScalarDate is null
                || InPriorCoupon(previousScalarDate.Value) || InPriorCoupon(nextScalarDate.Value)))
            return false;
        // An issue-date amendment can exclude a previously paid installment even
        // when the two versions retain identical raw schedule rows.
        IEnumerable<StructuredPrincipalScheduleEntry> Payments(StructuredCashFlowTerms terms)
            => (terms.PrincipalSchedule ?? []).Where(p => p.PaymentDate >= (terms.IssueDate ?? DateOnly.MinValue)
                    && p.PaymentDate <= terms.MaturityDate && InPriorCoupon(p.PaymentDate))
                .OrderBy(p => p.PaymentDate).ThenBy(p => p.Amount);
        IEnumerable<StructuredFactorScheduleEntry> Factors(StructuredCashFlowTerms terms)
            => terms.FactorSchedule.Where(f => InPriorCoupon(f.AsOfDate)).OrderBy(f => f.AsOfDate);
        if (previous.PrincipalFace != next.PrincipalFace || previous.CurrentFactor != next.CurrentFactor
            || !Payments(previous).SequenceEqual(Payments(next)) || !Factors(previous).SequenceEqual(Factors(next)))
            return false;

        foreach (var leg in previous.Legs ?? [])
        {
            var replacement = next.Legs?.FirstOrDefault(l => l.LegId == leg.LegId);
            if (replacement is null)
                continue; // a changed set of IDs is refused by the leg-signature check
            if (leg.Notional != replacement.Notional || leg.ExchangesPrincipal != replacement.ExchangesPrincipal
                || !(leg.NotionalSchedule ?? []).Where(step => Earlier(step.EffectiveDate)).OrderBy(step => step.EffectiveDate)
                    .SequenceEqual((replacement.NotionalSchedule ?? []).Where(step => Earlier(step.EffectiveDate)).OrderBy(step => step.EffectiveDate)))
                return false;
        }
        return true;
    }

    private static string? Discontinuity(IReadOnlyList<StructuredCashFlowScheduleEntry> rows,
        IReadOnlyList<StructuredCashFlowScheduleEntry> governingRows, DateTimeOffset asOf)
    {
        // Prior payments may already have been filtered by the projection cutoff. A
        // governing accrual spanning today must still be covered by a selected interval.
        var date = DateOnly.FromDateTime(asOf.UtcDateTime);
        if (governingRows.Any(row => row.InterestAccrualStart <= date && date < row.InterestAccrualEnd)
            && !rows.Any(row => row.InterestAccrualStart <= date && date < row.InterestAccrualEnd))
            return $"the composed accrual schedule has no interval covering {date:yyyy-MM-dd}.";

        DateOnly? previousEnd = null;
        foreach (var row in rows)
        {
            if ((row.InterestAccrualStart ?? row.UnadjustedStart) is not { } start
                || (row.InterestAccrualEnd ?? row.UnadjustedEnd) is not { } end)
                continue;

            if (previousEnd is { } prior && start != prior)
                return $"accrual ending {prior:yyyy-MM-dd} is followed by one starting {start:yyyy-MM-dd}. A stub schedule is required.";
            previousEnd = end;
        }

        return null;
    }

    private static StructuredCashFlowProjectionDto WithCoverage(StructuredCashFlowProjectionDto projection, DateTimeOffset firstValidFrom)
    {
        if (projection.BlockedReason is not null)
            return projection;

        var rows = projection.LegSchedules is { Count: > 0 } legs
            ? legs.SelectMany(static leg => leg.Schedule)
            : projection.Schedule;
        DateOnly? earliest = null;
        var before = 0;
        foreach (var row in rows)
        {
            var date = RowKey(row);
            if (earliest is null || date < earliest)
                earliest = date;
            if (UtcStart(date) < firstValidFrom)
                before++;
        }
        return projection with { TermsCoverage = new(firstValidFrom, earliest, before) };
    }

    private static DateTimeOffset UtcStart(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>
    /// Joins consecutive periods whose economic content is identical, so an amendment that only added
    /// identifiers does not split the schedule. The joined period keeps the earlier valid-from and the
    /// later state.
    /// </summary>
    internal static IReadOnlyList<SecurityTermsValidTimeSegment> MergeEconomicallyEqualPeriods(
        IReadOnlyList<SecurityTermsValidTimeSegment> timeline)
    {
        var merged = new List<SecurityTermsValidTimeSegment>(timeline.Count);
        foreach (var segment in timeline.OrderBy(static item => item.ValidFrom))
        {
            if (merged.Count > 0 && SecurityTermsValidTime.EconomicallyEqual(merged[^1].Definition, segment.Definition))
            {
                merged[^1] = segment with { ValidFrom = merged[^1].ValidFrom };
                continue;
            }

            merged.Add(segment);
        }

        return merged;
    }

    private static (string LegId, CashFlowLegDirection? Direction, CashFlowLegRateKind RateKind, string? RateSource)[] LegSignatures(
        StructuredCashFlowProjectionDto projection)
        => (projection.LegSchedules ?? [])
            .OrderBy(static leg => leg.LegId, StringComparer.Ordinal)
            .Select(static leg => (leg.LegId, leg.Direction, leg.RateKind, leg.RateSource))
            .ToArray();

    /// <summary>A row belongs to the period valid at its accrual start: a mid-period change applies from the next period.</summary>
    private static DateOnly RowKey(StructuredCashFlowScheduleEntry row)
        => row.InterestAccrualStart ?? row.UnadjustedStart ?? DateOnly.FromDateTime(row.PeriodDate.UtcDateTime);

    /// <summary>
    /// True when <paramref name="date"/> belongs to <paramref name="period"/>. Dates before the first
    /// valid-from belong to the first period: a security created after its issue date has no earlier
    /// terms, so its earliest recorded terms apply to its earliest rows.
    /// </summary>
    private static bool Covers(
        IReadOnlyList<(SecurityTermsValidTimeSegment Period, StructuredCashFlowProjectionDto Projection, DateOnly? ScalarDate)> projections,
        SecurityTermsValidTimeSegment period,
        DateOnly date)
    {
        var instant = UtcStart(date);
        return period.Covers(instant)
               || (ReferenceEquals(period, projections[0].Period) && instant < period.ValidFrom);
    }

    private static StructuredCashFlowProjectionDto Refuse(
        StructuredCashFlowProjectionDto latestProjection, string reason, SecurityCashFlowBlockerDto? blocker = null)
        => latestProjection with
        {
            Schedule = [],
            LegSchedules = null,
            FactorSchedule = null,
            TermsPeriods = null,
            TermsCoverage = null,
            BlockedReason = reason,
            Blocker = blocker
        };
}
