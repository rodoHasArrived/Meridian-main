// Synthetic USD example. This script reads no provider or account data and places no order.
// 1,000 USD at 80% A (price 300) and 20% B (price 90). Rounding down buys A=2, B=2 and misses by 440.
// Buying A=3, B=1 misses by 100 + 110, with 10 left in cash: 220.
// To size weights from another optimizer, cast each one: (decimal)allocation.Weight.
var request = new WholeUnitAllocationRequest("USD", 1_000m, new[]
{
    new WholeUnitAsset("A", "USD", 0.80m, 300m),
    new WholeUnitAsset("B", "USD", 0.20m, 90m),
})
{
    // Price age is checked. A live script would use DateTimeOffset.UtcNow for EvaluatedAt.
    PricesAsOf = new DateTimeOffset(2026, 12, 22, 21, 0, 0, TimeSpan.Zero),
    EvaluatedAt = new DateTimeOffset(2026, 12, 23, 14, 30, 0, TimeSpan.Zero),
    MaximumPriceAge = TimeSpan.FromHours(24),
    PriceSource = "Synthetic closing prices",
};
var result = AllocateWholeUnits(request);
Print($"Status:{result.Status}");
Print($"Model:{result.ModelVersion}");
PrintTable(result.Assumptions);
foreach (var method in result.Comparison)
    Print($"{method.Method}: tracking cost {method.TrackingCost:0.00}, cash {method.EndingCash:0.00}, limits met: {method.Breaches.Count == 0}");
if (!result.IsUsable)
{
    Print("No verified allocation; no recommendation is available.");
    PrintTable(result.Diagnostics);
}
else
{
    foreach (var line in result.Plan.Lines)
        Print($"Buy {line.AssetId}:{line.TradeQuantity:0.####} (target {line.TargetWeight:P1}, final {line.FinalWeight:P1})");
    PrintMetric("Tracking cost (USD)", result.Plan.TrackingCost, "Whole-unit allocation");
    Print($"Cash left:{result.Plan.EndingCash:0.00}");
}
