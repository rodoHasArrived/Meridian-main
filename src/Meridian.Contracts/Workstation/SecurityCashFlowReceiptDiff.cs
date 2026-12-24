using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.Workstation;

/// <summary>Whether a retained impact receipt supports a per-period cash-flow comparison.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityCashFlowDiffStatus>))]
public enum SecurityCashFlowDiffStatus
{
    /// <summary>Both calculations are retained and comparable; <c>Periods</c> holds the comparison.</summary>
    Available,

    /// <summary>Legacy status for an unsupported asset class.</summary>
    NotBond,

    /// <summary>A side is missing or blocked, so no delta (zero or otherwise) can be stated.</summary>
    Unavailable,

    /// <summary>The two calculations resolved a shared index to different market inputs.</summary>
    MarketInputsDiffer
}

/// <summary>How one payment date's cash flows differ between the retained calculations.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityCashFlowPeriodChange>))]
public enum SecurityCashFlowPeriodChange { Unchanged, Changed, Added, Removed }

/// <summary>
/// One payment date's interest and principal before and after the proposed terms. A side is null
/// when that calculation has no flow on the date (<c>Added</c> or <c>Removed</c>); a delta treats
/// the missing side as zero. <c>Paid</c> marks dates on or before the receipt's economic date, a legacy
/// date predicate only. No settlement evidence is consulted.
/// </summary>
public sealed record SecurityCashFlowPeriodDiff(
    DateOnly PaymentDate,
    DateOnly? AccrualStart,
    DateOnly? AccrualEnd,
    decimal? BeforeInterest,
    decimal? AfterInterest,
    decimal InterestDelta,
    decimal? BeforePrincipal,
    decimal? AfterPrincipal,
    decimal PrincipalDelta,
    SecurityCashFlowPeriodChange Change,
    bool Paid)
{
    public IReadOnlyList<SecurityAccrualWindow> BeforeAccruals { get; init; } = [];
    public IReadOnlyList<SecurityAccrualWindow> AfterAccruals { get; init; } = [];
    public IReadOnlyList<SecurityInterestChange> InterestChanges { get; init; } = [];
    public decimal CumulativePrincipalDelta { get; init; }

    // Preserve the decimal deltas for independent checks in clients that parse JSON numbers as doubles.
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    public decimal ExactInterestDelta => InterestDelta;

    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    public decimal ExactPrincipalDelta => PrincipalDelta;
}

/// <summary>Distinct retained row bounds. Missing endpoints are never inferred from another row.</summary>
public sealed record SecurityAccrualWindow(DateOnly? Start, DateOnly? End);

/// <summary>Signed scheduled changes within one UTC date range, including zero-amount date changes.</summary>
public sealed record SecurityCashFlowWindow(int ChangedDates, decimal InterestDelta, decimal PrincipalDelta);

/// <summary>A null side means no retained observation for that date, never an implied zero factor.</summary>
public sealed record SecurityFactorInputChange(DateOnly EffectiveDate, decimal? Before, decimal? After);

/// <summary>Derived from retained calculations only. The signed peak is the first largest absolute
/// cumulative principal difference. It measures schedule timing and amount, without discounting.</summary>
public sealed record SecurityCashFlowTiming(
    string AssetClass,
    string Currency,
    DateOnly EconomicDate,
    DateTimeOffset ProposedEffectiveFrom,
    SecurityCashFlowWindow Earlier,
    SecurityCashFlowWindow OnDate,
    SecurityCashFlowWindow Later,
    decimal PeakPrincipalDelta,
    DateOnly? PeakDate,
    DateTimeOffset? BeforeKnownAt,
    DateTimeOffset? AfterKnownAt,
    IReadOnlyList<SecurityFactorInputChange> FactorChanges);

/// <summary>
/// A read-only, per-period comparison of an impact receipt's retained Before and After cash-flow
/// calculations (Security Master review Priority 4, C3). It is derived from the receipt on read, so
/// the receipt's content digest is unchanged. When <see cref="Status"/> is not
/// <see cref="SecurityCashFlowDiffStatus.Available"/>, <see cref="Periods"/> is empty and
/// <see cref="Reason"/> says why: no zero delta is implied.
/// </summary>
public sealed record SecurityCashFlowReceiptDiff(
    string ReceiptId,
    SecurityCashFlowDiffStatus Status,
    string? Reason,
    DateTimeOffset AsOf,
    IReadOnlyList<SecurityCashFlowPeriodDiff> Periods,
    decimal TotalInterestDelta,
    decimal TotalPrincipalDelta,
    int ChangedPeriodCount)
{
    public SecurityCashFlowTiming? Timing { get; init; }
}

/// <summary>Builds <see cref="SecurityCashFlowReceiptDiff"/> from a retained impact receipt. Pure; no I/O.</summary>
public static class SecurityCashFlowReceiptDiffCalculator
{
    /// <summary>Original supported class, retained for compatibility.</summary>
    public const string SupportedAssetClass = SecurityAssetClassNames.Bond;

    public static SecurityCashFlowReceiptDiff Compare(SecurityMasterImpactPreviewReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var assetClass = receipt.ProposedTerms?.AssetClass;
        if (!Same(assetClass, SupportedAssetClass) && !Same(assetClass, SecurityAssetClassNames.StructuredCredit))
        {
            return Refused(receipt, SecurityCashFlowDiffStatus.NotBond,
                $"Only bonds and structured credit can be compared. Proposed class is {assetClass ?? "unknown"}.");
        }

        if (receipt.Issues.FirstOrDefault(issue => issue.Code == "MarketInputsDiffer") is { } differ)
        {
            return Refused(receipt, SecurityCashFlowDiffStatus.MarketInputsDiffer, differ.Reason);
        }

        if (Unusable(receipt, receipt.Before, receipt.PreviousTerms, "Before") is { } beforeReason)
            return Refused(receipt, SecurityCashFlowDiffStatus.Unavailable, beforeReason);
        if (Unusable(receipt, receipt.After, receipt.ProposedTerms, "After") is { } afterReason)
            return Refused(receipt, SecurityCashFlowDiffStatus.Unavailable, afterReason);

        var prior = receipt.Before!;
        var next = receipt.After!;
        if (prior.Source != next.Source || string.IsNullOrWhiteSpace(prior.ModelVersion) || prior.ModelVersion != next.ModelVersion)
            return Refused(receipt, SecurityCashFlowDiffStatus.Unavailable, "The calculation model or source assignment differs or is missing.");

        var before = ByPaymentDate(prior.Projection.Schedule);
        var after = ByPaymentDate(next.Projection.Schedule);
        decimal cumulative = 0m, peak = 0m;
        DateOnly? peakDate = null;
        var economicDate = DateOnly.FromDateTime(receipt.AsOf.UtcDateTime);
        var periods = new List<SecurityCashFlowPeriodDiff>();
        foreach (var date in before.Keys.Union(after.Keys).Order())
        {
            var old = before.GetValueOrDefault(date);
            var proposed = after.GetValueOrDefault(date);
            var interestDelta = (proposed?.Interest ?? 0m) - (old?.Interest ?? 0m);
            var principalDelta = (proposed?.Principal ?? 0m) - (old?.Principal ?? 0m);
            var interestChanges = SecurityInterestComparison.Compare(old?.Rows, proposed?.Rows);
            var change = old is null ? SecurityCashFlowPeriodChange.Added
                : proposed is null ? SecurityCashFlowPeriodChange.Removed
                : interestDelta != 0m || principalDelta != 0m || interestChanges.Length > 0
                    ? SecurityCashFlowPeriodChange.Changed
                    : SecurityCashFlowPeriodChange.Unchanged;
            cumulative += principalDelta;
            if (Math.Abs(cumulative) > Math.Abs(peak))
            {
                peak = cumulative;
                peakDate = date;
            }
            periods.Add(new SecurityCashFlowPeriodDiff(
                date,
                (proposed ?? old)?.AccrualStart,
                (proposed ?? old)?.AccrualEnd,
                old?.Interest,
                proposed?.Interest,
                interestDelta,
                old?.Principal,
                proposed?.Principal,
                principalDelta,
                change,
                date <= economicDate)
            {
                InterestChanges = interestChanges,
                BeforeAccruals = old?.Accruals ?? [],
                AfterAccruals = proposed?.Accruals ?? [],
                CumulativePrincipalDelta = cumulative
            });
        }

        return new SecurityCashFlowReceiptDiff(
            receipt.ContentSha256,
            SecurityCashFlowDiffStatus.Available,
            null,
            receipt.AsOf,
            periods,
            periods.Sum(period => period.InterestDelta),
            periods.Sum(period => period.PrincipalDelta),
            periods.Count(period => period.Change != SecurityCashFlowPeriodChange.Unchanged))
        {
            Timing = new SecurityCashFlowTiming(prior.Security.AssetClass, prior.Security.Currency.ToUpperInvariant(), economicDate,
                next.Security.EffectiveFrom,
                Window(periods.Where(p => p.PaymentDate < economicDate)),
                Window(periods.Where(p => p.PaymentDate == economicDate)),
                Window(periods.Where(p => p.PaymentDate > economicDate)),
                peak, peakDate, prior.Context.KnownAt, next.Context.KnownAt, FactorChanges(prior, next))
        };
    }

    private static SecurityCashFlowWindow Window(IEnumerable<SecurityCashFlowPeriodDiff> periods)
    {
        var changed = periods.Where(p => p.Change != SecurityCashFlowPeriodChange.Unchanged).ToArray();
        return new(changed.Length, changed.Sum(p => p.InterestDelta), changed.Sum(p => p.PrincipalDelta));
    }

    private static SecurityFactorInputChange[] FactorChanges(SecurityCashFlowCalculationReceipt before, SecurityCashFlowCalculationReceipt after)
    {
        var prior = (before.FactorObservations ?? []).ToDictionary(f => f.AsOfDate, f => (decimal?)f.Factor);
        var next = (after.FactorObservations ?? []).ToDictionary(f => f.AsOfDate, f => (decimal?)f.Factor);
        return prior.Keys.Union(next.Keys).Order()
            .Select(date => new SecurityFactorInputChange(date, prior.GetValueOrDefault(date), next.GetValueOrDefault(date)))
            .Where(change => change.Before != change.After).ToArray();
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? Unusable(SecurityMasterImpactPreviewReceipt receipt, SecurityCashFlowCalculationReceipt? calculation,
        SecurityDetailDto? terms, string side)
    {
        if (calculation is null || terms is null)
            return $"The {side} calculation or terms were not retained, so no cash-flow delta can be stated.";

        var projection = calculation.Projection;
        var security = calculation.Security;
        if ((projection.BlockedReason ?? projection.Blocker?.Reason) is { } blocked)
            return $"The {side} calculation is blocked: {blocked}";
        if (receipt.SecurityId == Guid.Empty || terms.SecurityId != receipt.SecurityId || security.SecurityId != receipt.SecurityId
            || calculation.Source.SecurityId != receipt.SecurityId || projection.SecurityId != receipt.SecurityId)
            return $"The {side} security identity does not match the receipt.";
        if (terms.Version != receipt.CanonicalVersion || security.Version != terms.Version
            || calculation.Context.SecurityVersion is { } version && version != terms.Version)
            return $"The {side} security version does not match the receipt.";
        if (!Same(terms.AssetClass, receipt.ProposedTerms.AssetClass) || !Same(security.AssetClass, terms.AssetClass))
            return $"The {side} asset class does not match the proposed class.";
        if (terms.Currency is not { Length: 3 } || !terms.Currency.All(char.IsAsciiLetter)
            || !Same(terms.Currency, security.Currency) || !Same(terms.Currency, receipt.ProposedTerms.Currency))
            return $"The {side} currency is missing, invalid or different. No FX conversion is applied.";
        if (terms.EffectiveFrom != security.EffectiveFrom || terms.EffectiveTo != security.EffectiveTo
            || !JsonElement.DeepEquals(terms.AssetSpecificTerms, security.AssetSpecificTerms)
            || !JsonElement.DeepEquals(terms.CommonTerms, security.CommonTerms))
            return $"The {side} calculation does not describe the retained terms.";
        if (receipt.AsOf == default || projection.AsOf != receipt.AsOf || calculation.Context.AsOf != receipt.AsOf)
            return $"The {side} economic cutoff does not match the receipt.";
        if (calculation.Scenario != StructuredCashFlowScenario.Base || projection.Scenario != calculation.Scenario
            || projection.SourceKind != calculation.Source.SourceKind
            || projection.SourceKind is not (StructuredCashFlowSourceKind.CalculatedBullet or StructuredCashFlowSourceKind.CalculatedSinker))
            return $"The {side} requires a calculated base schedule with a matching source.";
        if (projection.IsNormalizedPer100 || projection.LegSchedules is { Count: > 1 })
            return $"The {side} requires instrument amounts on a single schedule. Per-100 or multi-leg comparisons are unsupported.";
        // Leg.Currency is JsonIgnored in the projected terms. Check the retained security payload
        // through the owning reader before denominating a leg schedule in the instrument currency.
        if (projection.TermsUsed?.HasLegs == true || projection.LegSchedules is { Count: > 0 })
        {
            IReadOnlyList<StructuredCashFlowLeg>? legs;
            try
            { legs = StructuredCashFlowTermsResolver.Resolve(security).Legs; }
            catch (SecurityScheduleValidationException exception)
            { return $"The {side} retained schedule is invalid. {exception.Message}"; }
            if (legs is not { Count: 1 } || (!string.IsNullOrWhiteSpace(legs[0].Currency) && !Same(legs[0].Currency, security.Currency)))
                return $"The {side} leg currency cannot be established as the instrument currency.";
        }
        if (projection.Schedule is not { Count: > 0 })
            return $"The {side} schedule is empty. No cash-flow delta can be stated.";
        if (projection.Schedule.Any(row => row.RowVersion != projection.Schedule[0].RowVersion
            || !SecurityCashFlowRowValidation.IsSupported(row)
            || row.InterestAccrualStart is { } start && row.InterestAccrualEnd is { } end && end <= start))
            return $"The {side} schedule contains an unsupported row version or inconsistent interest evidence.";
        // FactorAccrual retains exact closing factors but rounds the schedule factor to four places.
        if (projection.Schedule.Any(row => row.InterestSegments is { Count: > 0 } segments
            && decimal.Round(segments[^1].FactorAfter!.Value, 4, MidpointRounding.AwayFromZero) != row.Factor))
            return $"The {side} closing factor does not reconcile to the retained schedule.";
        var face = projection.TermsUsed?.PrincipalFace;
        if (projection.Schedule.SelectMany(row => row.InterestSegments ?? []).Any(segment =>
            face is not > 0m || segment.ReferencePrincipal > face.Value || segment.ReferencePrincipal / face.Value != segment.Factor))
            return $"The {side} interest basis cannot be reconciled to the retained original face.";
        if (calculation.FactorObservations?.GroupBy(f => f.AsOfDate).Any(group => group.Count() > 1) == true)
            return $"The {side} contains ambiguous factor observations for the same date.";
        return null;
    }

    private static SecurityCashFlowReceiptDiff Refused(
        SecurityMasterImpactPreviewReceipt receipt, SecurityCashFlowDiffStatus status, string reason)
        => new(receipt.ContentSha256, status, reason, receipt.AsOf, [], 0m, 0m, 0);

    // Rows sharing a payment date (for example a coupon and a principal row) are compared as one date.
    private static Dictionary<DateOnly, DateFlows> ByPaymentDate(IReadOnlyList<StructuredCashFlowScheduleEntry> schedule)
        => schedule
            .GroupBy(entry => DateOnly.FromDateTime(entry.PeriodDate.UtcDateTime))
            .ToDictionary(
                group => group.Key,
                group => new DateFlows(
                    group.Sum(entry => entry.InterestAmount),
                    group.Sum(entry => entry.PrincipalAmount),
                    group.Min(entry => entry.InterestAccrualStart),
                    group.Max(entry => entry.InterestAccrualEnd),
                    group.Select(SecurityInterestComparison.Window)
                        .Distinct().OrderBy(window => window.Start).ThenBy(window => window.End).ToArray(),
                    group.ToArray()));

    private sealed record DateFlows(decimal Interest, decimal Principal, DateOnly? AccrualStart, DateOnly? AccrualEnd,
        SecurityAccrualWindow[] Accruals, StructuredCashFlowScheduleEntry[] Rows);
}
