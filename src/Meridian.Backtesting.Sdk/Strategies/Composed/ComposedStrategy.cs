using System.Globalization;
using System.Text;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>What happened in one journalled decision.</summary>
public enum ComposedStrategyAction
{
    /// <summary>The base positions were ordered.</summary>
    EstablishBase,

    /// <summary>A rule's entry condition held but the entry was blocked.</summary>
    Blocked,

    /// <summary>A rule opened a trade.</summary>
    Enter,

    /// <summary>A rule closed its trade.</summary>
    Exit,

    /// <summary>A rebalance placed orders toward its target weights.</summary>
    Rebalance,

    /// <summary>A halt condition stopped the strategy from opening new positions.</summary>
    Halt,

    /// <summary>A timed halt ended.</summary>
    Resume
}

/// <summary>One decision recorded in the journal.</summary>
/// <param name="Rule">Rule or rebalance that decided; <c>null</c> for the base allocation and for halts.</param>
/// <param name="Action">What happened.</param>
/// <param name="Reason">The filter that blocked an entry, the exit condition that fired, or the halt reason.</param>
/// <param name="Notional">Dollar size ordered.</param>
public sealed record ComposedStrategyEvent(
    string? Rule,
    ComposedStrategyAction Action,
    string? Reason = null,
    decimal? Notional = null);

/// <summary>
/// One trading day of a <see cref="ComposedStrategy"/> run: every series value and every
/// decision, so any date can be explained after the fact.
/// </summary>
/// <param name="Date">Trading day.</param>
/// <param name="Series">Value of each series that day; <c>null</c> where it could not be computed.</param>
/// <param name="Events">Decisions taken that day, in evaluation order; empty on a quiet day.</param>
public sealed record ComposedStrategyObservation(
    DateOnly Date,
    IReadOnlyDictionary<string, double?> Series,
    IReadOnlyList<ComposedStrategyEvent> Events);

/// <summary>
/// Runs a <see cref="StrategyDefinition"/> as a backtest strategy.
/// </summary>
/// <remarks>
/// <para>
/// Each trading day, at day end, the strategy rolls every instrument forward, evaluates the
/// series in order, checks the halt conditions, buys the base allocation once every base
/// instrument has a price, and then lets each trade rule and each rebalance act.
/// </para>
/// <para>
/// Orders are good-til-cancelled and are filled by the engine from the next bar. Legs are sized
/// at the signal close, so the move between signal and fill is absorbed by cash left outside
/// the base allocation; in a long-only definition, closing a trade buys back only what cash
/// allows. Run with <see cref="BacktestRequest.MaxParticipationRate"/> set so thin days fill
/// partially.
/// </para>
/// <para>
/// A definition is compiled in the constructor; if it cannot run, a
/// <see cref="StrategyDefinitionException"/> carries every finding.
/// </para>
/// </remarks>
public sealed class ComposedStrategy : BacktestStrategyBase, IBacktestOrderTerminationObserver
{
    private readonly StrategyDefinition _definition;
    private readonly CompiledStrategyDefinition _compiled;
    private readonly StrategyInstrumentSnapshot[] _instruments;
    private readonly Dictionary<string, int> _symbolIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly TradeRuleState[] _rules;
    private readonly RebalanceState[] _rebalances;
    private readonly StrategyEvaluationContext _context;
    private readonly Dictionary<Guid, WorkingOrder> _orders = [];
    private readonly List<ComposedStrategyObservation> _journal = [];
    private bool _baseOrdered;
    private int? _haltedUntilDay;
    private bool _haltedForGood;
    private string? _haltReason;

    /// <summary>Compiles <paramref name="definition"/> into a runnable strategy.</summary>
    /// <param name="definition">What to run.</param>
    /// <param name="extensions">Vocabulary the definition is written in; the built-in one when omitted.</param>
    /// <param name="referenceData">Recorded instrument terms and dividend history the definition may read; none when omitted.</param>
    /// <exception cref="StrategyDefinitionException">The definition has errors.</exception>
    public ComposedStrategy(
        StrategyDefinition definition, StrategyExtensions? extensions = null, StrategyReferenceData? referenceData = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        _definition = definition;
        _compiled = CompiledStrategyDefinition.Compile(definition, extensions ?? StrategyExtensions.CreateDefault(), referenceData);
        if (_compiled.HasErrors)
            throw new StrategyDefinitionException(_compiled.Diagnostics);

        _instruments = _compiled.Instruments;
        for (var i = 0; i < _instruments.Length; i++)
            _symbolIndex[_instruments[i].Symbol] = i;
        _rules = [.. _compiled.Rules.Select(rule => new TradeRuleState(rule))];
        _rebalances = [.. _compiled.Rebalances.Select(rebalance => new RebalanceState(rebalance))];
        _context = new StrategyEvaluationContext(_instruments, _compiled.Series.Length);
    }

    /// <inheritdoc/>
    public override string Name => _definition.Name;

    /// <summary>The definition this strategy runs.</summary>
    public StrategyDefinition Definition => _definition;

    /// <summary>Warnings found when the definition was compiled.</summary>
    public IReadOnlyList<StrategyDefinitionDiagnostic> Diagnostics => _compiled.Diagnostics;

    /// <summary>One row per trading day: series values and decisions.</summary>
    public IReadOnlyList<ComposedStrategyObservation> Journal => _journal;

    /// <summary>Symbols the definition declares, for <see cref="BacktestRequest.Symbols"/>.</summary>
    public IReadOnlyList<string> Symbols => [.. _instruments.Select(instrument => instrument.Symbol)];

    /// <summary>Names of the rules that currently have an open trade.</summary>
    public IReadOnlyList<string> OpenTrades => [.. _rules.Where(rule => rule.Open is not null).Select(rule => rule.Rule.Name)];

    /// <summary>The reason the strategy is currently halted, or <c>null</c> when it is not.</summary>
    public string? HaltReason => IsHalted ? _haltReason : null;

    private bool IsHalted => _haltedForGood || _haltedUntilDay is not null;

    /// <summary>
    /// Writes the journal as CSV: one row per trading day with a column per series, then the
    /// day's decisions as <c>rule:action:reason</c> separated by <c>|</c>.
    /// </summary>
    public string JournalToCsv()
    {
        var names = _compiled.Series.Select(series => series.Name).ToArray();
        var csv = new StringBuilder("date");
        foreach (var name in names)
            csv.Append(',').Append(name);
        csv.Append(",events\n");

        foreach (var row in _journal)
        {
            csv.Append(row.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            foreach (var name in names)
                csv.Append(',').Append(row.Series[name]?.ToString("R", CultureInfo.InvariantCulture));
            csv.Append(',').AppendJoin('|', row.Events.Select(e => $"{e.Rule}:{e.Action}:{e.Reason}")).Append('\n');
        }

        return csv.ToString();
    }

    /// <inheritdoc/>
    public override void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        if (!_symbolIndex.TryGetValue(bar.Symbol, out var index))
            return;

        _instruments[index].PendingBar = bar;
        _instruments[index].PendingBarDate = ctx.CurrentDate;
    }

    /// <inheritdoc/>
    public override void OnOrderFill(FillEvent fill, IBacktestContext ctx)
    {
        if (!_orders.TryGetValue(fill.OrderId, out var order))
            return;

        var quantity = Math.Abs(fill.FilledQuantity);
        if (order.EntryLeg is { } leg)
        {
            leg.FilledQuantity += quantity;
            leg.FilledNotional += quantity * fill.FillPrice;
        }

        order.Remaining -= quantity;
        if (order.Remaining <= 0)
            _orders.Remove(fill.OrderId);
    }

    /// <inheritdoc/>
    public void OnOrderTerminated(Guid orderId) => _orders.Remove(orderId);

    /// <inheritdoc/>
    public override void OnDayEnd(DateOnly date, IBacktestContext ctx)
    {
        if (!_instruments.Any(instrument => instrument.PendingBarDate == date))
            return; // weekend, holiday, or a day outside every instrument's data

        BeginDay(date, ctx);
        CancelExpiredEntryOrders(ctx);
        EvaluateSeries();

        var events = new List<ComposedStrategyEvent>();
        UpdateHalt(ctx, events);

        if (!_baseOrdered && _compiled.BaseAllocations.Length > 0)
        {
            // Rules and rebalances wait for the base: they are sized against positions it creates.
            if (!IsHalted && _compiled.BaseAllocations.All(allocation => _instruments[allocation.Instrument].Close is not null))
            {
                PlaceBaseOrders(ctx);
                events.Add(new ComposedStrategyEvent(null, ComposedStrategyAction.EstablishBase));
            }
        }
        else
        {
            foreach (var rule in _rules)
            {
                if (Decide(rule, ctx) is { } decision)
                    events.Add(decision);
            }

            foreach (var rebalance in _rebalances)
            {
                if (Rebalance(rebalance, ctx) is { } decision)
                    events.Add(decision);
            }
        }

        var values = new Dictionary<string, double?>(_compiled.Series.Length, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _compiled.Series.Length; i++)
            values[_compiled.Series[i].Name] = _context.SeriesValues[i];
        _journal.Add(new ComposedStrategyObservation(date, values, events));
        _context.PreviousPortfolioValue = _context.PortfolioValue;
    }

    // ------------------------------------------------------------------ //
    //  Daily state                                                         //
    // ------------------------------------------------------------------ //

    private void BeginDay(DateOnly date, IBacktestContext ctx)
    {
        _context.Date = date;
        _context.TradingDay++;
        _context.PortfolioValue = ctx.PortfolioValue;
        _context.Cash = ctx.Cash;
        _context.PeakPortfolioValue = Math.Max(_context.PeakPortfolioValue, ctx.PortfolioValue);
        _context.HoldingDays = null;
        _context.TradeReturn = null;
        _context.DaysSinceExit = null;

        foreach (var instrument in _instruments)
        {
            instrument.CloseDay(instrument.PendingBarDate == date);
            instrument.Position = 0;
        }

        foreach (var (symbol, position) in ctx.Positions)
        {
            if (_symbolIndex.TryGetValue(symbol, out var index))
                _instruments[index].Position = position.Quantity;
        }
    }

    private void EvaluateSeries()
    {
        if (_definition.Data.ResetWindowsOnGap && _instruments.Any(instrument => instrument.IsStale))
        {
            foreach (var series in _compiled.Series)
            {
                foreach (var call in series.Stateful)
                    call.Reset();
            }
        }

        Array.Clear(_context.SeriesValues);
        for (var i = 0; i < _compiled.Series.Length; i++)
        {
            foreach (var call in _compiled.Series[i].Stateful)
                call.Advance(_context);
            _context.SeriesValues[i] = _compiled.Series[i].Expression!.Evaluate(_context);
        }
    }

    private void UpdateHalt(IBacktestContext ctx, List<ComposedStrategyEvent> events)
    {
        if (_haltedUntilDay is { } until && _context.TradingDay >= until)
        {
            _haltedUntilDay = null;
            events.Add(new ComposedStrategyEvent(null, ComposedStrategyAction.Resume, _haltReason));
        }

        if (IsHalted)
            return;

        foreach (var halt in _compiled.Halts)
        {
            if (!halt.When.IsTrue(_context))
                continue;

            _haltReason = halt.Reason;
            if (halt.ResumeAfterDays == 0)
                _haltedForGood = true;
            else
                _haltedUntilDay = _context.TradingDay + halt.ResumeAfterDays;
            events.Add(new ComposedStrategyEvent(null, ComposedStrategyAction.Halt, halt.Reason));

            if (halt.CloseOpenTrades)
            {
                foreach (var rule in _rules.Where(rule => rule.Open is not null))
                {
                    Unwind(rule, ctx);
                    events.Add(new ComposedStrategyEvent(rule.Rule.Name, ComposedStrategyAction.Exit, $"halt:{halt.Reason}"));
                }
            }

            return;
        }
    }

    // ------------------------------------------------------------------ //
    //  Trade rules                                                         //
    // ------------------------------------------------------------------ //

    private ComposedStrategyEvent? Decide(TradeRuleState state, IBacktestContext ctx)
    {
        var rule = state.Rule;
        _context.DaysSinceExit = state.LastExitDay is { } exitDay ? _context.TradingDay - exitDay : null;
        try
        {
            if (state.Open is { } trade)
            {
                _context.HoldingDays = _context.TradingDay - trade.EntryTradingDay;
                _context.TradeReturn = TradeReturn(trade);
                var reason = rule.Exits.FirstOrDefault(exit => exit.When.IsTrue(_context)).Reason;
                if (reason is null)
                    return null;

                Unwind(state, ctx);
                return new ComposedStrategyEvent(rule.Name, ComposedStrategyAction.Exit, reason);
            }

            if (!rule.Entry.IsTrue(_context))
                return null;

            foreach (var (reason, requirement) in rule.Filters)
            {
                if (!requirement.IsTrue(_context))
                    return Blocked(rule, reason);
            }

            if (IsHalted)
                return Blocked(rule, $"halted:{_haltReason}");
            if (state.LastExitDay is { } last && _context.TradingDay - last <= rule.CooldownDays)
                return Blocked(rule, "cooldown");
            if (_orders.Values.Any(order => rule.Legs.Any(leg => leg.Instrument == order.Instrument)))
                return Blocked(rule, "orders_working");
            if (_rules.Count(candidate => candidate.Open is not null) >= _definition.MaxOpenTrades)
                return Blocked(rule, "max_open_trades");

            var notional = Enter(state, ctx);
            return notional is null
                ? Blocked(rule, "size_too_small")
                : new ComposedStrategyEvent(rule.Name, ComposedStrategyAction.Enter, Notional: notional);
        }
        finally
        {
            _context.HoldingDays = null;
            _context.TradeReturn = null;
            _context.DaysSinceExit = null;
        }
    }

    private static ComposedStrategyEvent Blocked(CompiledTradeRule rule, string reason) =>
        new(rule.Name, ComposedStrategyAction.Blocked, reason);

    private void PlaceBaseOrders(IBacktestContext ctx)
    {
        foreach (var (index, weight) in _compiled.BaseAllocations)
        {
            var quantity = (long)Math.Floor(_context.PortfolioValue * weight / _instruments[index].Close!.Value);
            if (quantity > 0)
                Place(ctx, index, quantity, new OrderStyle(), owner: null, entryLeg: null, expires: false);
        }

        _baseOrdered = true;
    }

    /// <summary>Opens a trade and returns its dollar size, or <c>null</c> when a leg rounds to nothing.</summary>
    private decimal? Enter(TradeRuleState state, IBacktestContext ctx)
    {
        var rule = state.Rule;
        if (rule.Notional.Evaluate(_context) is not { } requested || requested <= 0d || requested > (double)decimal.MaxValue / 2)
            return null;
        if (rule.Legs.Any(leg => _instruments[leg.Instrument].Close is null))
            return null;

        var notional = (decimal)requested;
        var sells = rule.Legs.Where(leg => leg.Side == TradeLegSide.Sell).ToArray();
        var buys = rule.Legs.Where(leg => leg.Side == TradeLegSide.Buy).ToArray();
        var planned = new List<(CompiledLeg Leg, long Quantity)>();

        var sellValue = 0m;
        var sellWeight = sells.Sum(leg => leg.Weight);
        foreach (var leg in sells)
        {
            var instrument = _instruments[leg.Instrument];
            var price = instrument.Close!.Value;
            var quantity = (long)Math.Floor(notional * leg.Weight / sellWeight / price);
            if (!_definition.AllowShort)
                quantity = Math.Min(quantity, Math.Max(0L, instrument.Position));
            planned.Add((leg, quantity));
            sellValue += quantity * price;
        }

        // With sell legs the buys spend what the sells are expected to raise, so the trade
        // funds itself even when a sell is capped by the shares held.
        var buyBudget = sells.Length > 0 ? sellValue : notional;
        var buyWeight = buys.Sum(leg => leg.Weight);
        foreach (var leg in buys)
        {
            var price = _instruments[leg.Instrument].Close!.Value;
            planned.Add((leg, (long)Math.Floor(buyBudget * leg.Weight / buyWeight / price)));
        }

        if (planned.Any(plan => plan.Quantity < 1))
            return null;

        var trade = new OpenTrade(_context.TradingDay);
        state.Open = trade;
        foreach (var (leg, quantity) in planned)
        {
            var filled = new FilledLeg(leg);
            trade.Legs.Add(filled);
            Place(
                ctx, leg.Instrument, leg.Side == TradeLegSide.Sell ? -quantity : quantity,
                rule.EntryOrder, state, filled, expires: rule.EntryOrderWorkingDays > 0);
        }

        return buyBudget;
    }

    /// <summary>
    /// Return of the trade against not having traded: the gain on what was bought, less the
    /// gain forgone on what was sold, over the money moved. Null until something has filled.
    /// </summary>
    private double? TradeReturn(OpenTrade trade)
    {
        var bought = 0m;
        var sold = 0m;
        var pnl = 0m;
        foreach (var leg in trade.Legs)
        {
            if (_instruments[leg.Leg.Instrument].LastBar is not { } bar)
                return null;
            var value = leg.FilledQuantity * bar.Close;
            if (leg.Leg.Side == TradeLegSide.Buy)
            {
                bought += leg.FilledNotional;
                pnl += value - leg.FilledNotional;
            }
            else
            {
                sold += leg.FilledNotional;
                pnl += leg.FilledNotional - value;
            }
        }

        var moved = sold > 0m ? sold : bought;
        return moved <= 0m ? null : (double)(pnl / moved);
    }

    /// <summary>
    /// Reverses whatever part of the trade filled. Long-only: sells what was bought and buys
    /// back what was sold with those proceeds, capped at the cash on hand so an entry that cost
    /// more than its sale raised is repaid here. With short selling allowed, each leg is simply
    /// reversed share for share, which also covers any short the entry opened.
    /// </summary>
    private void Unwind(TradeRuleState state, IBacktestContext ctx)
    {
        var rule = state.Rule;
        var trade = state.Open!;
        state.Open = null;
        state.LastExitDay = _context.TradingDay;
        foreach (var (orderId, order) in _orders.ToArray())
        {
            if (order.EntryLeg is not null && order.Owner == state)
            {
                ctx.CancelOrder(orderId);
                _orders.Remove(orderId);
            }
        }

        var proceeds = 0m;
        foreach (var leg in trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Buy))
        {
            var instrument = _instruments[leg.Leg.Instrument];
            var quantity = _definition.AllowShort
                ? leg.FilledQuantity
                : Math.Min(leg.FilledQuantity, Math.Max(0L, instrument.Position));
            if (quantity <= 0 || instrument.LastBar is not { } bar)
                continue;
            Place(ctx, leg.Leg.Instrument, -quantity, rule.ExitOrder, state, entryLeg: null, expires: false);
            proceeds += quantity * bar.Close;
        }

        var sold = trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Sell).ToArray();
        var soldNotional = sold.Sum(leg => leg.FilledNotional);
        if (soldNotional <= 0m)
            return;

        var boughtNotional = trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Buy).Sum(leg => leg.FilledNotional);
        var redeploy = Math.Max(0m, Math.Min(
            proceeds + Math.Max(0m, soldNotional - boughtNotional),
            proceeds + _context.Cash));
        foreach (var leg in sold)
        {
            if (_instruments[leg.Leg.Instrument].LastBar is not { } bar)
                continue;
            var quantity = _definition.AllowShort
                ? leg.FilledQuantity
                : (long)Math.Floor(redeploy * leg.FilledNotional / soldNotional / bar.Close);
            if (quantity > 0)
                Place(ctx, leg.Leg.Instrument, quantity, rule.ExitOrder, state, entryLeg: null, expires: false);
        }
    }

    // ------------------------------------------------------------------ //
    //  Rebalances                                                          //
    // ------------------------------------------------------------------ //

    private ComposedStrategyEvent? Rebalance(RebalanceState state, IBacktestContext ctx)
    {
        var rebalance = state.Rebalance;
        if (IsHalted)
            return null;
        if (state.LastDay is { } last && _context.TradingDay - last < rebalance.EveryDays)
            return null;
        if (!rebalance.When.IsTrue(_context))
            return null;

        var portfolioValue = _context.PortfolioValue;
        var planned = new List<(int Instrument, long Quantity, decimal Value)>();
        foreach (var (index, weightExpression) in rebalance.Targets)
        {
            var instrument = _instruments[index];
            if (instrument.Close is not { } price)
                return new ComposedStrategyEvent(rebalance.Name, ComposedStrategyAction.Blocked, "missing_price");
            if (weightExpression.Evaluate(_context) is not { } weight || Math.Abs(weight) > 10d)
                return new ComposedStrategyEvent(rebalance.Name, ComposedStrategyAction.Blocked, "missing_weight");

            var target = (decimal)(_definition.AllowShort ? weight : Math.Max(0d, weight)) * portfolioValue;
            var difference = target - instrument.Position * price;
            if (Math.Abs(difference) < rebalance.Tolerance * portfolioValue)
                continue;

            var quantity = (long)Math.Truncate(difference / price);
            if (!_definition.AllowShort && quantity < 0)
                quantity = Math.Max(quantity, -Math.Max(0L, instrument.Position));
            if (quantity != 0)
                planned.Add((index, quantity, Math.Abs(quantity) * price));
        }

        state.LastDay = _context.TradingDay;
        if (planned.Count == 0)
            return null;

        // A rebalance replaces whatever its previous pass left working.
        foreach (var (orderId, order) in _orders.ToArray())
        {
            if (order.Owner == state)
            {
                ctx.CancelOrder(orderId);
                _orders.Remove(orderId);
            }
        }

        // Sells first, so the buys they fund are not placed against cash that is not there yet.
        foreach (var (index, quantity, _) in planned.OrderBy(plan => plan.Quantity))
            Place(ctx, index, quantity, rebalance.Order, state, entryLeg: null, expires: false);

        return new ComposedStrategyEvent(
            rebalance.Name, ComposedStrategyAction.Rebalance, Notional: planned.Sum(plan => plan.Value));
    }

    // ------------------------------------------------------------------ //
    //  Orders                                                              //
    // ------------------------------------------------------------------ //

    private void CancelExpiredEntryOrders(IBacktestContext ctx)
    {
        foreach (var (orderId, order) in _orders.ToArray())
        {
            if (!order.Expires || order.Owner is not TradeRuleState rule)
                continue;
            if (_context.TradingDay - order.PlacedTradingDay < rule.Rule.EntryOrderWorkingDays)
                continue;

            ctx.CancelOrder(orderId);
            _orders.Remove(orderId);
        }
    }

    private void Place(
        IBacktestContext ctx, int instrument, long signedQuantity, OrderStyle style, object? owner, FilledLeg? entryLeg, bool expires)
    {
        var snapshot = _instruments[instrument];
        decimal? limit = null;
        if (style.Type == StrategyOrderType.Limit && snapshot.LastBar is { } bar)
        {
            // Patient side of the close: a buy rests below it, a sell above it.
            var offset = style.LimitOffsetBps / 10_000m;
            limit = Math.Max(0.01m, Math.Round(bar.Close * (signedQuantity > 0 ? 1m - offset : 1m + offset), 2));
        }

        // Good-til-cancelled so a participation-capped remainder keeps working on later bars;
        // a Day order would expire after the first bar it could fill against.
        var orderId = ctx.PlaceOrder(new OrderRequest(
            snapshot.Symbol,
            signedQuantity,
            limit is null ? OrderType.Market : OrderType.Limit,
            LimitPrice: limit,
            TimeInForce: TimeInForce.GoodTilCancelled));
        _orders[orderId] = new WorkingOrder(instrument, owner, entryLeg, expires, _context.TradingDay)
        {
            Remaining = Math.Abs(signedQuantity)
        };
    }

    private sealed class TradeRuleState(CompiledTradeRule rule)
    {
        public CompiledTradeRule Rule { get; } = rule;
        public OpenTrade? Open { get; set; }
        public int? LastExitDay { get; set; }
    }

    private sealed class RebalanceState(CompiledRebalance rebalance)
    {
        public CompiledRebalance Rebalance { get; } = rebalance;
        public int? LastDay { get; set; }
    }

    private sealed class OpenTrade(int entryTradingDay)
    {
        public int EntryTradingDay { get; } = entryTradingDay;
        public List<FilledLeg> Legs { get; } = [];
    }

    private sealed class FilledLeg(CompiledLeg leg)
    {
        public CompiledLeg Leg { get; } = leg;
        public long FilledQuantity { get; set; }
        public decimal FilledNotional { get; set; }
    }

    private sealed class WorkingOrder(int instrument, object? owner, FilledLeg? entryLeg, bool expires, int placedTradingDay)
    {
        public int Instrument { get; } = instrument;
        public object? Owner { get; } = owner;
        public FilledLeg? EntryLeg { get; } = entryLeg;
        public bool Expires { get; } = expires;
        public int PlacedTradingDay { get; } = placedTradingDay;
        public long Remaining { get; set; }
    }
}
