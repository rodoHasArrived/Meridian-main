using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.Workstation;

/// <summary>Whether a retained impact receipt supports a per-period cash-flow comparison.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityCashFlowDiffStatus>))]
public enum SecurityCashFlowDiffStatus
{
    /// <summary>Both calculations are retained and comparable; <c>Periods</c> holds the comparison.</summary>
    Available,

    /// <summary>The comparison covers bonds only; other classes show their raw projections.</summary>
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
/// the missing side as zero. <c>Paid</c> marks dates on or before the receipt's economic date, so a
/// change there restates a flow that has already settled.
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
    bool Paid);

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
    int ChangedPeriodCount);

/// <summary>Builds <see cref="SecurityCashFlowReceiptDiff"/> from a retained impact receipt. Pure; no I/O.</summary>
public static class SecurityCashFlowReceiptDiffCalculator
{
    /// <summary>The asset class the comparison supports.</summary>
    public const string SupportedAssetClass = "Bond";

    public static SecurityCashFlowReceiptDiff Compare(SecurityMasterImpactPreviewReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var assetClass = receipt.ProposedTerms?.AssetClass ?? receipt.PreviousTerms?.AssetClass;
        if (!string.Equals(assetClass, SupportedAssetClass, StringComparison.OrdinalIgnoreCase))
        {
            return Refused(receipt, SecurityCashFlowDiffStatus.NotBond,
                $"The per-period comparison covers bonds only; this security is {assetClass ?? "unknown"}.");
        }

        if (receipt.Issues.FirstOrDefault(issue => issue.Code == "MarketInputsDiffer") is { } differ)
        {
            return Refused(receipt, SecurityCashFlowDiffStatus.MarketInputsDiffer, differ.Reason);
        }

        if (Unusable(receipt.Before, "Before") is { } beforeReason)
        {
            return Refused(receipt, SecurityCashFlowDiffStatus.Unavailable, beforeReason);
        }

        if (Unusable(receipt.After, "After") is { } afterReason)
        {
            return Refused(receipt, SecurityCashFlowDiffStatus.Unavailable, afterReason);
        }

        var before = ByPaymentDate(receipt.Before!.Projection.Schedule);
        var after = ByPaymentDate(receipt.After!.Projection.Schedule);
        var economicDate = DateOnly.FromDateTime(receipt.AsOf.UtcDateTime);
        var periods = new List<SecurityCashFlowPeriodDiff>();
        foreach (var date in before.Keys.Union(after.Keys).Order())
        {
            var old = before.GetValueOrDefault(date);
            var proposed = after.GetValueOrDefault(date);
            var interestDelta = (proposed?.Interest ?? 0m) - (old?.Interest ?? 0m);
            var principalDelta = (proposed?.Principal ?? 0m) - (old?.Principal ?? 0m);
            var change = old is null ? SecurityCashFlowPeriodChange.Added
                : proposed is null ? SecurityCashFlowPeriodChange.Removed
                : interestDelta != 0m || principalDelta != 0m || old.AccrualStart != proposed.AccrualStart || old.AccrualEnd != proposed.AccrualEnd
                    ? SecurityCashFlowPeriodChange.Changed
                    : SecurityCashFlowPeriodChange.Unchanged;
            periods.Add(new SecurityCashFlowPeriodDiff(
                date,
                proposed?.AccrualStart ?? old?.AccrualStart,
                proposed?.AccrualEnd ?? old?.AccrualEnd,
                old?.Interest,
                proposed?.Interest,
                interestDelta,
                old?.Principal,
                proposed?.Principal,
                principalDelta,
                change,
                date <= economicDate));
        }

        return new SecurityCashFlowReceiptDiff(
            receipt.ContentSha256,
            SecurityCashFlowDiffStatus.Available,
            null,
            receipt.AsOf,
            periods,
            periods.Sum(period => period.InterestDelta),
            periods.Sum(period => period.PrincipalDelta),
            periods.Count(period => period.Change != SecurityCashFlowPeriodChange.Unchanged));
    }

    private static string? Unusable(SecurityCashFlowCalculationReceipt? calculation, string side)
    {
        if (calculation is null)
        {
            return $"The {side} calculation was not retained, so no cash-flow delta can be stated.";
        }

        return calculation.Projection.BlockedReason is { } blocked
            ? $"The {side} calculation is blocked: {blocked}"
            : null;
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
                    group.Max(entry => entry.InterestAccrualEnd)));

    private sealed record DateFlows(decimal Interest, decimal Principal, DateOnly? AccrualStart, DateOnly? AccrualEnd);
}
