// Synthetic, single-period USD allocation. This script reads no provider or account data.
// At 50% confidence the two equally likely losses are .25*wA-.05 and .10-.20*wA.
// Their intersection is A=1/3, B=2/3, with expected shortfall 1/30.
var availableAt = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
var evidence = new PortfolioScenarioEvidence(
    "synthetic-two-regimes", "1", "Meridian expected-shortfall worked example",
    availableAt.AddDays(1), "one month", "Simple price returns; income and fees excluded", PortfolioScenarioKind.Synthetic);
var assets = new[] { new ScenarioPortfolioAsset("A", "USD"), new ScenarioPortfolioAsset("B", "USD") };
var scenarios = new[]
{
    new PortfolioReturnScenario("adverse-A", 0.5m,
        new Dictionary<string, decimal> { ["A"] = -0.20m, ["B"] = 0.05m }, availableAt),
    new PortfolioReturnScenario("adverse-B", 0.5m,
        new Dictionary<string, decimal> { ["A"] = 0.10m, ["B"] = -0.10m }, availableAt),
};
var request = new ExpectedShortfallRequest("USD", 1_000_000m, assets, scenarios, 0.5m, evidence);
var result = MinimizeExpectedShortfall(request);
Print($"Status:{result.Status}");
Print($"Model:{result.ModelVersion}");
Print($"Solver:{result.Optimization.Solver?.Name}:{result.Optimization.Solver?.RuntimeVersion}");
Print($"Evidence:{result.Inputs?.Evidence.Kind}:{result.Inputs?.Evidence.DatasetId}:{result.Inputs?.Evidence.Version}");
PrintTable(result.Assumptions);
if (!result.IsUsable)
{
    Print("No usable allocation; no recommendation is available.");
    PrintTable(result.Optimization.Diagnostics);
}
else
{
    var plan = result.Plan;
    Print($"ES fraction:{plan.ExpectedShortfall.ToString("0.0000000000", System.Globalization.CultureInfo.InvariantCulture)}");
    PrintMetric("Expected shortfall (USD)", plan.ExpectedShortfallAmount, "Synthetic scenario risk");
    foreach (var allocation in plan.Allocations)
        Print($"Allocation {allocation.AssetId}:{allocation.Weight.ToString("0.0000000000", System.Globalization.CultureInfo.InvariantCulture)}");
    PrintTable(plan.ScenarioLosses);
    PrintTable(plan.Checks);
    Print(result.Optimization.VerificationScope);
}
