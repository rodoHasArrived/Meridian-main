namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>Additions to and partial closes of an open trade.</summary>
public sealed partial class ComposedStrategy
{
    /// <summary>
    /// Runs at most one stage of an open trade a day: the first partial close whose condition
    /// holds, otherwise the first addition. Reducing comes first, so a day that calls for both
    /// lowers risk.
    /// </summary>
    private ComposedStrategyEvent? RunStage(TradeRuleState state, OpenTrade trade, IBacktestContext ctx)
    {
        var rule = state.Rule;
        for (var i = 0; i < rule.ScaleOuts.Length; i++)
        {
            var stage = rule.ScaleOuts[i];
            if (trade.ScaleOutsDone.Contains(i) || !stage.When.IsTrue(_context))
                continue;
            if (stage.Size.Evaluate(_context) is not { } fraction || fraction is <= 0d or >= 1d)
                return Blocked(rule, $"{stage.Reason}:invalid_fraction");
            if (_orders.Values.Any(order => order.ExitLeg is { } leg && trade.Legs.Contains(leg)))
                return Blocked(rule, $"{stage.Reason}:orders_working");
            // Whatever the entry has not bought yet is no longer wanted.
            CancelOrders(ctx, order => order.EntryLeg is not null && order.Owner == state);
            if (CloseShares(state, trade, ctx, (decimal)fraction) is not { } value)
                return Blocked(rule, $"{stage.Reason}:size_too_small");
            trade.ScaleOutsDone.Add(i);
            return new ComposedStrategyEvent(rule.Name, ComposedStrategyAction.ScaleOut, stage.Reason, value);
        }

        for (var i = 0; i < rule.ScaleIns.Length; i++)
        {
            var stage = rule.ScaleIns[i];
            if (trade.ScaleInsDone.Contains(i) || !stage.When.IsTrue(_context))
                continue;
            if (IsHalted)
                return Blocked(rule, $"{stage.Reason}:halted:{_haltReason}");
            if (_orders.Values.Any(order => rule.Legs.Any(leg => leg.Instrument == order.Instrument)))
                return Blocked(rule, $"{stage.Reason}:orders_working");
            if (PlanLegs(rule, stage.Size.Evaluate(_context), out var budget) is not { } planned)
                return Blocked(rule, $"{stage.Reason}:size_too_small");
            foreach (var (leg, quantity) in planned)
                PlaceEntry(state, trade, trade.Legs.First(filled => filled.Leg == leg), quantity, ctx);
            trade.ScaleInsDone.Add(i);
            return new ComposedStrategyEvent(rule.Name, ComposedStrategyAction.ScaleIn, stage.Reason, budget);
        }

        return null;
    }

    /// <summary>
    /// Orders the closing of a fraction of what the trade still has open, and returns its value at
    /// the latest close; <c>null</c> when it rounds to nothing.
    /// </summary>
    /// <remarks>
    /// Long-only: sells that fraction of what was bought and buys back what was sold with those
    /// proceeds less the same fraction of whatever the entry drew from cash, so an entry that
    /// cost more than its sale raised is repaid here. With short selling allowed, each leg is
    /// simply reversed share for share, which also covers any short the entry opened.
    /// </remarks>
    private decimal? CloseShares(TradeRuleState state, OpenTrade trade, IBacktestContext ctx, decimal fraction)
    {
        var rule = state.Rule;
        long Open(FilledLeg leg) => (long)Math.Floor((leg.FilledQuantity - leg.ExitQuantity) * fraction);

        var ordered = 0m;
        void Order(FilledLeg leg, long quantity, decimal price)
        {
            Place(ctx, leg.Leg.Instrument, quantity, rule.ExitOrder, state, entryLeg: null, expires: false, exitLeg: leg);
            ordered += Math.Abs(quantity) * price;
        }

        var proceeds = 0m;
        foreach (var leg in trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Buy))
        {
            var instrument = _instruments[leg.Leg.Instrument];
            var quantity = _definition.AllowShort ? Open(leg) : Math.Min(Open(leg), Math.Max(0L, instrument.Position));
            if (quantity <= 0 || instrument.LastBar is not { } bar)
                continue;
            Order(leg, -quantity, bar.Close);
            proceeds += quantity * bar.Close;
        }

        var sold = trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Sell).ToArray();
        var soldNotional = sold.Sum(leg => leg.FilledNotional);
        if (soldNotional > 0m)
        {
            // Legs can fill unevenly (a thin sell leg beside a liquid buy leg). Whatever the entry
            // spent beyond what its sales raised came out of cash and goes back to cash, so only the
            // remainder buys back the sold legs; an entry that raised more than it spent redeploys that too.
            var netRaised = sold.Sum(leg => leg.FilledNotional - leg.ExitNotional)
                - trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Buy).Sum(leg => leg.FilledNotional - leg.ExitNotional);
            var redeploy = Math.Max(0m, Math.Min(proceeds + fraction * netRaised, proceeds + _context.Cash));
            foreach (var leg in sold)
            {
                if (_instruments[leg.Leg.Instrument].LastBar is not { } bar)
                    continue;
                var quantity = _definition.AllowShort ? Open(leg) : (long)Math.Floor(redeploy * leg.FilledNotional / soldNotional / bar.Close);
                if (quantity > 0)
                    Order(leg, quantity, bar.Close);
            }
        }

        return ordered > 0m ? ordered : null;
    }
}
