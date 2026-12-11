using Meridian.Contracts.FixedIncome;

namespace Meridian.Instruments.FixedIncome;

/// <summary>Read-only composition of the existing bond model's native-currency results.</summary>
internal static class BondPortfolioScenarioAnalysisBuilder
{
    internal const string CombinedScenario = "rates-and-spreads-up";
    private const string MethodologyVersion = "bond-portfolio-stress-v1";
    private static readonly string[] Scenarios =
        ["parallel-up", "parallel-down", "steepening", "spread-widening", CombinedScenario];

    internal static BondPortfolioRateSpreadAttribution? Attribute(decimal? baseline,
        IReadOnlyList<BondPortfolioScenarioValue> scenarios)
    {
        if (baseline is not { } initial
            || Value("parallel-up") is not { } rates
            || Value("spread-widening") is not { } spreads
            || Value(CombinedScenario) is not { } combined)
            return null;
        var rateEffect = rates - initial;
        var spreadEffect = spreads - initial;
        var combinedChange = combined - initial;
        return new(rateEffect, spreadEffect, combinedChange - rateEffect - spreadEffect, combinedChange);

        decimal? Value(string name) => scenarios.SingleOrDefault(row => row.Scenario == name)?.PresentValue;
    }

    internal static BondPortfolioScenarioAnalysis Build(
        IReadOnlyList<BondPortfolioRiskPosition> positions,
        IReadOnlyList<BondPortfolioUnmodeledHolding> unmodeled, bool sourceComplete)
    {
        var summaries = new List<BondPortfolioScenarioSummary>();
        var currencies = positions.Select(row => row.Currency).Concat(unmodeled.Select(row => row.Currency))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        foreach (var currency in currencies)
        {
            var population = positions.Where(row => row.Currency == currency).ToArray();
            foreach (var scenario in Scenarios)
            {
                var covered = population.Select(row => (Position: row,
                        Value: row.Scenarios.SingleOrDefault(value => value.Scenario == scenario)?.PresentValue))
                    .Where(row => row.Position.PresentValue is not null && row.Value is not null).ToArray();
                decimal? baseline = covered.Length == 0 ? null : covered.Sum(row => row.Position.PresentValue!.Value);
                decimal? value = covered.Length == 0 ? null : covered.Sum(row => row.Value!.Value);
                decimal? change = covered.Length == 0 ? null
                    : covered.Sum(row => row.Value!.Value - row.Position.PresentValue!.Value);
                BondPortfolioRateSpreadAttribution? attribution = null;
                if (scenario == CombinedScenario && covered.Length > 0
                    && covered.All(row => row.Position.RateSpreadAttribution is not null))
                {
                    var rows = covered.Select(row => row.Position.RateSpreadAttribution!).ToArray();
                    attribution = new(rows.Sum(row => row.RateEffect), rows.Sum(row => row.SpreadEffect),
                        rows.Sum(row => row.InteractionEffect), rows.Sum(row => row.CombinedChange));
                }
                summaries.Add(new(scenario, currency, population.Length, covered.Length, baseline, value, change,
                    sourceComplete && unmodeled.Count == 0 && !string.IsNullOrWhiteSpace(currency)
                        && population.Length > 0 && covered.Length == population.Length)
                { RateSpreadAttribution = attribution });
            }
        }
        return new(MethodologyVersion, summaries, unmodeled,
        [
            "Hypothetical instantaneous repricing at the retained economic and settlement dates; no financial action is authorized.",
            "Scenario values use scheduled cash flows. They do not model changes in call, put or prepayment behavior under stress and are not option-adjusted. Separate exercise-yield diagnostics do not adjust scenario present value.",
            "Rates and credit spreads are additive basis-point shocks under the selected bond model. Future floating coupons may change; observed resets remain fixed.",
            "Each currency subtotal uses only positions with both baseline and scenario values. Covered populations may differ between scenarios; unmodeled source holdings are listed separately.",
            "Combined-scenario attribution uses its covered population. Rate and spread effects are standalone changes; interaction is the residual needed to reconcile their sum to the combined change, not a causal allocation.",
            "Currencies are not converted or netted. These modeled values are not accounting carrying values, regulatory capital, forecasts or broker requirements.",
            "Reopening retained results preserves executed assumptions; retrieval alone does not certify independent or self-contained replay."
        ]);
    }
}
