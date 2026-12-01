namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>What a rule did on one trading day.</summary>
public enum ComposedStrategyAction
{
    /// <summary>The base positions were ordered.</summary>
    EstablishBase,

    /// <summary>The rule's entry condition held but the entry was blocked.</summary>
    Blocked,

    /// <summary>The rule opened a trade.</summary>
    Enter,

    /// <summary>The rule closed its trade.</summary>
    Exit
}

/// <summary>One decision recorded in the journal.</summary>
/// <param name="Rule">Rule that decided, or <c>null</c> for the base allocation.</param>
/// <param name="Action">What happened.</param>
/// <param name="Reason">The filter that blocked an entry, or the exit condition that fired.</param>
/// <param name="Notional">Dollar size ordered on entry.</param>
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
/// <param name="Events">Decisions taken that day, in rule order; empty on a quiet day.</param>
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
/// series in order, buys the base allocation once every base instrument has a price, and then
/// lets each rule act: a rule with an open trade checks its exit conditions, and a rule without
/// one checks its entry condition, filters, and size.
/// </para>
/// <para>
/// Orders are good-til-cancelled market orders, filled by the engine from the next bar. Legs
/// are sized at the signal close, so the move between signal and fill is absorbed by cash left
/// outside the base allocation; closing a trade buys back only what cash allows. Run with
/// <see cref="BacktestRequest.MaxParticipationRate"/> set so thin days fill partially.
/// </para>
/// <para>
/// A definition is compiled in the constructor; anything it cannot run is reported there as a
/// <see cref="StrategyDefinitionException"/> naming the element at fault.
/// </para>
/// </remarks>
public sealed class ComposedStrategy : BacktestStrategyBase, IBacktestOrderTerminationObserver
{
    private readonly StrategyDefinition _definition;
    private readonly InstrumentState[] _instruments;
    private readonly Dictionary<string, int> _instrumentIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _symbolIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly CompiledSeries[] _series;
    private readonly CompiledRule[] _rules;
    private readonly (int Instrument, decimal Weight)[] _base;
    private readonly EvaluationState _state;
    private readonly Dictionary<Guid, WorkingOrder> _orders = [];
    private readonly List<ComposedStrategyObservation> _journal = [];
    private int _tradingDay;
    private bool _baseOrdered;

    /// <summary>Compiles <paramref name="definition"/> into a runnable strategy.</summary>
    /// <exception cref="StrategyDefinitionException">The definition is invalid.</exception>
    public ComposedStrategy(StrategyDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        _definition = definition;

        Require(!string.IsNullOrWhiteSpace(definition.Name), "The strategy needs a name.");
        Require(definition.Instruments.Count > 0, "The strategy needs at least one instrument.");
        Require(definition.MaxOpenTrades >= 1, "MaxOpenTrades must be at least 1.");
        Require(definition.Data.MaxStaleDays >= 0, "Data.MaxStaleDays cannot be negative.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "portfolio_value", "cash", "holding_days", "trade_return", "true", "false"
        };
        _instruments = new InstrumentState[definition.Instruments.Count];
        for (var i = 0; i < definition.Instruments.Count; i++)
        {
            var instrument = definition.Instruments[i];
            Require(IsName(instrument.Alias), $"Instrument alias '{instrument.Alias}' must be letters, digits, or underscores, starting with a letter.");
            Require(!string.IsNullOrWhiteSpace(instrument.Symbol), $"Instrument '{instrument.Alias}' needs a symbol.");
            Require(names.Add(instrument.Alias), $"The name '{instrument.Alias}' is used more than once.");
            var symbol = instrument.Symbol.Trim().ToUpperInvariant();
            Require(_symbolIndex.TryAdd(symbol, i), $"Symbol '{symbol}' is declared more than once.");
            foreach (var (constant, value) in instrument.Constants)
            {
                Require(IsName(constant) && InstrumentState.Reader(constant) is null,
                    $"Constant '{instrument.Alias}.{constant}' has an invalid name or hides a built-in field.");
                Require(double.IsFinite(value), $"Constant '{instrument.Alias}.{constant}' must be a finite number.");
            }

            _instrumentIndex[instrument.Alias] = i;
            _instruments[i] = new InstrumentState(symbol, definition.Data.MaxStaleDays);
        }

        foreach (var (parameter, value) in definition.Parameters)
        {
            Require(IsName(parameter), $"Parameter name '{parameter}' must be letters, digits, or underscores, starting with a letter.");
            Require(names.Add(parameter), $"The name '{parameter}' is used more than once.");
            Require(double.IsFinite(value), $"Parameter '{parameter}' must be a finite number.");
        }

        var parameters = new Dictionary<string, double>(definition.Parameters, StringComparer.OrdinalIgnoreCase);
        var constants = definition.Instruments
            .Select(IReadOnlyDictionary<string, double> (instrument) =>
                new Dictionary<string, double>(instrument.Constants, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        var seriesIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var undeclared = new HashSet<string>(definition.Series.Select(series => series.Name), StringComparer.OrdinalIgnoreCase);

        ExpressionScope Scope(bool rolling, bool tradeVariables) => new()
        {
            Parameters = parameters,
            Instruments = _instrumentIndex,
            InstrumentConstants = constants,
            Series = seriesIndex,
            DeclaredLater = undeclared,
            AllowRolling = rolling,
            AllowTradeVariables = tradeVariables
        };

        _series = new CompiledSeries[definition.Series.Count];
        for (var i = 0; i < definition.Series.Count; i++)
        {
            var series = definition.Series[i];
            Require(IsName(series.Name), $"Series name '{series.Name}' must be letters, digits, or underscores, starting with a letter.");
            Require(names.Add(series.Name), $"The name '{series.Name}' is used more than once.");
            var scope = Scope(rolling: true, tradeVariables: false);
            var expression = StrategyExpression.Compile(series.Expression, scope, $"Series '{series.Name}'");
            _series[i] = new CompiledSeries(series.Name, expression, [.. scope.RollingNodes]);
            undeclared.Remove(series.Name);
            seriesIndex[series.Name] = i;
        }

        _base = definition.BaseAllocations
            .Select(allocation =>
            {
                Require(allocation.Weight is > 0m and <= 1m, $"Base allocation weight for '{allocation.Instrument}' must be between 0 and 1.");
                return (InstrumentOf(allocation.Instrument, "Base allocation"), allocation.Weight);
            })
            .ToArray();
        Require(_base.Sum(allocation => allocation.Weight) <= 1m, "Base allocation weights cannot sum to more than 1.");
        Require(_base.Select(allocation => allocation.Instrument).Distinct().Count() == _base.Length,
            "An instrument appears in the base allocation more than once.");

        var ruleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _rules = definition.Rules.Select(rule =>
        {
            var owner = $"Rule '{rule.Name}'";
            Require(!string.IsNullOrWhiteSpace(rule.Name) && ruleNames.Add(rule.Name), "Every rule needs a unique name.");
            Require(rule.Legs.Count > 0, $"{owner} needs at least one leg.");
            Require(rule.Exits.Count > 0, $"{owner} needs at least one exit condition.");
            Require(rule.EntryOrderWorkingDays >= 0, $"{owner}: EntryOrderWorkingDays cannot be negative.");

            var legs = rule.Legs.Select(leg =>
            {
                Require(leg.Weight > 0m, $"{owner}: leg weights must be positive.");
                Require(Enum.IsDefined(leg.Side), $"{owner}: unknown leg side.");
                return new CompiledLeg(InstrumentOf(leg.Instrument, owner), leg.Side, leg.Weight);
            }).ToArray();
            Require(legs.Select(leg => leg.Instrument).Distinct().Count() == legs.Length,
                $"{owner} uses an instrument in more than one leg.");

            return new CompiledRule(
                rule.Name,
                StrategyExpression.Compile(rule.Entry, Scope(false, false), $"{owner} entry"),
                [.. rule.Filters.Select(filter =>
                {
                    Require(!string.IsNullOrWhiteSpace(filter.Reason), $"{owner}: every filter needs a reason.");
                    return (filter.Reason, StrategyExpression.Compile(filter.Require, Scope(false, false), $"{owner} filter '{filter.Reason}'"));
                })],
                StrategyExpression.Compile(rule.Notional, Scope(false, false), $"{owner} notional"),
                legs,
                [.. rule.Exits.Select(exit =>
                {
                    Require(!string.IsNullOrWhiteSpace(exit.Reason), $"{owner}: every exit needs a reason.");
                    return (exit.Reason, StrategyExpression.Compile(exit.When, Scope(false, true), $"{owner} exit '{exit.Reason}'"));
                })],
                rule.EntryOrderWorkingDays);
        }).ToArray();

        _state = new EvaluationState { Instruments = _instruments, Series = new double?[_series.Length] };
    }

    /// <inheritdoc/>
    public override string Name => _definition.Name;

    /// <summary>The definition this strategy runs.</summary>
    public StrategyDefinition Definition => _definition;

    /// <summary>One row per trading day: series values and decisions.</summary>
    public IReadOnlyList<ComposedStrategyObservation> Journal => _journal;

    /// <summary>Symbols the definition declares, for <see cref="BacktestRequest.Symbols"/>.</summary>
    public IReadOnlyList<string> Symbols => [.. _instruments.Select(instrument => instrument.Symbol)];

    /// <summary>Names of the rules that currently have an open trade.</summary>
    public IReadOnlyList<string> OpenTrades => [.. _rules.Where(rule => rule.Open is not null).Select(rule => rule.Name)];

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

        _tradingDay++;
        foreach (var instrument in _instruments)
            instrument.CloseDay(instrument.PendingBarDate == date);
        CancelExpiredEntryOrders(ctx);

        _state.Context = ctx;
        _state.HoldingDays = null;
        _state.TradeReturn = null;

        if (_definition.Data.ResetWindowsOnGap && _instruments.Any(instrument => instrument.IsStale))
        {
            foreach (var series in _series)
            {
                foreach (var rolling in series.Rolling)
                    rolling.Reset();
            }
        }

        Array.Clear(_state.Series);
        for (var i = 0; i < _series.Length; i++)
        {
            foreach (var rolling in _series[i].Rolling)
                rolling.Advance(_state);
            _state.Series[i] = _series[i].Expression.Evaluate(_state);
        }

        var events = new List<ComposedStrategyEvent>();
        if (!_baseOrdered && _base.Length > 0)
        {
            // Rules wait for the base: they are sized against positions it creates.
            if (_base.All(allocation => _instruments[allocation.Instrument].Close is not null))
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
        }

        var values = new Dictionary<string, double?>(_series.Length, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _series.Length; i++)
            values[_series[i].Name] = _state.Series[i];
        _journal.Add(new ComposedStrategyObservation(date, values, events));
    }

    private ComposedStrategyEvent? Decide(CompiledRule rule, IBacktestContext ctx)
    {
        if (rule.Open is { } trade)
        {
            _state.HoldingDays = _tradingDay - trade.EntryTradingDay;
            _state.TradeReturn = TradeReturn(trade);
            string? reason = null;
            foreach (var (exitReason, condition) in rule.Exits)
            {
                if (condition.IsTrue(_state))
                {
                    reason = exitReason;
                    break;
                }
            }

            _state.HoldingDays = null;
            _state.TradeReturn = null;
            if (reason is null)
                return null;

            Unwind(rule, trade, ctx);
            return new ComposedStrategyEvent(rule.Name, ComposedStrategyAction.Exit, reason);
        }

        if (!rule.Entry.IsTrue(_state))
            return null;

        foreach (var (reason, requirement) in rule.Filters)
        {
            if (!requirement.IsTrue(_state))
                return new ComposedStrategyEvent(rule.Name, ComposedStrategyAction.Blocked, reason);
        }

        if (_orders.Count > 0)
            return new ComposedStrategyEvent(rule.Name, ComposedStrategyAction.Blocked, "orders_working");
        if (_rules.Count(candidate => candidate.Open is not null) >= _definition.MaxOpenTrades)
            return new ComposedStrategyEvent(rule.Name, ComposedStrategyAction.Blocked, "max_open_trades");

        var notional = Enter(rule, ctx);
        return notional is null
            ? new ComposedStrategyEvent(rule.Name, ComposedStrategyAction.Blocked, "size_too_small")
            : new ComposedStrategyEvent(rule.Name, ComposedStrategyAction.Enter, Notional: notional);
    }

    private void PlaceBaseOrders(IBacktestContext ctx)
    {
        var portfolioValue = ctx.PortfolioValue;
        foreach (var (index, weight) in _base)
        {
            var quantity = (long)Math.Floor(portfolioValue * weight / _instruments[index].Close!.Value);
            if (quantity > 0)
                Place(ctx, index, quantity, entryLeg: null, expires: false);
        }

        _baseOrdered = true;
    }

    /// <summary>Opens a trade and returns its dollar size, or <c>null</c> when a leg rounds to nothing.</summary>
    private decimal? Enter(CompiledRule rule, IBacktestContext ctx)
    {
        if (rule.Notional.Evaluate(_state) is not { } requested || requested <= 0d || requested > (double)decimal.MaxValue / 2)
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
            var quantity = Math.Min(
                instrument.HeldQuantity(ctx),
                (long)Math.Floor(notional * leg.Weight / sellWeight / price));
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

        var trade = new OpenTrade(_tradingDay);
        rule.Open = trade;
        foreach (var (leg, quantity) in planned)
        {
            var filled = new FilledLeg(leg);
            trade.Legs.Add(filled);
            Place(ctx, leg.Instrument, leg.Side == TradeLegSide.Sell ? -quantity : quantity, filled, rule.EntryOrderWorkingDays > 0, rule);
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
    /// Reverses whatever part of the trade filled: sells what was bought, and buys back what was
    /// sold with those proceeds, capped at the cash on hand so an entry that cost more than its
    /// sale raised is repaid here.
    /// </summary>
    private void Unwind(CompiledRule rule, OpenTrade trade, IBacktestContext ctx)
    {
        rule.Open = null;
        foreach (var (orderId, order) in _orders.ToArray())
        {
            if (order.EntryLeg is not null && order.Rule == rule)
            {
                ctx.CancelOrder(orderId);
                _orders.Remove(orderId);
            }
        }

        var proceeds = 0m;
        foreach (var leg in trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Buy))
        {
            var instrument = _instruments[leg.Leg.Instrument];
            var quantity = Math.Min(leg.FilledQuantity, instrument.HeldQuantity(ctx));
            if (quantity <= 0 || instrument.LastBar is not { } bar)
                continue;
            Place(ctx, leg.Leg.Instrument, -quantity, entryLeg: null, expires: false);
            proceeds += quantity * bar.Close;
        }

        var sold = trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Sell).ToArray();
        var soldNotional = sold.Sum(leg => leg.FilledNotional);
        if (soldNotional <= 0m)
            return;

        var boughtNotional = trade.Legs.Where(leg => leg.Leg.Side == TradeLegSide.Buy).Sum(leg => leg.FilledNotional);
        var redeploy = Math.Max(0m, Math.Min(
            proceeds + Math.Max(0m, soldNotional - boughtNotional),
            proceeds + ctx.Cash));
        foreach (var leg in sold)
        {
            if (_instruments[leg.Leg.Instrument].LastBar is not { } bar)
                continue;
            var quantity = (long)Math.Floor(redeploy * leg.FilledNotional / soldNotional / bar.Close);
            if (quantity > 0)
                Place(ctx, leg.Leg.Instrument, quantity, entryLeg: null, expires: false);
        }
    }

    private void CancelExpiredEntryOrders(IBacktestContext ctx)
    {
        foreach (var (orderId, order) in _orders.ToArray())
        {
            if (!order.Expires || order.Rule is null)
                continue;
            if (_tradingDay - order.PlacedTradingDay < order.Rule.EntryOrderWorkingDays)
                continue;

            ctx.CancelOrder(orderId);
            _orders.Remove(orderId);
        }
    }

    private void Place(IBacktestContext ctx, int instrument, long signedQuantity, FilledLeg? entryLeg, bool expires, CompiledRule? rule = null)
    {
        // Good-til-cancelled so a participation-capped remainder keeps working on later bars;
        // a Day order would expire after the first bar it could fill against.
        var orderId = ctx.PlaceOrder(new OrderRequest(
            _instruments[instrument].Symbol,
            signedQuantity,
            OrderType.Market,
            TimeInForce: TimeInForce.GoodTilCancelled));
        _orders[orderId] = new WorkingOrder(entryLeg, rule, expires, _tradingDay) { Remaining = Math.Abs(signedQuantity) };
    }

    private int InstrumentOf(string alias, string owner)
    {
        if (!_instrumentIndex.TryGetValue(alias ?? "", out var index))
            throw new StrategyDefinitionException($"{owner}: unknown instrument '{alias}'.");
        return index;
    }

    private static bool IsName(string? name) =>
        !string.IsNullOrEmpty(name)
        && (char.IsAsciiLetter(name[0]) || name[0] == '_')
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new StrategyDefinitionException(message);
    }

    private sealed record CompiledSeries(string Name, StrategyExpression Expression, StrategyExpression.Rolling[] Rolling);

    private sealed record CompiledLeg(int Instrument, TradeLegSide Side, decimal Weight);

    private sealed class CompiledRule(
        string name,
        StrategyExpression entry,
        (string Reason, StrategyExpression Require)[] filters,
        StrategyExpression notional,
        CompiledLeg[] legs,
        (string Reason, StrategyExpression When)[] exits,
        int entryOrderWorkingDays)
    {
        public string Name { get; } = name;
        public StrategyExpression Entry { get; } = entry;
        public (string Reason, StrategyExpression Require)[] Filters { get; } = filters;
        public StrategyExpression Notional { get; } = notional;
        public CompiledLeg[] Legs { get; } = legs;
        public (string Reason, StrategyExpression When)[] Exits { get; } = exits;
        public int EntryOrderWorkingDays { get; } = entryOrderWorkingDays;
        public OpenTrade? Open { get; set; }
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

    private sealed class WorkingOrder(FilledLeg? entryLeg, CompiledRule? rule, bool expires, int placedTradingDay)
    {
        public FilledLeg? EntryLeg { get; } = entryLeg;
        public CompiledRule? Rule { get; } = rule;
        public bool Expires { get; } = expires;
        public int PlacedTradingDay { get; } = placedTradingDay;
        public long Remaining { get; set; }
    }
}
