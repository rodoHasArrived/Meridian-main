namespace Meridian.Backtesting.Interop;

/// <summary>
/// Independent arithmetic expectation for a scenario under declared fill conventions. It shares
/// no code with any engine: fills, fees and cash are computed directly from the bars and the
/// order schedule, so an engine can be checked against what its own declared conventions imply
/// rather than only against another engine.
/// </summary>
public static class ReferenceScenarioCalculator
{
    public const string ComponentId = "meridian.reference-calculation";
    public const string Version = "1.1.0";

    /// <param name="scenario">The scenario to evaluate.</param>
    /// <param name="fillConvention">Market-order convention, one of <see cref="BarFillConventions"/>.</param>
    /// <param name="limitFillConvention">
    /// Limit-order convention, one of <see cref="LimitFillConventions"/>. Required when the scenario
    /// has limit orders; a scenario with limit orders and no convention is rejected, never guessed.
    /// </param>
    public static EngineRunResult Calculate(EngineScenario scenario, string fillConvention, string? limitFillConvention = null)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var identity = new EngineIdentity(ComponentId, Version, null);
        var problems = scenario.Validate();
        if (problems.Count > 0)
            return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported: problems);
        if (fillConvention is not (BarFillConventions.SubmissionBarClose or BarFillConventions.NextBarOpenCloseMidpoint))
            return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported: [$"Unknown fill convention '{fillConvention}'."]);
        if (scenario.HasLimitOrders && !LimitFillConventions.IsKnown(limitFillConvention))
        {
            return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported:
                [$"The scenario has limit orders; name a limit fill convention ({string.Join(", ", LimitFillConventions.All)})."]);
        }

        var currency = scenario.Instrument.Currency.ToUpperInvariant();
        var multiplier = scenario.Instrument.ContractMultiplier;
        var fills = new List<NormalizedFill>();
        var warnings = new List<string>();

        foreach (var order in scenario.Orders.OrderBy(o => o.BarIndex))
        {
            if (!TryResolve(scenario, order, fillConvention, limitFillConvention, out var fillBarIndex, out var price, out var unfilled))
            {
                warnings.Add(unfilled);
                continue;
            }

            var fillBar = scenario.Bars[fillBarIndex];
            var fee = order.Quantity * scenario.PerUnitCommission;
            fills.Add(new NormalizedFill(order.BarIndex, order.Side, order.Quantity, price, fee, currency, fillBar.CloseTimeUtc,
                $"reference-{order.BarIndex}-{order.Side}-{order.Type}-{fillBarIndex}", order.Type, order.LimitPrice));
        }

        // Cash and position depend only on the set of fills, but apply them in event order so the
        // calculation reads as the account would have moved.
        var cash = scenario.StartingCash;
        var position = 0m;
        foreach (var fill in fills.OrderBy(f => f.EventTimeUtc).ThenBy(f => f.SubmittedBarIndex))
        {
            var notional = fill.Quantity * fill.Price * multiplier;
            if (fill.Side == ScenarioOrderSide.Buy)
            {
                cash -= notional + fill.Fee;
                position += fill.Quantity;
            }
            else
            {
                cash += notional - fill.Fee;
                position -= fill.Quantity;
            }
        }

        var positions = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (position != 0)
            positions[scenario.Instrument.Symbol] = position;

        var assumptions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [EngineAssumptionKeys.FillConvention] = fillConvention,
            [EngineAssumptionKeys.FeePerUnit] = CanonicalDecimal.Format(scenario.PerUnitCommission),
            [EngineAssumptionKeys.SlippageBps] = "0",
            [EngineAssumptionKeys.AccountType] = "cash",
            [EngineAssumptionKeys.Currency] = currency
        };
        if (scenario.HasLimitOrders)
            assumptions[EngineAssumptionKeys.LimitFillConvention] = limitFillConvention!;

        return new EngineRunResult(
            identity,
            EngineRunStatus.Completed,
            fills,
            new Dictionary<string, decimal>(StringComparer.Ordinal) { [currency] = cash },
            positions,
            assumptions,
            warnings,
            [],
            []);
    }

    private static bool TryResolve(EngineScenario scenario, ScheduledOrder order, string fillConvention, string? limitFillConvention,
        out int fillBarIndex, out decimal price, out string unfilled)
    {
        fillBarIndex = -1;
        price = 0m;
        unfilled = string.Empty;
        var bars = scenario.Bars;

        if (order.Type == ScenarioOrderType.Market)
        {
            if (fillConvention == BarFillConventions.SubmissionBarClose)
            {
                fillBarIndex = order.BarIndex;
                price = bars[order.BarIndex].Close;
                return true;
            }

            if (order.BarIndex + 1 >= bars.Count)
            {
                unfilled = $"Order at bar {order.BarIndex} has no next bar and does not fill.";
                return false;
            }

            fillBarIndex = order.BarIndex + 1;
            price = (bars[fillBarIndex].Open + bars[fillBarIndex].Close) / 2m;
            return true;
        }

        var limit = order.LimitPrice!.Value;
        var convention = limitFillConvention!;
        if (LimitFillConventions.FillsMarketableAtSubmission(convention)
            && LimitFillConventions.IsMarketable(order.Side, limit, bars[order.BarIndex].Close))
        {
            fillBarIndex = order.BarIndex;
            price = bars[order.BarIndex].Close;
            return true;
        }

        for (var i = order.BarIndex + 1; i < bars.Count; i++)
        {
            if (LimitFillConventions.TryFillWorkingOrder(convention, order.Side, limit, bars[i], out price))
            {
                fillBarIndex = i;
                return true;
            }
        }

        unfilled = $"Limit {order.Side.ToString().ToLowerInvariant()} at bar {order.BarIndex} ({CanonicalDecimal.Format(limit)}) is still working when the scenario ends and does not fill.";
        return false;
    }
}
