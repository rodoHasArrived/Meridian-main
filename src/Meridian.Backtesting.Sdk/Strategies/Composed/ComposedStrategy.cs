using System.Globalization;
using System.Text;
using Meridian.Contracts.ReferenceRates;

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
    Resume,

    /// <summary>
    /// Under <c>aligned-v2</c> only: a halt, exit or rebalance gate had no value (a missing input,
    /// or a missing left side of <c>||</c>), so it did not act. Journaled on the first day of each
    /// unavailable stretch, the way the Strategy Designer reports an unavailable gate as a
    /// deferral rather than as false. <c>builder-v1</c> runs never record it.
    /// </summary>
    Unavailable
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
public sealed partial class ComposedStrategy : BacktestStrategyBase, IBacktestOrderTerminationObserver
{
    private readonly StrategyDefinition _definition;
    private readonly CompiledStrategyDefinition _compiled;
    private readonly StrategyInstrumentSnapshot[] _instruments;
    private readonly Dictionary<string, int> _symbolIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly TradeRuleState[] _rules;
    private readonly RebalanceState[] _rebalances;
    private readonly StrategyEvaluationContext _context;
    private readonly IReadOnlyDictionary<string, FredEconomicDataset> _economicDatasets;
    private readonly Dictionary<Guid, WorkingOrder> _orders = [];
    private readonly List<ComposedStrategyObservation> _journal = [];
    private readonly List<decimal?[]> _dailyCloses = [];
    private readonly List<OpenTrade> _trades = [];
    private readonly InstrumentCoverage[] _coverage;
    private int _daysWithCarriedPrice;
    private bool _baseOrdered;
    private int? _haltedUntilDay;
    private bool _haltedForGood;
    private string? _haltReason;
    private readonly bool[] _haltUnavailable;

    /// <summary>Compiles <paramref name="definition"/> into a runnable strategy.</summary>
    /// <param name="definition">What to run.</param>
    /// <param name="extensions">Vocabulary the definition is written in; the built-in one when omitted.</param>
    /// <param name="referenceData">Recorded instrument terms and dividend history the definition may read; none when omitted.</param>
    /// <param name="economicDatasets">Verified retained research datasets keyed by immutable receipt SHA-256. Omit outside a scoped research run.</param>
    /// <exception cref="StrategyDefinitionException">The definition has errors or lacks required economic evidence.</exception>
    public ComposedStrategy(
        StrategyDefinition definition, StrategyExtensions? extensions = null, StrategyReferenceData? referenceData = null,
        IReadOnlyDictionary<string, FredEconomicDataset>? economicDatasets = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        _definition = definition;
        _compiled = CompiledStrategyDefinition.Compile(definition, extensions ?? StrategyExtensions.CreateDefault(), referenceData);
        if (_compiled.HasErrors)
            throw new StrategyDefinitionException(_compiled.Diagnostics);

        _economicDatasets = economicDatasets is null
            ? new Dictionary<string, FredEconomicDataset>(StringComparer.Ordinal)
            : new Dictionary<string, FredEconomicDataset>(economicDatasets, StringComparer.Ordinal);
        ValidateEconomicDatasets();

        _instruments = _compiled.Instruments;
        for (var i = 0; i < _instruments.Length; i++)
            _symbolIndex[_instruments[i].Symbol] = i;
        _rules = [.. _compiled.Rules.Select(rule => new TradeRuleState(rule))];
        _rebalances = [.. _compiled.Rebalances.Select(rebalance => new RebalanceState(rebalance))];
        _haltUnavailable = new bool[_compiled.Halts.Length];
        _context = new StrategyEvaluationContext(_instruments, _compiled.Series.Length);
        _coverage = [.. _instruments.Select(_ => new InstrumentCoverage())];
    }

    /// <inheritdoc/>
    public override string Name => _definition.Name;

    /// <summary>The definition this strategy runs.</summary>
    public StrategyDefinition Definition => _definition;

    /// <summary>Warnings found when the definition was compiled.</summary>
    public IReadOnlyList<StrategyDefinitionDiagnostic> Diagnostics => _compiled.Diagnostics;

    /// <summary>One row per trading day: series values and decisions.</summary>
    public IReadOnlyList<ComposedStrategyObservation> Journal => _journal;

    /// <summary>Whether evaluation of this strategy consumed the recorded constant for this alias and field.</summary>
    public bool HasEvaluatedReferenceConstant(string alias, string field) =>
        _compiled.EvaluatedReferenceConstants.Contains($"{alias}.{field}");

    /// <summary>
    /// Each instrument's close on each journal day, in instrument order and aligned with
    /// <see cref="Journal"/>; null on a day the instrument printed no bar.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<decimal?>> DailyCloses => _dailyCloses;

    /// <summary>Instrument aliases, in the order <see cref="DailyCloses"/> lists them.</summary>
    public IReadOnlyList<string> InstrumentAliases => [.. _instruments.Select(instrument => instrument.Alias)];

    /// <summary>Symbols the definition declares, for <see cref="BacktestRequest.Symbols"/>.</summary>
    public IReadOnlyList<string> Symbols => [.. _instruments.Select(instrument => instrument.Symbol)];

    /// <summary>
    /// Every trade the rules opened, in entry order. A trade that had not finished closing when
    /// this is read is marked at the latest close.
    /// </summary>
    public IReadOnlyList<ComposedTrade> Trades => [.. _trades.Select(ToRecord)];

    /// <summary>Summary statistics over <see cref="Trades"/>.</summary>
    public ComposedTradeStatistics TradeStatistics => ComposedTradeStatistics.From(Trades);

    /// <summary>How complete each instrument's history was, and whether its prices look as traded.</summary>
    public ComposedDataQualityReport DataQuality => BuildDataQuality();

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
            leg.Commission += fill.Commission;
            if (leg.Leg.Side == TradeLegSide.Sell
                && order.Owner is TradeRuleState { Open: { BalanceLegs: true } open } state
                && open.Legs.Contains(leg))
            {
                PlaceBalancedBuys(state, open, ctx, quantity * fill.FillPrice);
            }
        }
        else if (order.ExitLeg is { } exitLeg)
        {
            exitLeg.ExitQuantity += quantity;
            exitLeg.ExitNotional += quantity * fill.FillPrice;
            exitLeg.Commission += fill.Commission;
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

        if (ctx.IsWarmingUp)
        {
            WarmUpDay(date);
            return;
        }

        BeginDay(date, ctx);
        CloseFinishedTrades(date);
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
        var closes = new decimal?[_instruments.Length];
        for (var i = 0; i < closes.Length; i++)
            closes[i] = _instruments[i].PrintedToday ? _instruments[i].LastBar?.Close : null;
        _dailyCloses.Add(closes);
        _context.PreviousPortfolioValue = _context.PortfolioValue;
    }

    // ------------------------------------------------------------------ //
    //  Daily state                                                         //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// A warm-up day before the backtest window (backtesting-010) only advances the rolling
    /// series. Nothing is decided, journaled or counted towards coverage, so the window's results
    /// and data-quality figures describe the window alone.
    /// </summary>
    private void WarmUpDay(DateOnly date)
    {
        _context.Date = date;
        foreach (var instrument in _instruments)
            instrument.CloseDay(instrument.PendingBarDate == date);
        EvaluateSeries();
    }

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

        var carried = false;
        for (var i = 0; i < _instruments.Length; i++)
        {
            var instrument = _instruments[i];
            var printed = instrument.PendingBarDate == date;
            instrument.CloseDay(printed);
            instrument.Position = 0;
            carried |= _coverage[i].Record(instrument, printed, date);
        }

        if (carried)
            _daysWithCarriedPrice++;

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
            var series = _compiled.Series[i];
            if (series.EconomicInput is { } binding)
            {
                _context.SeriesValues[i] = EvaluateEconomicInput(binding);
                continue;
            }
            foreach (var call in series.Stateful)
                call.Advance(_context);
            _context.SeriesValues[i] = series.Expression!.Evaluate(_context);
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

        for (var i = 0; i < _compiled.Halts.Length; i++)
        {
            var halt = _compiled.Halts[i];
            if (!GateFires(halt.When, ref _haltUnavailable[i], out var unavailable))
            {
                if (unavailable)
                    events.Add(new ComposedStrategyEvent(null, ComposedStrategyAction.Unavailable, $"halt:{halt.Reason}"));
                continue;
            }

            Array.Clear(_haltUnavailable);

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
                    Unwind(rule, ctx, $"halt:{halt.Reason}");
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
                string? reason = null;
                string? unavailable = null;
                for (var i = 0; i < rule.Exits.Length; i++)
                {
                    if (GateFires(rule.Exits[i].When, ref state.ExitUnavailable[i], out var newlyUnavailable))
                    {
                        reason = rule.Exits[i].Reason;
                        break;
                    }
                    if (newlyUnavailable)
                        unavailable ??= rule.Exits[i].Reason;
                }

                if (reason is null)
                {
                    return unavailable is null
                        ? null
                        : new ComposedStrategyEvent(rule.Name, ComposedStrategyAction.Unavailable, $"exit:{unavailable}");
                }

                Unwind(state, ctx, reason);
                return new ComposedStrategyEvent(rule.Name, ComposedStrategyAction.Exit, reason);
            }

            Array.Clear(state.ExitUnavailable);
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

    /// <summary>
    /// Reads a halt, exit or rebalance gate; only true acts. Under <c>builder-v1</c> this is
    /// exactly <see cref="StrategyExpression.IsTrue"/>. Under <c>aligned-v2</c> a gate with no
    /// value is a deferral, not a quiet false: <paramref name="newlyUnavailable"/> is set on the
    /// first day of each unavailable stretch so the caller journals it, as the Strategy Designer
    /// reports an unavailable gate.
    /// </summary>
    private bool GateFires(StrategyExpression when, ref bool wasUnavailable, out bool newlyUnavailable)
    {
        newlyUnavailable = false;
        if (_compiled.Semantics != StrategyExpressionSemantics.AlignedV2)
            return when.IsTrue(_context);

        if (when.EvaluateCondition(_context) is not { } value)
        {
            newlyUnavailable = !wasUnavailable;
            wasUnavailable = true;
            return false;
        }

        wasUnavailable = false;
        return value;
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

        var trade = new OpenTrade(rule.Name, _context.TradingDay, _context.Date)
        {
            BalanceLegs = rule.BalanceLegs && sells.Length > 0
        };
        state.Open = trade;
        _trades.Add(trade);
        foreach (var (leg, quantity) in planned)
        {
            var filled = new FilledLeg(leg);
            trade.Legs.Add(filled);
            if (trade.BalanceLegs && leg.Side == TradeLegSide.Buy)
                continue; // bought as the sells fill, with what they raise

            Place(
                ctx, leg.Instrument, leg.Side == TradeLegSide.Sell ? -quantity : quantity,
                rule.EntryOrder, state, filled, expires: rule.EntryOrderWorkingDays > 0);
        }

        return buyBudget;
    }

    /// <summary>
    /// Turns sale proceeds that have just arrived into buy orders. Each buy leg is credited its
    /// weight's share of the proceeds and buys what its own credit covers, so a leg whose share
    /// price exceeds one fill's share keeps accumulating instead of losing its money to a
    /// cheaper leg. Less than a share's worth stays credited until more arrives.
    /// </summary>
    private void PlaceBalancedBuys(TradeRuleState state, OpenTrade trade, IBacktestContext ctx, decimal proceeds)
    {
        var buys = trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Buy).ToArray();
        var weight = buys.Sum(leg => leg.Leg.Weight);
        if (weight <= 0m)
            return;

        foreach (var leg in buys)
        {
            leg.BuyCredit += proceeds * leg.Leg.Weight / weight;

            // Today's bar when it has already arrived, since the sale it follows happened today.
            var instrument = _instruments[leg.Leg.Instrument];
            var bar = instrument.PendingBar is not null && instrument.PendingBarDate == ctx.CurrentDate
                ? instrument.PendingBar
                : instrument.LastBar;
            if (bar is not { Close: > 0m })
                continue;

            var quantity = (long)Math.Floor(leg.BuyCredit / bar.Close);
            if (quantity < 1)
                continue;

            leg.BuyCredit -= quantity * bar.Close;
            Place(
                ctx, leg.Leg.Instrument, quantity, state.Rule.EntryOrder, state, leg,
                expires: state.Rule.EntryOrderWorkingDays > 0);
        }
    }

    /// <summary>
    /// Return of the trade against not having traded: the gain on what was bought, less the
    /// gain forgone on what was sold, over the money moved (the larger side when legs filled
    /// unevenly). Null until something has filled.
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

        var moved = Math.Max(sold, bought);
        return moved <= 0m ? null : (double)(pnl / moved);
    }

    /// <summary>
    /// Reverses whatever part of the trade filled. Long-only: sells what was bought and buys
    /// back what was sold with those proceeds less whatever the entry drew from cash, so an entry
    /// that cost more than its sale raised is repaid here. With short selling allowed, each leg is simply
    /// reversed share for share, which also covers any short the entry opened.
    /// </summary>
    private void Unwind(TradeRuleState state, IBacktestContext ctx, string reason)
    {
        var rule = state.Rule;
        var trade = state.Open!;
        state.Open = null;
        state.LastExitDay = _context.TradingDay;
        trade.ExitTradingDay = _context.TradingDay;
        trade.ExitDate = _context.Date;
        trade.ExitReason = reason;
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
            Place(ctx, leg.Leg.Instrument, -quantity, rule.ExitOrder, state, entryLeg: null, expires: false, exitLeg: leg);
            proceeds += quantity * bar.Close;
        }

        var sold = trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Sell).ToArray();
        var soldNotional = sold.Sum(leg => leg.FilledNotional);
        if (soldNotional <= 0m)
            return;

        var boughtNotional = trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Buy).Sum(leg => leg.FilledNotional);
        // Legs can fill unevenly (a thin sell leg beside a liquid buy leg). Whatever the entry
        // spent beyond what its sales raised came out of cash and goes back to cash, so only the
        // remainder buys back the sold legs; an entry that raised more than it spent redeploys that too.
        var redeploy = Math.Max(0m, Math.Min(
            proceeds + soldNotional - boughtNotional,
            proceeds + _context.Cash));
        foreach (var leg in sold)
        {
            if (_instruments[leg.Leg.Instrument].LastBar is not { } bar)
                continue;
            var quantity = _definition.AllowShort
                ? leg.FilledQuantity
                : (long)Math.Floor(redeploy * leg.FilledNotional / soldNotional / bar.Close);
            if (quantity > 0)
                Place(ctx, leg.Leg.Instrument, quantity, rule.ExitOrder, state, entryLeg: null, expires: false, exitLeg: leg);
        }
    }

    // ------------------------------------------------------------------ //
    //  Trade ledger and data quality                                       //
    // ------------------------------------------------------------------ //

    /// <summary>A trade is finished once an exit has fired and none of its closing orders is still working.</summary>
    private void CloseFinishedTrades(DateOnly date)
    {
        foreach (var trade in _trades)
        {
            if (trade.ExitDate is null || trade.ClosedDate is not null)
                continue;
            if (_orders.Values.Any(order => order.ExitLeg is { } leg && trade.Legs.Contains(leg)))
                continue;

            trade.ClosedDate = date;
            trade.FinalPnl = RelativePnl(trade);
        }
    }

    /// <summary>
    /// Gain or loss against not having traded, after commissions: net cash flow, plus the value
    /// at the latest close of shares the trade left the portfolio long or short of where it began.
    /// </summary>
    private decimal? RelativePnl(OpenTrade trade)
    {
        var pnl = 0m;
        foreach (var leg in trade.Legs)
        {
            if (_instruments[leg.Leg.Instrument].LastBar is not { } bar)
                return null;

            var residual = (leg.FilledQuantity - leg.ExitQuantity) * bar.Close;
            pnl += leg.Leg.Side == TradeLegSide.Buy
                ? leg.ExitNotional - leg.FilledNotional + residual
                : leg.FilledNotional - leg.ExitNotional - residual;
            pnl -= leg.Commission;
        }

        return pnl;
    }

    private ComposedTrade ToRecord(OpenTrade trade)
    {
        var sold = trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Sell).Sum(leg => leg.FilledNotional);
        var bought = trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Buy).Sum(leg => leg.FilledNotional);
        return new ComposedTrade(
            trade.Rule,
            trade.ClosedDate is not null ? ComposedTradeStatus.Closed
                : trade.ExitDate is not null ? ComposedTradeStatus.Exiting
                : ComposedTradeStatus.Open,
            trade.EntryDate,
            trade.ExitDate,
            trade.ExitReason,
            trade.ClosedDate,
            trade.ExitTradingDay is { } exitDay ? exitDay - trade.EntryTradingDay : null,
            Math.Max(sold, bought),
            trade.ClosedDate is not null ? trade.FinalPnl : RelativePnl(trade),
            trade.Legs.Sum(leg => leg.Commission),
            [
                .. trade.Legs.Select(leg => new ComposedTradeLeg(
                    _instruments[leg.Leg.Instrument].Alias,
                    _instruments[leg.Leg.Instrument].Symbol,
                    leg.Leg.Side,
                    leg.FilledQuantity,
                    leg.FilledNotional,
                    leg.ExitQuantity,
                    leg.ExitNotional,
                    leg.Commission))
            ]);
    }

    private ComposedDataQualityReport BuildDataQuality()
    {
        var days = _context.TradingDay;
        var warnings = new List<string>();
        var instruments = new List<ComposedInstrumentDataQuality>();
        for (var i = 0; i < _instruments.Length; i++)
        {
            var instrument = _instruments[i];
            var coverage = _coverage[i];
            var suspect = coverage.SuspectAdjustedYears();
            instruments.Add(new ComposedInstrumentDataQuality(
                instrument.Alias,
                instrument.Symbol,
                days,
                coverage.Printed,
                coverage.Carried,
                coverage.Stale,
                coverage.BeforeFirstBar,
                coverage.ZeroVolume,
                coverage.FirstBar,
                coverage.LastBar,
                coverage.Printed == 0 ? null : (double)coverage.WholeCentCloses / coverage.Printed,
                suspect));

            var missing = days - coverage.Printed;
            if (days > 0 && missing * 10 > days)
            {
                warnings.Add(
                    $"{instrument.Symbol} had no bar on {missing} of {days} trading days ({missing * 100.0 / days:0}%): {coverage.Carried} used a carried-forward price, {coverage.Stale} were too stale to use, {coverage.BeforeFirstBar} came before its first bar.");
            }

            if (suspect.Count > 0)
            {
                warnings.Add(
                    $"{instrument.Symbol} prices in {DescribeYears(suspect)} look back-adjusted rather than as traded (few closes fall on a whole cent). Yields and price levels computed from them are unreliable.");
            }
        }

        if (days > 0 && _daysWithCarriedPrice * 20 > days)
        {
            warnings.Add(
                $"On {_daysWithCarriedPrice} of {days} trading days ({_daysWithCarriedPrice * 100.0 / days:0}%) at least one instrument's price was carried forward, so series that combine instruments mixed a current price with an old one on those days.");
        }

        return new ComposedDataQualityReport(days, _daysWithCarriedPrice, instruments, warnings);
    }

    private static string DescribeYears(IReadOnlyList<int> years)
    {
        var ranges = new List<string>();
        for (var i = 0; i < years.Count; i++)
        {
            var start = years[i];
            while (i + 1 < years.Count && years[i + 1] == years[i] + 1)
                i++;
            ranges.Add(start == years[i] ? $"{start}" : $"{start}-{years[i]}");
        }

        return string.Join(", ", ranges);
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
        if (!GateFires(rebalance.When, ref state.WhenUnavailable, out var unavailable))
            return unavailable ? new ComposedStrategyEvent(rebalance.Name, ComposedStrategyAction.Unavailable, "when") : null;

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
        IBacktestContext ctx, int instrument, long signedQuantity, OrderStyle style, object? owner, FilledLeg? entryLeg, bool expires,
        FilledLeg? exitLeg = null)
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
            Remaining = Math.Abs(signedQuantity),
            ExitLeg = exitLeg
        };
    }

    private sealed class TradeRuleState(CompiledTradeRule rule)
    {
        public CompiledTradeRule Rule { get; } = rule;
        public OpenTrade? Open { get; set; }
        public int? LastExitDay { get; set; }

        /// <summary>Per exit, whether it was unavailable when last read during the open trade.</summary>
        public readonly bool[] ExitUnavailable = new bool[rule.Exits.Length];
    }

    private sealed class RebalanceState(CompiledRebalance rebalance)
    {
        public CompiledRebalance Rebalance { get; } = rebalance;
        public int? LastDay { get; set; }

        /// <summary>Whether the gate was unavailable when last read.</summary>
        public bool WhenUnavailable;
    }

    private sealed class OpenTrade(string rule, int entryTradingDay, DateOnly entryDate)
    {
        public string Rule { get; } = rule;
        public int EntryTradingDay { get; } = entryTradingDay;
        public DateOnly EntryDate { get; } = entryDate;
        public List<FilledLeg> Legs { get; } = [];
        public int? ExitTradingDay { get; set; }
        public DateOnly? ExitDate { get; set; }
        public string? ExitReason { get; set; }
        public DateOnly? ClosedDate { get; set; }
        public decimal? FinalPnl { get; set; }

        /// <summary>True when buys wait for the sells to fill and spend only what they raised.</summary>
        public bool BalanceLegs { get; set; }
    }

    private sealed class FilledLeg(CompiledLeg leg)
    {
        public CompiledLeg Leg { get; } = leg;
        public long FilledQuantity { get; set; }

        /// <summary>For a balanced buy leg: its share of sale proceeds not yet turned into an order.</summary>
        public decimal BuyCredit { get; set; }
        public decimal FilledNotional { get; set; }
        public long ExitQuantity { get; set; }
        public decimal ExitNotional { get; set; }
        public decimal Commission { get; set; }
    }

    /// <summary>Running tally of one instrument's bar coverage and price granularity.</summary>
    private sealed class InstrumentCoverage
    {
        /// <summary>Closes needed in a year before its whole-cent share says anything.</summary>
        private const int MinimumClosesPerYear = 40;

        /// <summary>As-traded US prices are quoted in cents; below this share something rescaled them.</summary>
        private const double SuspectWholeCentShare = 0.4;

        private readonly SortedDictionary<int, (int Closes, int WholeCent)> _byYear = [];

        public int Printed { get; private set; }
        public int Carried { get; private set; }
        public int Stale { get; private set; }
        public int BeforeFirstBar { get; private set; }
        public int ZeroVolume { get; private set; }
        public int WholeCentCloses { get; private set; }
        public DateOnly? FirstBar { get; private set; }
        public DateOnly? LastBar { get; private set; }

        /// <summary>Counts the day and returns true when the instrument's price was carried forward.</summary>
        public bool Record(StrategyInstrumentSnapshot instrument, bool printed, DateOnly date)
        {
            if (!printed)
            {
                if (instrument.LastBar is null)
                    BeforeFirstBar++;
                else if (instrument.IsStale)
                    Stale++;
                else
                    Carried++;
                return instrument.LastBar is not null && !instrument.IsStale;
            }

            var bar = instrument.LastBar!;
            Printed++;
            FirstBar ??= date;
            LastBar = date;
            if (bar.Volume == 0)
                ZeroVolume++;

            var wholeCent = bar.Close * 100m == decimal.Truncate(bar.Close * 100m);
            if (wholeCent)
                WholeCentCloses++;
            var year = _byYear.GetValueOrDefault(date.Year);
            _byYear[date.Year] = (year.Closes + 1, year.WholeCent + (wholeCent ? 1 : 0));
            return false;
        }

        public IReadOnlyList<int> SuspectAdjustedYears() =>
        [
            .. _byYear
                .Where(year => year.Value.Closes >= MinimumClosesPerYear
                    && (double)year.Value.WholeCent / year.Value.Closes < SuspectWholeCentShare)
                .Select(year => year.Key)
        ];
    }

    private sealed class WorkingOrder(int instrument, object? owner, FilledLeg? entryLeg, bool expires, int placedTradingDay)
    {
        public int Instrument { get; } = instrument;
        public object? Owner { get; } = owner;
        public FilledLeg? EntryLeg { get; } = entryLeg;
        public FilledLeg? ExitLeg { get; init; }
        public bool Expires { get; } = expires;
        public int PlacedTradingDay { get; } = placedTradingDay;
        public long Remaining { get; set; }
    }
}
