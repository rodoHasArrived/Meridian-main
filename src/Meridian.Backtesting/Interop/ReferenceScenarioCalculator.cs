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
    public const string Version = "1.2.0";

    /// <param name="scenario">The scenario to evaluate.</param>
    /// <param name="fillConvention">Market-order convention, one of <see cref="BarFillConventions"/>.</param>
    /// <param name="limitFillConvention">
    /// Limit-order convention, one of <see cref="LimitFillConventions"/>. Required when the scenario
    /// has limit orders; a scenario with limit orders and no convention is rejected, never guessed.
    /// </param>
    /// <param name="stopMarketFillConvention">One of <see cref="StopFillConventions.StopMarket"/>; required with stop-market orders.</param>
    /// <param name="stopLimitFillConvention">One of <see cref="StopFillConventions.StopLimit"/>; required with stop-limit orders.</param>
    public static EngineRunResult Calculate(EngineScenario scenario, string fillConvention, string? limitFillConvention = null,
        string? stopMarketFillConvention = null, string? stopLimitFillConvention = null)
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

        if (scenario.HasStopMarketOrders && !StopFillConventions.IsKnownStopMarket(stopMarketFillConvention))
        {
            return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported:
                [$"The scenario has stop-market orders; name a stop-market convention ({string.Join(", ", StopFillConventions.StopMarket)})."]);
        }

        if (scenario.HasStopLimitOrders && !StopFillConventions.IsKnownStopLimit(stopLimitFillConvention))
        {
            return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported:
                [$"The scenario has stop-limit orders; name a stop-limit convention ({string.Join(", ", StopFillConventions.StopLimit)})."]);
        }

        var conventions = new Conventions(fillConvention, limitFillConvention, stopMarketFillConvention, stopLimitFillConvention);

        var currency = scenario.Instrument.Currency.ToUpperInvariant();
        var multiplier = scenario.Instrument.ContractMultiplier;
        var fills = new List<NormalizedFill>();
        var warnings = new List<string>();

        foreach (var order in scenario.Orders.OrderBy(o => o.BarIndex))
        {
            if (!TryResolve(scenario, order, conventions, out var fillBarIndex, out var price, out var unfilled))
            {
                warnings.Add(unfilled);
                continue;
            }

            var fillBar = scenario.Bars[fillBarIndex];
            var fee = order.Quantity * scenario.PerUnitCommission;
            fills.Add(new NormalizedFill(order.BarIndex, order.Side, order.Quantity, price, fee, currency, fillBar.CloseTimeUtc,
                $"reference-{order.BarIndex}-{order.Side}-{order.Type}-{fillBarIndex}", order.Type, order.LimitPrice, order.StopPrice));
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
        if (scenario.HasStopMarketOrders)
            assumptions[EngineAssumptionKeys.StopMarketFillConvention] = stopMarketFillConvention!;
        if (scenario.HasStopLimitOrders)
            assumptions[EngineAssumptionKeys.StopLimitFillConvention] = stopLimitFillConvention!;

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

    private sealed record Conventions(string Fill, string? Limit, string? StopMarket, string? StopLimit);

    private static bool TryResolve(EngineScenario scenario, ScheduledOrder order, Conventions conventions,
        out int fillBarIndex, out decimal price, out string unfilled)
    {
        fillBarIndex = -1;
        price = 0m;
        unfilled = string.Empty;
        var bars = scenario.Bars;
        var fillConvention = conventions.Fill;

        if (order.Type is ScenarioOrderType.StopMarket or ScenarioOrderType.StopLimit)
        {
            var stop = order.StopPrice!.Value;
            var triggered = false;
            for (var i = order.BarIndex + 1; i < bars.Count; i++)
            {
                var filled = order.Type == ScenarioOrderType.StopMarket
                    ? StopFillConventions.TryFillStopMarket(conventions.StopMarket!, order.Side, stop, bars[i], out price)
                    : StopFillConventions.TryFillStopLimit(conventions.StopLimit!, order.Side, stop, order.LimitPrice!.Value, bars[i], ref triggered, out price);
                if (filled)
                {
                    fillBarIndex = i;
                    return true;
                }
            }

            unfilled = $"{order.Type} {order.Side.ToString().ToLowerInvariant()} at bar {order.BarIndex} (stop {CanonicalDecimal.Format(stop)}"
                + (order.LimitPrice is { } l ? $", limit {CanonicalDecimal.Format(l)}" : string.Empty)
                + $") is still working when the scenario ends{(triggered ? " (triggered)" : string.Empty)} and does not fill.";
            return false;
        }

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
        var convention = conventions.Limit!;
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
