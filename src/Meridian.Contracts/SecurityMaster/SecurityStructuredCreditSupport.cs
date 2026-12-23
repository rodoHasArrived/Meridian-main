using Meridian.Contracts.FixedIncome;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// What a factor-amortizing (structured-credit) record must state before cash flows or accrued interest
/// are calculated from it. Nothing is assumed: a missing convention is a refusal, not annual periods on
/// actual/365, and an interest-only or principal-only strip is refused because the pool calculation
/// would pay it cash it never receives.
/// </summary>
/// <remarks>
/// These are admission rules, not arithmetic. A record that passes is calculated exactly as before, so
/// the receipt model version is unchanged, and replay of a retained receipt does not apply them.
/// </remarks>
public static class SecurityStructuredCreditSupport
{
    public const string ConventionsMissingCode = "StructuredCreditConventionsMissing";
    public const string StripUnsupportedCode = "StructuredCreditStripUnsupported";

    /// <summary>The governed profile whose records are strips unless they name another kind.</summary>
    private const string StripProfileId = "structured-credit-io-po";

    private static readonly char[] TrancheSeparators = [' ', '-', '_', '/', '.', ',', ':', '(', ')'];

    /// <summary>Whether the rules apply to <paramref name="assetClass"/> (aliases included).</summary>
    public static bool AppliesTo(string? assetClass)
        => SecurityAssetClassCatalog.GetOrDefault(assetClass).CashFlowBehavior == SecurityCashFlowBehavior.FactorAmortizing;

    /// <summary>Whether a classification label names an interest-only or principal-only strip.</summary>
    public static bool IsStripLabel(string? label)
        => SecurityCanonicalAssetHomes.NormalizeLabel(label) is "INTERESTONLY" or "PRINCIPALONLY" or "INVERSEINTERESTONLY";

    /// <summary>The refusal for a strip, or null. A declared kind decides; without one the tranche label does.</summary>
    public static SecurityCashFlowBlockerDto? EvaluateStrip(SecurityDetailDto security)
    {
        ArgumentNullException.ThrowIfNull(security);
        if (!AppliesTo(security.AssetClass))
            return null;

        var sources = StructuredCashFlowTermsResolver.EnumerateTermSources(security).ToArray();
        var kind = SecurityTermReader.ReadString(sources, "structuredCreditKind");
        var isStrip = kind is not null
            ? IsStripLabel(kind)
            : IsStripLabel(security.AssetClass)
              || SecurityTermReader.ReadString(sources, "customProfileId") == StripProfileId
              || (SecurityTermReader.ReadString(sources, "tranche") ?? string.Empty)
                  .Split(TrancheSeparators, StringSplitOptions.RemoveEmptyEntries)
                  .Any(static token => token.Equals("IO", StringComparison.OrdinalIgnoreCase)
                      || token.Equals("PO", StringComparison.OrdinalIgnoreCase));
        return isStrip ? new(StripUnsupportedCode, StripReason) : null;
    }

    public const string StripReason =
        "Interest-only and principal-only strips have no supported calculation: the pool projection would pay them both interest and principal. Use an authoritative provider schedule.";

    /// <summary>
    /// The refusal when the record states no usable issue date, payment frequency or day count, or null.
    /// The reason names every term to supply.
    /// </summary>
    public static SecurityCashFlowBlockerDto? EvaluateConventions(string assetClass, StructuredCashFlowTerms terms)
    {
        ArgumentNullException.ThrowIfNull(terms);
        if (!AppliesTo(assetClass))
            return null;

        List<string> problems = [];
        if (terms.IssueDate is null)
            problems.Add("issueDate is missing");
        if (SecurityTermConventions.CouponPaymentsPerYear(terms.PaymentFrequency) is null)
            problems.Add(Describe("paymentFrequency", terms.PaymentFrequency, "is not a periodic cadence of a month or longer"));
        if (!DayCountConventions.TryParse(terms.DayCountConvention, out var dayCount))
            problems.Add(Describe("dayCount", terms.DayCountConvention, "is not a recognized convention"));
        else if (dayCount is DayCountConvention.ActualActualIcma or DayCountConvention.Business252)
            problems.Add($"dayCount '{terms.DayCountConvention}' needs reference periods or a calendar, which only declared scheduleConventions supply");

        return problems.Count == 0 ? null : new(ConventionsMissingCode,
            $"Structured-credit cash flows and accruals need the record's own conventions; none is assumed: {string.Join("; ", problems)}.");
    }

    private static string Describe(string key, string? value, string problem)
        => string.IsNullOrWhiteSpace(value) ? $"{key} is missing" : $"{key} '{value}' {problem}";
}
