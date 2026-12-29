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
    public const string Version = "1.4.0";

    /// <param name="scenario">The scenario to evaluate.</param>
    /// <param name="fillConvention">Market-order convention, one of <see cref="BarFillConventions"/>.</param>
    /// <param name="limitFillConvention">
    /// Limit-order convention, one of <see cref="LimitFillConventions"/>. Required when the scenario
    /// has limit orders; a scenario with limit orders and no convention is rejected, never guessed.
    /// </param>
    /// <param name="stopMarketFillConvention">One of <see cref="StopFillConventions.StopMarket"/>; required with stop-market orders.</param>
    /// <param name="stopLimitFillConvention">One of <see cref="StopFillConventions.StopLimit"/>; required with stop-limit orders.</param>
    /// <param name="barLiquidityConvention">
    /// One of <see cref="BarLiquidityConventions"/>, or null for <see cref="BarLiquidityConventions.Unlimited"/>
    /// without declaring it. A named convention is declared in the result's assumptions.
    /// </param>
    /// <param name="participationRate">The cap for <see cref="BarLiquidityConventions.NextBarParticipationCapRemainderExpires"/>; required with it, refused otherwise.</param>
    /// <param name="dayTimeInForceConvention">One of <see cref="TimeInForceConventions.Day"/>; required with day orders.</param>
    /// <param name="immediateOrCancelConvention">One of <see cref="TimeInForceConventions.ImmediateOrCancel"/>; required with immediate-or-cancel orders.</param>
    public static EngineRunResult Calculate(EngineScenario scenario, string fillConvention, string? limitFillConvention = null,
        string? stopMarketFillConvention = null, string? stopLimitFillConvention = null,
        string? barLiquidityConvention = null, decimal? participationRate = null,
        string? dayTimeInForceConvention = null, string? immediateOrCancelConvention = null)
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

        if (scenario.HasDayOrders && !TimeInForceConventions.IsKnownDay(dayTimeInForceConvention))
        {
            return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported:
                [$"The scenario has day orders; name a day time-in-force convention ({string.Join(", ", TimeInForceConventions.Day)})."]);
        }

        if (scenario.HasImmediateOrCancelOrders && !TimeInForceConventions.IsKnownImmediateOrCancel(immediateOrCancelConvention))
        {
            return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported:
                [$"The scenario has immediate-or-cancel orders; name an immediate-or-cancel convention ({string.Join(", ", TimeInForceConventions.ImmediateOrCancel)})."]);
        }

        var liquidityProblem = CheckLiquidity(scenario, fillConvention, barLiquidityConvention, participationRate);
        if (liquidityProblem is not null)
            return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported: [liquidityProblem]);
        var liquidity = barLiquidityConvention ?? BarLiquidityConventions.Unlimited;
        var lastPrintSizes = liquidity == BarLiquidityConventions.LastPrintSizeThenOneTickThrough
            ? BarLiquidityConventions.LastPrintSizes(scenario.Bars)
            : null;

        var conventions = new Conventions(fillConvention, limitFillConvention, stopMarketFillConvention, stopLimitFillConvention,
            dayTimeInForceConvention, immediateOrCancelConvention);

        var currency = scenario.Instrument.Currency.ToUpperInvariant();
        var multiplier = scenario.Instrument.ContractMultiplier;
        var fills = new List<NormalizedFill>();
        var warnings = new List<string>();

        // Under the participation cap every market order filling on a bar draws on one budget for that
        // bar, buys before sells and then in placement order, as Meridian's native engine visits them.
        // The sort is stable, so other conventions keep the scenario's order (and their evidence hashes).
        var participationCap = liquidity == BarLiquidityConventions.NextBarParticipationCapRemainderExpires;
        var remainingBudget = new Dictionary<int, long>();
        foreach (var order in scenario.Orders.OrderBy(o => o.BarIndex)
                     .ThenBy(o => participationCap && o.Side != ScenarioOrderSide.Buy ? 1 : 0))
        {
            if (order.Type == ScenarioOrderType.Market && liquidity != BarLiquidityConventions.Unlimited)
            {
                AddLiquidityLimitedMarketFills(scenario, order, liquidity, participationRate, lastPrintSizes, remainingBudget,
                    currency, fills, warnings);
                continue;
            }

            if (!TryResolve(scenario, order, conventions, out var fillBarIndex, out var price, out var unfilled))
            {
                warnings.Add(unfilled);
                continue;
            }

            var fillBar = scenario.Bars[fillBarIndex];
            var fee = order.Quantity * scenario.PerUnitCommission;
            var tif = order.TimeInForce == ScenarioTimeInForce.GoodTilCancelled ? string.Empty : "-" + order.TimeInForce;
            fills.Add(new NormalizedFill(order.BarIndex, order.Side, order.Quantity, price, fee, currency, fillBar.CloseTimeUtc,
                $"reference-{order.BarIndex}-{order.Side}-{order.Type}{tif}-{fillBarIndex}", order.Type, order.LimitPrice, order.StopPrice,
                order.TimeInForce));
        }

        // Cash and position depend only on the set of fills, but apply them in event order so the
        // calculation reads as the account would have moved.
        var cash = scenario.StartingCash;
        var position = 0m;
        foreach (var fill in fills.OrderBy(f => f.EventTimeUtc).ThenBy(f => f.SubmittedBarIndex).ThenBy(f => f.Side))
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

            // A liquidity cap that fills a buy only in part can leave a later sell larger than the
            // holding. Refuse rather than model a short sale in a cash account. Uncapped runs keep their
            // earlier behaviour (and hashes): their schedules are already checked by Validate.
            if (position < 0 && liquidity != BarLiquidityConventions.Unlimited)
            {
                return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported:
                    [$"Under {liquidity} the sell submitted at bar {fill.SubmittedBarIndex} exceeds the shares held; scenarios model a cash account and never sell short."]);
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
        if (barLiquidityConvention is not null)
            assumptions[EngineAssumptionKeys.BarLiquidityConvention] = barLiquidityConvention;
        if (participationRate is { } rate)
            assumptions[EngineAssumptionKeys.ParticipationRate] = CanonicalDecimal.Format(rate);
        if (scenario.HasDayOrders)
            assumptions[EngineAssumptionKeys.DayTimeInForceConvention] = dayTimeInForceConvention!;
        if (scenario.HasImmediateOrCancelOrders)
            assumptions[EngineAssumptionKeys.ImmediateOrCancelConvention] = immediateOrCancelConvention!;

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

    private static string? CheckLiquidity(EngineScenario scenario, string fillConvention, string? liquidity, decimal? participationRate)
    {
        // The native engine fills nothing on a bar that traded nothing, even uncapped
        // (backtesting-009); the unlimited reference would fill it in full, so it is not characterised.
        if (liquidity is null || liquidity == BarLiquidityConventions.Unlimited)
        {
            for (var index = 0; index < scenario.Bars.Count; index++)
            {
                if (scenario.Bars[index].Volume <= 0)
                {
                    return $"Bar {index} has no traded volume. Meridian's native engine fills nothing on such a bar, "
                        + $"so the {BarLiquidityConventions.Unlimited} convention is not characterised for it.";
                }
            }
        }

        if (liquidity is null)
            return participationRate is null ? null : "A participation rate needs the participation-cap liquidity convention.";
        if (!BarLiquidityConventions.IsKnown(liquidity))
            return $"Unknown bar liquidity convention '{liquidity}' ({string.Join(", ", BarLiquidityConventions.All)}).";
        if (liquidity == BarLiquidityConventions.NextBarParticipationCapRemainderExpires)
        {
            if (participationRate is not (> 0m and <= 1m))
                return "The participation-cap convention needs a participation rate in (0, 1].";
            if (fillConvention != BarFillConventions.NextBarOpenCloseMidpoint)
                return $"The participation-cap convention is characterised only with {BarFillConventions.NextBarOpenCloseMidpoint} fills.";
            if (scenario.Orders.Any(o => o.Type != ScenarioOrderType.Market))
                return "The participation-cap convention is characterised for market orders only; limit and stop orders are not evaluated under a cap.";
            return null;
        }

        if (participationRate is not null)
            return $"A participation rate applies only to {BarLiquidityConventions.NextBarParticipationCapRemainderExpires}.";
        if (liquidity == BarLiquidityConventions.LastPrintSizeThenOneTickThrough)
        {
            if (fillConvention != BarFillConventions.SubmissionBarClose)
                return $"The last-print-size convention is characterised only with {BarFillConventions.SubmissionBarClose} fills.";
            var oversized = scenario.Orders.FirstOrDefault(o => o.Type != ScenarioOrderType.Market
                && scenario.Bars.Skip(o.BarIndex).Any(b => o.Quantity > BarLiquidityConventions.QuarterPrintSizes(b.Volume).Quarter));
            if (oversized is not null)
            {
                return $"The {oversized.Type} order at bar {oversized.BarIndex} is larger than a quarter of a bar's volume; "
                    + "NautilusTrader's split fills for such orders are not characterised.";
            }
        }

        return null;
    }

    private static void AddLiquidityLimitedMarketFills(EngineScenario scenario, ScheduledOrder order, string liquidity, decimal? participationRate,
        IReadOnlyList<long>? lastPrintSizes, Dictionary<int, long> remainingBudget, string currency, List<NormalizedFill> fills,
        List<string> warnings)
    {
        var bars = scenario.Bars;
        var side = order.Side.ToString().ToLowerInvariant();
        if (liquidity == BarLiquidityConventions.LastPrintSizeThenOneTickThrough)
        {
            var bar = bars[order.BarIndex];
            var atClose = Math.Min(order.Quantity, lastPrintSizes![order.BarIndex]);
            AddFill(atClose, bar.Close, "print");
            var remainder = order.Quantity - atClose;
            if (remainder > 0)
            {
                var tick = 1m / Pow10(scenario.Instrument.PricePrecision);
                AddFill(remainder, order.Side == ScenarioOrderSide.Buy ? bar.Close + tick : bar.Close - tick, "through");
            }

            void AddFill(decimal quantity, decimal price, string part)
                => fills.Add(new NormalizedFill(order.BarIndex, order.Side, quantity, price, quantity * scenario.PerUnitCommission, currency,
                    bar.CloseTimeUtc, $"reference-{order.BarIndex}-{order.Side}-Market-{order.BarIndex}-{part}"));
            return;
        }

        if (order.BarIndex + 1 >= bars.Count)
        {
            warnings.Add($"Order at bar {order.BarIndex} has no next bar and does not fill.");
            return;
        }

        var fillBarIndex = order.BarIndex + 1;
        var fillBar = bars[fillBarIndex];
        var cap = BarLiquidityConventions.ParticipationCap(fillBar.Volume, participationRate!.Value);
        var available = remainingBudget.TryGetValue(fillBarIndex, out var remaining) ? remaining : cap;
        var filled = Math.Min(order.Quantity, available);
        remainingBudget[fillBarIndex] = available - (long)filled;
        if (filled > 0)
        {
            fills.Add(new NormalizedFill(order.BarIndex, order.Side, filled, (fillBar.Open + fillBar.Close) / 2m,
                filled * scenario.PerUnitCommission, currency, fillBar.CloseTimeUtc,
                $"reference-{order.BarIndex}-{order.Side}-Market-{order.BarIndex + 1}"));
        }

        if (filled < order.Quantity)
        {
            warnings.Add($"Market {side} at bar {order.BarIndex} filled {CanonicalDecimal.Format(filled)} of {CanonicalDecimal.Format(order.Quantity)}: "
                + $"the cap allows {cap} of bar {fillBarIndex}'s {fillBar.Volume} volume across all orders on it, {available} of it was left for this order, "
                + "and the remainder expires at that session's end.");
        }
    }

    private static decimal Pow10(int exponent)
    {
        var value = 1m;
        for (var i = 0; i < exponent; i++)
            value *= 10m;
        return value;
    }

    private sealed record Conventions(string Fill, string? Limit, string? StopMarket, string? StopLimit, string? Day, string? ImmediateOrCancel);

    /// <summary>The last bar a limit or stop order may fill on: the scenario end, or a day order's expiry.</summary>
    private static int LastWorkingBar(EngineScenario scenario, ScheduledOrder order, Conventions conventions)
        => order.TimeInForce == ScenarioTimeInForce.Day
            ? TimeInForceConventions.LastEligibleBarForDayOrder(conventions.Day!, scenario, order.BarIndex)
            : scenario.Bars.Count - 1;

    private static string StillWorking(EngineScenario scenario, ScheduledOrder order, Conventions conventions)
    {
        if (order.TimeInForce != ScenarioTimeInForce.Day)
            return "is still working when the scenario ends";
        var last = LastWorkingBar(scenario, order, conventions);
        return last < scenario.Bars.Count - 1
            ? $"is a day order that expired after bar {last} under {conventions.Day}"
            : "is a day order still working when the scenario ends";
    }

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
            var lastStopBar = LastWorkingBar(scenario, order, conventions);
            for (var i = order.BarIndex + 1; i <= lastStopBar; i++)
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
                + $") {StillWorking(scenario, order, conventions)}{(triggered ? " (triggered)" : string.Empty)} and does not fill.";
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
        var label = $"Limit {order.Side.ToString().ToLowerInvariant()} at bar {order.BarIndex} ({CanonicalDecimal.Format(limit)})";
        if (order.TimeInForce == ScenarioTimeInForce.ImmediateOrCancel)
        {
            if (conventions.ImmediateOrCancel == TimeInForceConventions.IocAtSubmissionCloseThenCancel)
            {
                // Judged once against the close it was placed at; the limit convention plays no part.
                if (LimitFillConventions.IsMarketable(order.Side, limit, bars[order.BarIndex].Close))
                {
                    fillBarIndex = order.BarIndex;
                    price = bars[order.BarIndex].Close;
                    return true;
                }

                unfilled = $"{label} is immediate-or-cancel and not marketable at the {CanonicalDecimal.Format(bars[order.BarIndex].Close)} "
                    + "submission close; it is cancelled at submission and does not fill.";
                return false;
            }

            var next = order.BarIndex + 1;
            if (next < bars.Count && LimitFillConventions.TryFillWorkingOrder(convention, order.Side, limit, bars[next], out price))
            {
                fillBarIndex = next;
                return true;
            }

            unfilled = next < bars.Count
                ? $"{label} is immediate-or-cancel, does not fill on bar {next} under {convention}, and is cancelled."
                : $"{label} is immediate-or-cancel with no next bar and does not fill.";
            return false;
        }

        if (LimitFillConventions.FillsMarketableAtSubmission(convention)
            && LimitFillConventions.IsMarketable(order.Side, limit, bars[order.BarIndex].Close))
        {
            fillBarIndex = order.BarIndex;
            price = bars[order.BarIndex].Close;
            return true;
        }

        var lastLimitBar = LastWorkingBar(scenario, order, conventions);
        for (var i = order.BarIndex + 1; i <= lastLimitBar; i++)
        {
            if (LimitFillConventions.TryFillWorkingOrder(convention, order.Side, limit, bars[i], out price))
            {
                fillBarIndex = i;
                return true;
            }
        }

        unfilled = $"{label} {StillWorking(scenario, order, conventions)} and does not fill.";
        return false;
    }
}
