using System.Text.Json;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster.CashFlow;

/// <summary>
/// The opening outstanding face shared by calculated cash flows and quoted valuation. Dated
/// factors include principal payments only through their evidence date; later completed payments
/// still reduce the balance. An undated scalar is assumed current and is not reduced twice.
/// </summary>
internal static class SecurityPrincipalBalance
{
    internal readonly record struct Opening(decimal Basis, decimal Factor, string FactorSource, DateOnly? FactorDate,
        decimal CompletedPayments, decimal Exact, decimal Schedule)
    {
        public decimal OutstandingFactor => Exact / Basis;
    }

    public static decimal OpeningOutstanding(SecurityDetailDto security, StructuredCashFlowTerms terms, DateOnly asOfDate)
        => Calculate(security, terms, asOfDate).Schedule;

    internal static Opening Calculate(SecurityDetailDto security, StructuredCashFlowTerms terms, DateOnly asOfDate,
        bool includeDatedScalar = false)
    {
        var basis = terms.PrincipalFace is > 0m ? terms.PrincipalFace.Value : 100m;
        var (selected, evidenceDate, fromSchedule) = ResolveFactor(security, terms, asOfDate);
        // Captured schedule models and lot relief keep their historical precedence. The opening
        // evidence contract merges dated scalars with dated schedule and observation entries.
        if (includeDatedScalar && fromSchedule && terms.CurrentFactor is { } current
            && ReadScalarFactorDate(security) is { } currentDate && currentDate > evidenceDate && currentDate <= asOfDate)
            (selected, evidenceDate, fromSchedule) = (current, currentDate, false);
        var hasFactor = selected is >= 0m;
        var factor = hasFactor ? selected.GetValueOrDefault() : 1m;
        var source = !hasFactor ? "OriginalFace" : fromSchedule ? "Schedule" : "Scalar";
        var paid = 0m;
        if (terms.PrincipalFace is > 0m && terms.MaturityDate is { } maturity && (!hasFactor || evidenceDate.HasValue))
        {
            // A dated factor already includes all payments through its evidence date. An undated
            // scalar is assumed current. Use contractual dates here, before business-day adjustment.
            var issueDate = terms.IssueDate ?? DateOnly.FromDateTime(security.EffectiveFrom.UtcDateTime);
            paid = (terms.PrincipalSchedule ?? [])
                .Where(entry => entry.PaymentDate >= issueDate && entry.PaymentDate <= maturity
                    && entry.PaymentDate < asOfDate && (!hasFactor || entry.PaymentDate > evidenceDate))
                .Sum(static entry => entry.Amount);
        }

        // Retain both historical rounding points for cash. A per-100 quote must never magnify
        // four-place schedule rounding when a small reference face values a large holding.
        var factored = basis * factor;
        var exact = decimal.Max(0m, factored - paid);
        var schedule = Cash(decimal.Max(0m, Cash(factored) - paid));
        return new(basis, factor, source, hasFactor ? evidenceDate : null, paid, exact, schedule);

        static decimal Cash(decimal value) => decimal.Round(value, 4, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// One evidence selection for outstanding face and lot relief. A dated schedule point
    /// takes precedence. A scalar only applies from its retained date, when one is supplied.
    /// The separate date lets the balance walk deduct subsequent principal without applying
    /// the same paydown twice.
    /// </summary>
    internal static (decimal? Factor, DateOnly? EvidenceDate, bool FromSchedule) ResolveFactor(
        SecurityDetailDto security, StructuredCashFlowTerms terms, DateOnly asOfDate)
    {
        for (var i = terms.FactorSchedule.Count - 1; i >= 0; i--)
        {
            var entry = terms.FactorSchedule[i];
            if (entry.AsOfDate <= asOfDate)
                return (entry.Factor, entry.AsOfDate, true);
        }

        var date = ReadScalarFactorDate(security);
        return date > asOfDate ? (null, null, false) : (terms.CurrentFactor, date, false);
    }

    /// <summary>
    /// The date the security's scalar current factor is effective from, when its terms retain one
    /// (<c>factorDate</c> or <c>currentFactorDate</c>). A scalar dated after a valuation or
    /// projection date does not describe that date's balance; the valuation models apply the same
    /// rule so quoted and projected values read one factor.
    /// </summary>
    internal static DateOnly? ReadScalarFactorDate(SecurityDetailDto security)
        => SecurityTermReader.ReadDate(
            EnumerateFactorDateSources(SecurityAssetClassTermsUpgrader.UpgradeForRead(security.AssetClass, security.AssetSpecificTerms)),
            ["factorDate", "currentFactorDate"]);

    /// <summary>
    /// Term sources for the scalar factor-date lookup, in the SAME nested-first precedence
    /// <see cref="StructuredCashFlowTermsResolver"/> uses for the factor and schedule themselves:
    /// a profile-backed record persists its governed scalar terms beneath
    /// <c>profileFields</c>, so probing only the envelope root would miss the retained date and
    /// misread a dated factor as current.
    /// </summary>
    private static IEnumerable<JsonElement> EnumerateFactorDateSources(JsonElement assetSpecificTerms)
    {
        if (assetSpecificTerms.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        if (SecurityTermReader.TryGetProperty(assetSpecificTerms, "profileFields", out var profileFields)
            && profileFields.ValueKind == JsonValueKind.Object)
        {
            yield return profileFields;
        }

        yield return assetSpecificTerms;
    }
}
