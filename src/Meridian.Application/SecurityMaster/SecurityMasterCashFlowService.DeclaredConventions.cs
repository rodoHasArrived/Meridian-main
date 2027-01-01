using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// The declared mode of the calculated projection (ADR-025): a record whose declared schedule
/// conventions <see cref="ScheduleSpecFactory"/> maps to a <see cref="ScheduleSpec"/> projects the
/// periods <see cref="ScheduleGenerator"/> generates, accrues each through
/// <see cref="ScheduleDayCount"/> with its period context, and carries
/// <see cref="StructuredCashFlowScheduleEvidence"/>. Coupon, face, factor and day count still come
/// from <see cref="StructuredCashFlowTermsResolver"/>. Explicit principal rows retain their cash
/// dates; otherwise principal follows the bullet, sinker and asserted-bullet rules of the legacy walk.
/// </summary>
/// <remarks>
/// Nothing here throws for a declared spec, and nothing re-evaluates the grid date that would close a
/// schedule: a spec the kernel refuses blocks the projection with the kernel's reason.
/// </remarks>
public sealed partial class SecurityMasterCashFlowService
{
    private const string DeclaredContractualPrincipalReason =
        "Declared contractual principal could not be projected: ";

    private const string DeclaredDayCountReason =
        "Declared schedule conventions need a recognized dayCount to compute interest";

    private const string DeclaredKernelReason = "Declared schedule could not be generated: ";

    private const string DeclaredLevelReason =
        "Declared couponCashBasis 'Level' needs a periodic paymentFrequency.";

    private const string DeclaredInterestReason = "Declared schedule interest could not be computed: ";

    // The block's closed vocabularies, which ScheduleSpecFactory has already checked exactly against
    // the block schema; an absent member keeps the legacy reading (couponRateUnit is read by
    // RateUnitNormalizer).
    private const string LevelCouponCashBasis = "Level";

    // The evidence purpose of the calendar Business/252 counts business days on, which the kernel does
    // not record because the day count reads the spec's calendar directly.
    private const string DayCountCalendarPurpose = "DayCount";

    private enum DeclaredPrincipalModel { Legacy, FromIssueV11, Reconciled }

    private static bool UsesReconciledPrincipal(SecurityDetailDto security, StructuredCashFlowTerms terms)
        // A dated zero is payoff evidence even when it is the only publication. A
        // standalone nonzero current balance still uses the existing as-of model.
        => (terms.HasFactorSchedule || terms.HasPrincipalSchedule
                || (terms.CurrentFactor == 0m && SecurityPrincipalBalance.ReadScalarFactorDate(security).HasValue))
            && !terms.HasLegs
            && SecurityAssetClassCatalog.GetOrDefault(security.AssetClass).CarriesBondCouponStructure
            && SecurityVersionedTerms.ReadDeclaredScheduleConventions(security.AssetClass, security.AssetSpecificTerms).Status
                == SecurityDeclaredConventionsStatus.Declared;

    private static StructuredCashFlowProjectionDto BuildDeclaredProjection(
        SecurityDetailDto security,
        StructuredCashFlowSourceKind sourceKind,
        StructuredCashFlowScenario scenario,
        StructuredCashFlowStaleness staleness,
        DateTimeOffset? sourceLastUpdatedUtc,
        DateTimeOffset asOf,
        DateOnly asOfDate,
        StructuredCashFlowTerms terms,
        DeclaredScheduleResolution declared,
        decimal principalBasis,
        bool hasContractualPrincipal,
        bool assertedBulletSchedule, bool unifiedEconomics, bool rejectNegativeInterest, DeclaredPrincipalModel principalModel)
    {
        StructuredCashFlowProjectionDto Empty(string? reason = null) => new(
            security.SecurityId, sourceKind, scenario, asOf, [], staleness, sourceLastUpdatedUtc, terms.FactorSchedule, terms, BlockedReason: reason);

        var block = declared.Conventions;
        var spec = declared.Spec!;
        if (terms.PrincipalFace is not > 0m && terms.PrincipalSchedule is { Count: > 0 } principalRows
            && principalRows.Any(row => row.PaymentDate >= spec.EffectiveDate && row.PaymentDate <= spec.TerminationDate))
        {
            return Empty(DeclaredContractualPrincipalReason + "dated amounts require a retained principal basis; normalized 100 is not contractual face.");
        }

        // A dated factor includes payments on that date. The cash schedule still owes them.
        var fromIssue = principalModel != DeclaredPrincipalModel.Legacy;
        var principalFrom = fromIssue ? spec.EffectiveDate : asOfDate;
        var opening = SecurityPrincipalBalance.Calculate(security, terms, principalFrom, includeDatedScalar: fromIssue);
        var openingOutstanding = opening.Schedule;
        if (fromIssue)
        {
            if (BondPrincipalEvidence.MissingInput(security, terms, principalFrom) is { } missing)
                return Empty(DeclaredContractualPrincipalReason + missing);
            if (terms.PrincipalSchedule?.Any(row => row.PaymentDate == principalFrom && row.Amount > 0m) == true
                && DeclaredFactors(security, terms, fromIssue).Any(point => point.Date == principalFrom))
                return Empty(DeclaredContractualPrincipalReason + "an opening factor and payment on the issue date require a separate pre-payment balance.");
            if (!hasContractualPrincipal && (sourceKind == StructuredCashFlowSourceKind.CalculatedSinker && !assertedBulletSchedule
                || principalModel == DeclaredPrincipalModel.FromIssueV11
                    && DeclaredFactors(security, terms, fromIssue).Any(point => point.Date > principalFrom && point.Date <= spec.TerminationDate
                    && RoundCash(principalBasis * point.Factor) != openingOutstanding)))
                return Empty(DeclaredContractualPrincipalReason + "dated factors require matching contractual principal payments.");
        }

        // 2. The coupon reads through the shared normalizer: the declared couponRateUnit, then the
        // field's declared default (SCH-DEF-003, review D10 slice 4). Without either the projection is
        // blocked; the retired heuristic read a coupon at or below 1 as a fraction.
        var coupon = terms.CouponRate.GetValueOrDefault();
        var couponField = SecurityRateFieldUnits.CouponFieldKey(security.AssetClass);
        var couponRead = RateUnitNormalizer.Normalize(security.AssetClass, couponField, coupon,
            RateUnitNormalizer.ParseCouponRateUnit(block.CouponRateUnit));
        if (!couponRead.TryGetFraction(out var couponFraction))
        {
            return Empty(RateUnitNormalizer.DescribeRefusal(couponRead, security.AssetClass, couponField));
        }

        var annualRate = couponFraction + ScenarioRateShift(scenario);
        if (annualRate < 0m)
        {
            if (rejectNegativeInterest)
                return Empty(SecurityInterestSupport.NegativeInterestReason) with { Blocker = SecurityInterestSupport.NegativeInterestBlocker };
            // Frozen v1/v2 receipt replay retains its original arithmetic.
            annualRate = 0m;
        }

        // 3. A Level coupon pays rate / periods-per-year on each regular period; otherwise every period
        // accrues by its day-count fraction.
        var levelBasis = block.CouponCashBasis == LevelCouponCashBasis;

        // 4. Interest needs a recognized day count; the Actual/365 fallback is never assumed.
        var dayCount = DayCountConvention.Unknown;
        if (annualRate > 0m
            && (!DayCountConventions.TryParse(terms.DayCountConvention, out dayCount) || dayCount == DayCountConvention.Unknown))
        {
            return Empty(string.IsNullOrWhiteSpace(terms.DayCountConvention)
                ? $"{DeclaredDayCountReason}; the record carries none."
                : $"{DeclaredDayCountReason}; '{terms.DayCountConvention}' is not one.");
        }

        // 5. The kernel's refusal blocks the projection, including the period bound a far-dated or
        // perpetual-sentinel maturity reaches (SCH-DEF-010).
        var schedule = ScheduleGenerator.Generate(spec);
        if (!schedule.Succeeded)
        {
            return Empty(DeclaredKernelReason + schedule.Failure.Message);
        }

        // Redemption follows the generated cash date. Reconcile the whole path before filtering any rows.
        DeclaredPrincipalHistory? history = null;
        if (principalModel == DeclaredPrincipalModel.Reconciled)
        {
            if (ReconcileDeclaredPrincipal(security, terms, schedule, opening, asOfDate, out history) is { } reason)
                return Empty(DeclaredContractualPrincipalReason + reason);
            openingOutstanding = history!.Opening;
        }

        // 6. Periods paying before the projection's as-of date (today for GetProjectionAsync) are
        // dropped, on their payment dates.
        var periods = schedule.Periods
            .Where(period => period.PaymentDate >= asOfDate)
            .ToArray();
        if (periods.Length == 0 && !hasContractualPrincipal)
        {
            return Empty();
        }

        // 7. A Term period (AtMaturity, SCH-DEF-001) has no periods per year to divide a Level coupon by.
        if (levelBasis && annualRate > 0m && spec.Tenor.Unit == ScheduleTenorUnit.Term)
        {
            return Empty(DeclaredLevelReason);
        }

        if (hasContractualPrincipal)
        {
            if (!TryBuildDeclaredPrincipalEntries(security, terms, schedule, periods, principalFrom,
                principalBasis, openingOutstanding, annualRate, dayCount, levelBasis,
                out var principalEntries, out var principalBusiness252Windows, out var principalRefusal, unifiedEconomics, fromIssue, history))
            {
                return Empty(DeclaredContractualPrincipalReason + principalRefusal);
            }
            // Interest already uses only the selected periods. Earlier principal movements
            // establish their balances, then drop out of the remaining cash schedule.
            if (principalFrom < asOfDate)
                principalEntries = principalEntries.Where(row => DateOnly.FromDateTime(row.PeriodDate.UtcDateTime) >= asOfDate).ToArray();
            if (principalEntries.Count == 0)
            {
                return Empty();
            }
            var principalCalendar = spec.AccrualAdjustment?.Calendar ?? spec.PaymentAdjustment?.Calendar;
            return new StructuredCashFlowProjectionDto(security.SecurityId, sourceKind, scenario, asOf,
                principalEntries, staleness, sourceLastUpdatedUtc, terms.FactorSchedule, terms)
            {
                ScheduleEvidence = BuildScheduleEvidence(schedule,
                    principalBusiness252Windows.Count > 0 ? principalCalendar : null, principalBusiness252Windows)
            };
        }

        // 8. The walk: interest over each period's [AccrualStart, AccrualEnd) on the balance outstanding
        // at its start, principal as the legacy walk pays it, each row dated on the payment date.
        var dayCountCalendar = spec.AccrualAdjustment?.Calendar ?? spec.PaymentAdjustment?.Calendar;
        var business252Windows = new List<(DateOnly Start, DateOnly End)>();
        var periodsPerYear = spec.Tenor.PeriodsPerYear;
        var outstanding = openingOutstanding;
        var entries = new List<StructuredCashFlowScheduleEntry>(periods.Length);
        var sinkerPrincipal = sourceKind == StructuredCashFlowSourceKind.CalculatedSinker && !assertedBulletSchedule
            ? RoundCash(outstanding / periods.Length)
            : 0m;
        for (var i = 0; i < periods.Length; i++)
        {
            var period = periods[i];
            var interest = 0m;
            if (annualRate > 0m && outstanding > 0m)
            {
                if (unifiedEconomics && SecurityAssetClassCatalog.GetOrDefault(security.AssetClass).CarriesBondCouponStructure)
                {
                    if (!BondContractualEconomics.TryCoupon(period, schedule, dayCount, annualRate,
                            block.CouponCashBasis, out var per100, out var reason))
                        return Empty(DeclaredInterestReason + reason);
                    interest = RoundCash(outstanding * per100 / 100m);
                    if (dayCount == DayCountConvention.Business252)
                        business252Windows.Add((period.AccrualStart, period.AccrualEnd));
                }
                else if (levelBasis && period.Kind == SchedulePeriodKind.Regular && periodsPerYear is { } perYear)
                {
                    interest = RoundCash(outstanding * annualRate / perYear);
                }
                else if (ScheduleDayCount.TryPeriodFraction(dayCount, period, schedule, out var fraction, out var refusal))
                {
                    interest = RoundCash(outstanding * annualRate * fraction);
                    if (dayCount == DayCountConvention.Business252)
                    {
                        business252Windows.Add((period.AccrualStart, period.AccrualEnd));
                    }
                }
                else
                {
                    return Empty(DeclaredInterestReason + refusal);
                }
            }

            var principal = 0m;
            var isLast = i == periods.Length - 1;
            if ((sourceKind == StructuredCashFlowSourceKind.CalculatedBullet || assertedBulletSchedule) && isLast)
            {
                principal = outstanding;
            }
            else if (sourceKind == StructuredCashFlowSourceKind.CalculatedSinker && !assertedBulletSchedule)
            {
                principal = isLast ? outstanding : decimal.Min(outstanding, sinkerPrincipal);
            }

            outstanding = history is null ? RoundCash(outstanding - principal) : outstanding - principal;
            entries.Add(new StructuredCashFlowScheduleEntry(
                ToUtcDateTimeOffset(period.PaymentDate),
                RoundCash(principal),
                interest,
                principalBasis == 0m ? 0m : RoundCash(outstanding / principalBasis))
            {
                UnadjustedStart = period.UnadjustedStart,
                UnadjustedEnd = period.UnadjustedEnd,
                AccrualStart = period.AccrualStart,
                AccrualEnd = period.AccrualEnd
            });
        }

        // 9. Evidence.
        var evidence = BuildScheduleEvidence(
            schedule,
            business252Windows.Count > 0 ? dayCountCalendar : null,
            business252Windows);

        // 10. Declared.
        return new StructuredCashFlowProjectionDto(
            security.SecurityId, sourceKind, scenario, asOf, entries, staleness, sourceLastUpdatedUtc, terms.FactorSchedule, terms)
        {
            ScheduleEvidence = evidence
        };
    }

    private static IReadOnlyList<(DateOnly Date, decimal Factor)> DeclaredFactors(
        SecurityDetailDto security, StructuredCashFlowTerms terms, bool declaredFactorHistory)
    {
        // V11 checks the dated scalar even if an earlier scheduled factor exists.
        // Historical receipts keep their original precedence.
        var factorDate = SecurityPrincipalBalance.ReadScalarFactorDate(security);
        var datedFactors = terms.FactorSchedule.Select(factor => (Date: factor.AsOfDate, factor.Factor)).ToList();
        if (terms.CurrentFactor is >= 0m && factorDate is { } scalarDate
            && (declaredFactorHistory || !datedFactors.Any(factor => factor.Date <= scalarDate)))
        {
            datedFactors.Add((scalarDate, terms.CurrentFactor.Value));
        }
        return datedFactors;
    }

    private static bool TryBuildDeclaredPrincipalEntries(
        SecurityDetailDto security, StructuredCashFlowTerms terms, ScheduleGenerationResult schedule,
        IReadOnlyList<SchedulePeriod> periods, DateOnly asOf, decimal basis, decimal opening,
        decimal annualRate, DayCountConvention dayCount, bool levelBasis,
        out IReadOnlyList<StructuredCashFlowScheduleEntry> entries,
        out IReadOnlyList<(DateOnly Start, DateOnly End)> business252Windows,
        out string? refusal, bool unifiedEconomics, bool declaredFactorHistory, DeclaredPrincipalHistory? history)
    {
        entries = [];
        refusal = null;
        var windows = new List<(DateOnly Start, DateOnly End)>();
        business252Windows = windows;
        var reconciled = history is not null;
        if (history is null && LegacyDeclaredPrincipal(security, terms, schedule, periods, asOf, basis, opening,
                declaredFactorHistory, out history) is { } legacyRefusal)
        {
            refusal = legacyRefusal;
            return false;
        }

        var accrualOpening = history!.Opening;
        var applied = history.Payments;
        decimal AccrualBalance(decimal amount) => reconciled ? amount : RoundCash(amount);

        var byDate = new SortedDictionary<(DateOnly Date, int Order), (decimal Principal, decimal Interest, SchedulePeriod? Coupon)>();
        foreach (var payment in applied.Where(payment => payment.PaymentDate >= asOf && payment.Amount > 0m))
        {
            Add(payment.PaymentDate, payment.Amount, 0m);
        }
        foreach (var period in periods)
        {
            var cursor = period.AccrualStart;
            var accrualBalance = AccrualBalance(accrualOpening - applied.Where(payment => payment.PaymentDate <= cursor).Sum(payment => payment.Amount));
            var interest = 0m;
            foreach (var payment in applied.Where(payment => payment.PaymentDate > period.AccrualStart && payment.PaymentDate < period.AccrualEnd))
            {
                if (!Accrue(period, cursor, payment.PaymentDate, accrualBalance, out var part, out refusal))
                {
                    return false;
                }
                interest += part;
                accrualBalance = AccrualBalance(accrualBalance - payment.Amount);
                cursor = payment.PaymentDate;
            }
            if (!Accrue(period, cursor, period.AccrualEnd, accrualBalance, out var remainder, out refusal))
            {
                return false;
            }
            interest += remainder;
            Add(period.PaymentDate, 0m, RoundCash(interest), reconciled ? period : null);
        }

        // Principal rows already declare actual cash dates; coupon adjustments never move them.
        // The remaining unscheduled redemption alone takes the final coupon's payment date.
        var finalPayment = schedule.Periods[^1].PaymentDate;
        if (finalPayment >= asOf)
        {
            Add(finalPayment, history.Redemption, 0m);
        }
        var balance = reconciled ? accrualOpening : opening;
        var output = new List<StructuredCashFlowScheduleEntry>(byDate.Count);
        foreach (var ((date, _), cash) in byDate)
        {
            // Consecutive rounded balances telescope to the original face. Rounding each
            // installment independently can invent a residual or an apparent overpayment.
            var before = balance;
            balance = AccrualBalance(before - cash.Principal);
            var payment = reconciled ? RoundCash(before) - RoundCash(balance) : cash.Principal;
            output.Add(new(ToUtcDateTimeOffset(date), payment, cash.Interest, RoundCash(balance / basis))
            {
                UnadjustedStart = cash.Coupon?.UnadjustedStart,
                UnadjustedEnd = cash.Coupon?.UnadjustedEnd,
                AccrualStart = cash.Coupon?.AccrualStart,
                AccrualEnd = cash.Coupon?.AccrualEnd
            });
        }
        entries = output;
        return true;

        bool Accrue(SchedulePeriod period, DateOnly start, DateOnly end, decimal outstanding,
            out decimal interest, out string? reason)
        {
            interest = 0m;
            reason = null;
            if (annualRate <= 0m || outstanding <= 0m || end <= start)
            {
                return true;
            }
            if (unifiedEconomics && SecurityAssetClassCatalog.GetOrDefault(security.AssetClass).CarriesBondCouponStructure)
            {
                if (!BondContractualEconomics.TryAccruedCoupon(period, schedule, dayCount, annualRate,
                        levelBasis ? "Level" : "DayCount", start, out var before, out reason)
                    || !BondContractualEconomics.TryAccruedCoupon(period, schedule, dayCount, annualRate,
                        levelBasis ? "Level" : "DayCount", end, out var after, out reason))
                    return false;
                interest = outstanding * (after - before) / 100m;
                if (dayCount == DayCountConvention.Business252)
                    windows.Add((start, end));
                return true;
            }
            if (levelBasis && period.Kind == SchedulePeriodKind.Regular
                && start == period.AccrualStart && end == period.AccrualEnd
                && schedule.Spec.Tenor.PeriodsPerYear is { } frequency)
            {
                interest = outstanding * annualRate / frequency;
                return true;
            }
            if (!ScheduleDayCount.TryFraction(dayCount, period, schedule, start, end, out var fraction, out reason))
            {
                return false;
            }
            if (dayCount == DayCountConvention.Business252)
            {
                windows.Add((start, end));
            }
            if (levelBasis && period.Kind == SchedulePeriodKind.Regular)
            {
                if (!ScheduleDayCount.TryPeriodFraction(dayCount, period, schedule, out var fullFraction, out reason))
                {
                    return false;
                }
                if (dayCount == DayCountConvention.Business252)
                {
                    windows.Add((period.AccrualStart, period.AccrualEnd));
                }
                if (fullFraction <= 0m || schedule.Spec.Tenor.PeriodsPerYear is not { } periodsPerYear)
                {
                    reason = "Level coupon principal weighting needs a positive full-period day-count fraction and a periodic frequency.";
                    return false;
                }
                fraction = fraction / fullFraction / periodsPerYear;
            }
            interest = outstanding * annualRate * fraction;
            return true;
        }

        void Add(DateOnly date, decimal principalAmount, decimal interest, SchedulePeriod? coupon = null)
        {
            var last = (date, int.MaxValue);
            byDate.TryGetValue(last, out var existing);
            // Two distinct accrual intervals can pay on one adjusted date. Each needs
            // its own terms at accrual start. Principal is paid once on the last row.
            if (coupon is not null && existing.Coupon is { } prior)
            {
                byDate.Add((date, prior.UnadjustedStart.DayNumber), (0m, existing.Interest, prior));
                existing.Interest = 0m;
            }
            byDate[last] = (existing.Principal + principalAmount, existing.Interest + interest, coupon ?? existing.Coupon);
        }
    }

    /// <summary>
    /// The evidence of a generated declared schedule: the kernel and mapping versions, every calendar
    /// the kernel used plus the one Business/252 counted business days on, and per calendar the first
    /// and last date asked outside its coverage, by the kernel or by a Business/252 accrual window.
    /// </summary>
    private static StructuredCashFlowScheduleEvidence BuildScheduleEvidence(
        ScheduleGenerationResult schedule,
        IBusinessDayCalendar? dayCountCalendar,
        IReadOnlyList<(DateOnly Start, DateOnly End)> business252Windows)
    {
        var calendars = new List<StructuredCashFlowCalendarEvidence>(schedule.CalendarsUsed.Count + 1);
        foreach (var usage in schedule.CalendarsUsed)
        {
            AddCalendar(new StructuredCashFlowCalendarEvidence(usage.CalendarId, usage.ContentHash, usage.Purpose.ToString()));
        }

        var gapOrder = new List<string>();
        var gaps = new Dictionary<string, (DateOnly First, DateOnly Last)>(StringComparer.Ordinal);
        foreach (var diagnostic in schedule.Diagnostics)
        {
            if (diagnostic.Code == ScheduleDiagnosticCode.CalendarCoverageExceeded)
            {
                AddGap(diagnostic.CalendarId, diagnostic.Date, diagnostic.Date);
            }
        }

        if (dayCountCalendar is not null)
        {
            AddCalendar(new StructuredCashFlowCalendarEvidence(dayCountCalendar.CalendarId, dayCountCalendar.ContentHash, DayCountCalendarPurpose));

            // Business/252 asks the calendar about every date of [start, end).
            var coverage = dayCountCalendar.Coverage;
            foreach (var (start, end) in business252Windows)
            {
                if (end <= start)
                {
                    continue;
                }

                var lastAsked = end.AddDays(-1);
                if (coverage.From is { } from && start < from)
                {
                    AddGap(dayCountCalendar.CalendarId, start, lastAsked < from ? lastAsked : from.AddDays(-1));
                }

                if (coverage.To is { } to && lastAsked > to)
                {
                    AddGap(dayCountCalendar.CalendarId, start > to ? start : to.AddDays(1), lastAsked);
                }
            }
        }

        return new StructuredCashFlowScheduleEvidence(
            schedule.KernelVersion,
            ScheduleSpecFactory.DeclaredMappingVersion,
            calendars,
            gapOrder.Select(calendarId => new StructuredCashFlowCoverageGap(calendarId, gaps[calendarId].First, gaps[calendarId].Last)).ToList());

        void AddCalendar(StructuredCashFlowCalendarEvidence calendar)
        {
            if (!calendars.Contains(calendar))
            {
                calendars.Add(calendar);
            }
        }

        void AddGap(string calendarId, DateOnly first, DateOnly last)
        {
            if (gaps.TryGetValue(calendarId, out var gap))
            {
                gaps[calendarId] = (first < gap.First ? first : gap.First, last > gap.Last ? last : gap.Last);
                return;
            }

            gapOrder.Add(calendarId);
            gaps.Add(calendarId, (first, last));
        }
    }
}
