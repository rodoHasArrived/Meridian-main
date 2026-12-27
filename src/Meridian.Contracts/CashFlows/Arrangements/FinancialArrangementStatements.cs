namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// What the preview says about valuation, risk, treasury and accounting. Evidence files retain these
/// sentences, so wording written by an earlier version stays reproducible instead of failing replay.
/// </summary>
internal static class FinancialArrangementStatements
{
    internal static IReadOnlyList<ArrangementCapability> Current { get; } =
    [
        new("FairValue", ArrangementSupportLevel.Partial, "Not part of this projection. A discounted value on a pinned curve plus a stated credit spread is calculated separately; options, prepayment rights and the time value of floors and caps are not valued."),
        new("Risk", ArrangementSupportLevel.Partial, "Not part of this projection. Rate and spread sensitivity, duration and principal concentration are calculated separately from the same discounted value; default probability and loss are not modeled."),
        new("TreasuryForecast", ArrangementSupportLevel.Partial, "Hypothetical arrangements never become expected or settled cash. They can be laid over a retained account forecast without changing it."),
        new("Accounting", ArrangementSupportLevel.Partial, "Nothing is accrued, recognized or posted. An amortized-cost schedule under stated policy elections is available separately for fixed-rate loans; impairment and modification accounting are not determined.")
    ];

    private static readonly ArrangementCapability[] Original =
    [
        new("FairValue", ArrangementSupportLevel.Unsupported, "No valuation methodology (curve, credit spread, optionality) is attached to builder arrangements."),
        new("Risk", ArrangementSupportLevel.Unsupported, "Not included in exposure, duration or concentration analysis."),
        new("TreasuryForecast", ArrangementSupportLevel.Unsupported, "Hypothetical arrangements never become expected or settled cash in the cash ladder."),
        new("Accounting", ArrangementSupportLevel.Unsupported, "No accounting policy is attached; nothing is accrued, recognized or posted.")
    ];

    /// <summary>The same preview as an earlier version worded it. Amounts and every other statement are untouched.</summary>
    internal static FinancialArrangementPreview AsOriginallyWorded(FinancialArrangementPreview preview)
        => preview with { Capabilities = preview.Capabilities.Select(c => Original.FirstOrDefault(o => o.Capability == c.Capability) ?? c).ToArray() };
}
