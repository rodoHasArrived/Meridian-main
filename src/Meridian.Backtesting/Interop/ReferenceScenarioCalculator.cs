namespace Meridian.Backtesting.Interop;

/// <summary>
/// Independent arithmetic expectation for a scenario under one declared fill convention. It shares
/// no code with any engine: fills, fees and cash are computed directly from the bars and the
/// order schedule, so an engine can be checked against what its own declared convention implies
/// rather than only against another engine.
/// </summary>
public static class ReferenceScenarioCalculator
{
    public const string ComponentId = "meridian.reference-calculation";
    public const string Version = "1.0.0";

    public static EngineRunResult Calculate(EngineScenario scenario, string fillConvention)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var identity = new EngineIdentity(ComponentId, Version, null);
        var problems = scenario.Validate();
        if (problems.Count > 0)
            return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported: problems);
        if (fillConvention is not (BarFillConventions.SubmissionBarClose or BarFillConventions.NextBarOpenCloseMidpoint))
            return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported: [$"Unknown fill convention '{fillConvention}'."]);

        var unsupported = scenario.Orders
            .Where(order => order.Type != ScenarioOrderType.Market)
            .Select(order => $"Order at bar {order.BarIndex}: the reference calculation models market orders only.")
            .ToList();
        if (unsupported.Count > 0)
            return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported: unsupported);

        var currency = scenario.Instrument.Currency.ToUpperInvariant();
        var multiplier = scenario.Instrument.ContractMultiplier;
        var cash = scenario.StartingCash;
        var position = 0m;
        var fills = new List<NormalizedFill>();
        var warnings = new List<string>();

        foreach (var order in scenario.Orders.OrderBy(o => o.BarIndex))
        {
            ScenarioBar fillBar;
            decimal price;
            if (fillConvention == BarFillConventions.SubmissionBarClose)
            {
                fillBar = scenario.Bars[order.BarIndex];
                price = fillBar.Close;
            }
            else
            {
                if (order.BarIndex + 1 >= scenario.Bars.Count)
                {
                    warnings.Add($"Order at bar {order.BarIndex} has no next bar and does not fill.");
                    continue;
                }

                fillBar = scenario.Bars[order.BarIndex + 1];
                price = (fillBar.Open + fillBar.Close) / 2m;
            }

            var fee = order.Quantity * scenario.PerUnitCommission;
            var notional = order.Quantity * price * multiplier;
            if (order.Side == ScenarioOrderSide.Buy)
            {
                cash -= notional + fee;
                position += order.Quantity;
            }
            else
            {
                cash += notional - fee;
                position -= order.Quantity;
            }

            fills.Add(new NormalizedFill(order.BarIndex, order.Side, order.Quantity, price, fee, currency, fillBar.CloseTimeUtc,
                $"reference-{order.BarIndex}-{order.Side}"));
        }

        var positions = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (position != 0)
            positions[scenario.Instrument.Symbol] = position;

        return new EngineRunResult(
            identity,
            EngineRunStatus.Completed,
            fills,
            new Dictionary<string, decimal>(StringComparer.Ordinal) { [currency] = cash },
            positions,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [EngineAssumptionKeys.FillConvention] = fillConvention,
                [EngineAssumptionKeys.FeePerUnit] = CanonicalDecimal.Format(scenario.PerUnitCommission),
                [EngineAssumptionKeys.SlippageBps] = "0",
                [EngineAssumptionKeys.AccountType] = "cash",
                [EngineAssumptionKeys.Currency] = currency
            },
            warnings,
            [],
            []);
    }
}
