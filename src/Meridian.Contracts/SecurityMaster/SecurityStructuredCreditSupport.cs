using Meridian.Contracts.FixedIncome;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// What a factor-amortizing (structured-credit) record must state before cash flows or accrued interest
/// are calculated from it. Nothing is assumed: a missing convention is a refusal, not annual periods on
/// actual/365. An interest-only or principal-only strip is projected as the one leg it receives, and
/// is refused for accruals and accounting entries.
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

    /// <summary>The strip the record describes, or null. A declared kind decides; without one the tranche label does.</summary>
    public static StructuredCreditStripKind? ResolveStripKind(SecurityDetailDto security)
    {
        ArgumentNullException.ThrowIfNull(security);
        if (!AppliesTo(security.AssetClass))
            return null;

        var sources = StructuredCashFlowTermsResolver.EnumerateTermSources(security).ToArray();
        if (SecurityTermReader.ReadString(sources, "structuredCreditKind") is { } kind)
            return FromLabel(kind);
        if (FromLabel(security.AssetClass) is { } labelled)
            return labelled;

        var tokens = (SecurityTermReader.ReadString(sources, "tranche") ?? string.Empty)
            .Split(TrancheSeparators, StringSplitOptions.RemoveEmptyEntries);
        var interestOnly = tokens.Contains("IO", StringComparer.OrdinalIgnoreCase);
        var principalOnly = tokens.Contains("PO", StringComparer.OrdinalIgnoreCase);
        if (interestOnly != principalOnly)
            return interestOnly ? StructuredCreditStripKind.InterestOnly : StructuredCreditStripKind.PrincipalOnly;
        return interestOnly || SecurityTermReader.ReadString(sources, "customProfileId") == StripProfileId
            ? StructuredCreditStripKind.Undetermined
            : null;
    }

    private static StructuredCreditStripKind? FromLabel(string? label)
        => SecurityCanonicalAssetHomes.NormalizeLabel(label) switch
        {
            "INTERESTONLY" => StructuredCreditStripKind.InterestOnly,
            "PRINCIPALONLY" => StructuredCreditStripKind.PrincipalOnly,
            "INVERSEINTERESTONLY" => StructuredCreditStripKind.InverseInterestOnly,
            _ => null
        };

    /// <summary>
    /// The refusal of accruals and accounting entries for a strip, or null. Its cash flows can be
    /// projected (<see cref="EvaluateStripProjection"/>); how its income is recognized is not decided.
    /// </summary>
    public static SecurityCashFlowBlockerDto? EvaluateStrip(SecurityDetailDto security)
        => ResolveStripKind(security) is null ? null : new(StripUnsupportedCode, StripReason);

    public const string StripReason =
        "Accruals and accounting entries for interest-only and principal-only strips are unsupported: a strip is held at a premium or discount to cash flows it only partly receives, and its income-recognition policy is not decided.";

    /// <summary>The refusal of a strip's cash-flow projection, or null when its terms support one.</summary>
    public static SecurityCashFlowBlockerDto? EvaluateStripProjection(StructuredCreditStripKind kind, StructuredCashFlowTerms terms)
    {
        ArgumentNullException.ThrowIfNull(terms);
        var problem = kind switch
        {
            StructuredCreditStripKind.InverseInterestOnly => "an inverse interest-only strip needs a rate formula the record does not carry",
            StructuredCreditStripKind.Undetermined => "the record does not say whether it is interest-only or principal-only; state structuredCreditKind",
            _ when terms.HasLegs => "cash-flow legs cannot be split into interest and principal strips",
            StructuredCreditStripKind.InterestOnly when terms.CouponRate is not > 0m => "an interest-only strip needs a positive coupon rate",
            StructuredCreditStripKind.PrincipalOnly when terms.CouponRate is not (null or 0m) => "a principal-only strip receives no interest, but the record states a coupon rate",
            _ => null
        };
        return problem is null ? null : new(StripUnsupportedCode, $"The strip's cash flows cannot be projected: {problem}.");
    }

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

/// <summary>Which leg of the pool a strip receives.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<StructuredCreditStripKind>))]
public enum StructuredCreditStripKind
{
    /// <summary>Interest on the pool's outstanding notional, and no principal.</summary>
    InterestOnly,

    /// <summary>The pool's principal, and no interest.</summary>
    PrincipalOnly,

    /// <summary>Interest at a rate that falls as an index rises. No calculation is supported.</summary>
    InverseInterestOnly,

    /// <summary>A strip whose leg the record does not state.</summary>
    Undetermined
}
