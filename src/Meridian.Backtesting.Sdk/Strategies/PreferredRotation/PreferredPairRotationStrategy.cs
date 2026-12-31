namespace Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

/// <summary>
/// Long-only yield-spread rotation between two preferred shares of the same issuer.
/// </summary>
/// <remarks>
/// <para>
/// The strategy holds both legs as a base position and, when the z-score of their current-yield
/// spread is extreme, moves a capacity-limited slice from the rich leg (abnormally low yield)
/// into the cheap leg (abnormally high yield). It unwinds when the spread reverts, on a
/// trading-day time stop, or on a pair-level stop loss. It never sells short.
/// </para>
/// <para>
/// All decisions are made at day end from daily bars, and orders are market orders that the
/// engine fills from the next bar onward. Both legs of a rotation are ordered together and sized
/// at the signal close, so the price move between signal and fill is absorbed by the cash left
/// outside <see cref="PreferredPairRotationParameters.BaseInvestedFraction"/>; a larger gap
/// borrows briefly if the account permits margin and is repaid at the unwind. Run it with
/// <see cref="BacktestRequest.MaxParticipationRate"/> set (for example 0.10) so thin days
/// produce partial fills, with raw prices, and with a delisting grace period long enough to
/// cover no-trade days. Cash coupons are not generated here; supply them as
/// <see cref="BacktestRequest.AssetEvents"/> (see <see cref="PreferredDividendSchedule"/>).
/// </para>
/// <para>
/// Rolling windows count trading days on which at least one leg printed a bar, so weekends and
/// holidays never advance a window or the holding clock. Every trading day appends one row to
/// <see cref="Journal"/>.
/// </para>
/// </remarks>
public sealed class PreferredPairRotationStrategy : BacktestStrategyBase, IBacktestOrderTerminationObserver
{
    /// <summary>Rule-set version recorded with runs.</summary>
    public const string Version = "preferred-pair-rotation-v1";

    private readonly PreferredPairRotationParameters _p;
    private readonly Leg _a;
    private readonly Leg _b;
    private readonly RollingWindowStatistics _spread;
    private readonly Dictionary<Guid, WorkingOrder> _orders = [];
    private readonly List<PairRotationObservation> _journal = [];
    private int _tradingDay;
    private bool _baseOrdered;
    private Rotation? _rotation;

    /// <summary>Creates the strategy with the default PCG-PA / PCG-PB parameters.</summary>
    public PreferredPairRotationStrategy()
        : this(new PreferredPairRotationParameters())
    {
    }

    /// <summary>Creates the strategy with explicit parameters.</summary>
    public PreferredPairRotationStrategy(PreferredPairRotationParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.Validate();
        _p = parameters;
        _a = new Leg(parameters.SymbolA.Trim().ToUpperInvariant(), parameters.AnnualCouponA);
        _b = new Leg(parameters.SymbolB.Trim().ToUpperInvariant(), parameters.AnnualCouponB);
        _spread = new RollingWindowStatistics(parameters.WindowDays, parameters.MinimumObservations);
    }

    /// <inheritdoc/>
    public override string Name => $"Preferred Pair Rotation {_a.Symbol}/{_b.Symbol}";

    /// <summary>Parameters the strategy was built with.</summary>
    public PreferredPairRotationParameters Parameters => _p;

    /// <summary>One row per trading day: inputs, decision, and reason.</summary>
    public IReadOnlyList<PairRotationObservation> Journal => _journal;

    /// <summary>Direction of the open rotation, or <c>null</c> when only the base position is held.</summary>
    public PairRotationDirection? OpenRotation => _rotation?.Direction;

    /// <inheritdoc/>
    public override void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        var leg = LegFor(bar.Symbol);
        if (leg is null)
            return;

        leg.PendingBar = bar;
        leg.PendingBarDate = ctx.CurrentDate;
    }

    /// <inheritdoc/>
    public override void OnOrderFill(FillEvent fill, IBacktestContext ctx)
    {
        if (!_orders.TryGetValue(fill.OrderId, out var order))
            return;

        var quantity = Math.Abs(fill.FilledQuantity);
        var notional = quantity * fill.FillPrice;
        if (order.Kind == OrderKind.EntrySell && _rotation is not null)
        {
            _rotation.SoldQuantity += quantity;
            _rotation.SoldProceeds += notional;
        }
        else if (order.Kind == OrderKind.EntryBuy && _rotation is not null)
        {
            _rotation.BoughtQuantity += quantity;
            _rotation.BoughtCost += notional;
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
        var printedA = _a.PendingBarDate == date;
        var printedB = _b.PendingBarDate == date;
        if (!printedA && !printedB)
            return; // weekend, holiday, or a day outside both legs' data

        _tradingDay++;
        _a.CloseDay(printedA, _p.LiquidityLookbackDays);
        _b.CloseDay(printedB, _p.LiquidityLookbackDays);
        CancelExpiredEntryOrders(ctx);

        if (_a.LastClose is null || _b.LastClose is null)
        {
            Record(date, null, null, PairRotationAction.None, reason: "awaiting_first_price");
            return;
        }

        double? spreadBp = null;
        double? z = null;
        var stale = _a.StaleDays > _p.MaxStalePriceDays || _b.StaleDays > _p.MaxStalePriceDays;
        if (stale)
        {
            // A data gap invalidates the window: the next entry needs a full window of fresh data.
            _spread.Clear();
        }
        else
        {
            var yieldA = (double)(_a.AnnualCoupon / _a.LastClose.Value);
            var yieldB = (double)(_b.AnnualCoupon / _b.LastClose.Value);
            spreadBp = (yieldA - yieldB) * 10_000d;
            _spread.Add(spreadBp.Value);
            z = _spread.ZScore(spreadBp.Value);
        }

        if (!_baseOrdered)
        {
            PlaceBaseOrders(ctx);
            Record(date, spreadBp, z, PairRotationAction.EstablishBase);
            return;
        }

        if (_rotation is not null)
        {
            var exitReason = ExitReason(z);
            if (exitReason is null)
            {
                Record(date, spreadBp, z, PairRotationAction.None, _rotation.Direction);
                return;
            }

            var direction = _rotation.Direction;
            Unwind(ctx);
            Record(date, spreadBp, z, PairRotationAction.Exit, direction, exitReason);
            return;
        }

        if (stale)
        {
            Record(date, spreadBp, z, PairRotationAction.None, reason: "stale_price");
            return;
        }

        if (z is null || Math.Abs(z.Value) <= _p.EntryZ)
        {
            Record(date, spreadBp, z, PairRotationAction.None);
            return;
        }

        var entryDirection = z.Value > 0 ? PairRotationDirection.IntoA : PairRotationDirection.IntoB;
        var blocked = EntryFilter(printedA, printedB);
        if (blocked is not null)
        {
            Record(date, spreadBp, z, PairRotationAction.None, entryDirection, blocked);
            return;
        }

        var notional = Enter(entryDirection, ctx);
        if (notional is null)
            Record(date, spreadBp, z, PairRotationAction.None, entryDirection, "size_too_small");
        else
            Record(date, spreadBp, z, PairRotationAction.Enter, entryDirection, rotationNotional: notional);
    }

    private Leg? LegFor(string symbol) =>
        symbol.Equals(_a.Symbol, StringComparison.OrdinalIgnoreCase) ? _a
        : symbol.Equals(_b.Symbol, StringComparison.OrdinalIgnoreCase) ? _b
        : null;

    private void PlaceBaseOrders(IBacktestContext ctx)
    {
        var budget = ctx.PortfolioValue * _p.BaseInvestedFraction;
        var quantityA = (long)Math.Floor(budget * _p.BaseWeightA / _a.LastClose!.Value);
        var quantityB = (long)Math.Floor(budget * (1m - _p.BaseWeightA) / _b.LastClose!.Value);
        if (quantityA > 0)
            Place(ctx, _a.Symbol, quantityA, OrderKind.Base);
        if (quantityB > 0)
            Place(ctx, _b.Symbol, quantityB, OrderKind.Base);
        _baseOrdered = true;
    }

    /// <summary>Returns the filter that blocks an entry today, or <c>null</c> when it may proceed.</summary>
    private string? EntryFilter(bool printedA, bool printedB)
    {
        if (!_spread.IsFull)
            return "window_warming_up";

        var deviation = _spread.SampleStandardDeviation!.Value;
        if (deviation < _p.MinSpreadDeviationBp)
            return "deviation_too_low";
        if (deviation > _p.MaxSpreadDeviationBp)
            return "deviation_too_high";

        // A day without a print, or with a zero-volume print, is a "do not trade" signal in itself.
        if (!printedA || !printedB || _a.LastVolume == 0 || _b.LastVolume == 0)
            return "no_volume";
        if (_a.DollarVolumes.Contains(null) || _b.DollarVolumes.Contains(null))
            return "volume_unavailable";
        if (_a.DollarVolumes.Count < _p.LiquidityLookbackDays || _b.DollarVolumes.Count < _p.LiquidityLookbackDays)
            return "liquidity_warming_up";
        if (_orders.Count > 0)
            return "orders_working";
        return null;
    }

    /// <summary>Opens a rotation and returns its dollar size, or <c>null</c> when it rounds to nothing.</summary>
    private decimal? Enter(PairRotationDirection direction, IBacktestContext ctx)
    {
        var (source, destination) = direction == PairRotationDirection.IntoA ? (_b, _a) : (_a, _b);
        var sourcePrice = source.LastClose!.Value;
        var destinationPrice = destination.LastClose!.Value;

        // Size to the thinner leg: both legs must be executable inside the fill window.
        var capacity = _p.ParticipationRate
            * Math.Min(_a.MedianDollarVolume(), _b.MedianDollarVolume())
            * _p.TargetFillDays;
        var held = HeldQuantity(ctx, source.Symbol);
        var sellQuantity = Math.Min(held, (long)Math.Floor(capacity / sourcePrice));
        var buyQuantity = (long)Math.Floor(sellQuantity * sourcePrice / destinationPrice);
        if (sellQuantity < 1 || buyQuantity < 1)
            return null;

        _rotation = new Rotation(direction, _tradingDay);
        Place(ctx, source.Symbol, -sellQuantity, OrderKind.EntrySell);
        Place(ctx, destination.Symbol, buyQuantity, OrderKind.EntryBuy);
        return sellQuantity * sourcePrice;
    }

    private string? ExitReason(double? z)
    {
        var rotation = _rotation!;
        if (z is not null && Math.Abs(z.Value) < _p.ExitZ)
            return "z_reverted";
        if (_tradingDay - rotation.EntryTradingDay >= _p.MaxHoldTradingDays)
            return "max_hold";

        var (source, destination) = rotation.Direction == PairRotationDirection.IntoA ? (_b, _a) : (_a, _b);
        var notional = Math.Max(rotation.SoldProceeds, rotation.BoughtCost);
        if (notional <= 0m)
            return null;

        // P&L of having rotated versus having stayed put: gain on what was bought, less the
        // gain forgone on what was sold.
        var relativePnl =
            rotation.BoughtQuantity * destination.LastClose!.Value - rotation.BoughtCost
            + rotation.SoldProceeds - rotation.SoldQuantity * source.LastClose!.Value;
        return relativePnl / notional <= -_p.StopLossFraction ? "stop_loss" : null;
    }

    /// <summary>
    /// Reverses whatever part of the rotation actually filled. A leg that never filled is not
    /// forced: the unwind only sells what was bought and buys back what those proceeds cover.
    /// </summary>
    private void Unwind(IBacktestContext ctx)
    {
        var rotation = _rotation!;
        _rotation = null;

        foreach (var (orderId, order) in _orders.ToArray())
        {
            if (order.Kind is OrderKind.EntryBuy or OrderKind.EntrySell)
            {
                ctx.CancelOrder(orderId);
                _orders.Remove(orderId);
            }
        }

        var (source, destination) = rotation.Direction == PairRotationDirection.IntoA ? (_b, _a) : (_a, _b);
        var sellQuantity = Math.Min(rotation.BoughtQuantity, HeldQuantity(ctx, destination.Symbol));
        if (sellQuantity > 0)
            Place(ctx, destination.Symbol, -sellQuantity, OrderKind.Exit);

        // Buy back the source leg with the unwind proceeds, adjusted for how unevenly the entry
        // filled: proceeds the entry never redeployed are added, and whatever the entry spent
        // beyond what its sale raised (legs fill on later bars, and a thin leg fills short) goes
        // back to cash. The buy-back is also capped at the cash actually on hand.
        var unwindProceeds = sellQuantity * destination.LastClose!.Value;
        var cashToRedeploy = Math.Min(
            unwindProceeds + rotation.SoldProceeds - rotation.BoughtCost,
            unwindProceeds + ctx.Cash);
        var buyQuantity = (long)Math.Floor(Math.Max(0m, cashToRedeploy) / source.LastClose!.Value);
        if (buyQuantity > 0)
            Place(ctx, source.Symbol, buyQuantity, OrderKind.Exit);
    }

    private void CancelExpiredEntryOrders(IBacktestContext ctx)
    {
        foreach (var (orderId, order) in _orders.ToArray())
        {
            if (order.Kind is not (OrderKind.EntryBuy or OrderKind.EntrySell))
                continue;
            if (_tradingDay - order.PlacedTradingDay < _p.EntryOrderWorkingDays)
                continue;

            ctx.CancelOrder(orderId);
            _orders.Remove(orderId);
        }
    }

    private void Place(IBacktestContext ctx, string symbol, long signedQuantity, OrderKind kind)
    {
        // Good-til-cancelled so a participation-capped remainder keeps working on later bars;
        // a Day order would expire after the first bar it could fill against.
        var orderId = ctx.PlaceOrder(new OrderRequest(
            symbol,
            signedQuantity,
            OrderType.Market,
            TimeInForce: TimeInForce.GoodTilCancelled));
        _orders[orderId] = new WorkingOrder(kind, _tradingDay) { Remaining = Math.Abs(signedQuantity) };
    }

    private static long HeldQuantity(IBacktestContext ctx, string symbol)
    {
        foreach (var (key, position) in ctx.Positions)
        {
            if (key.Equals(symbol, StringComparison.OrdinalIgnoreCase))
                return Math.Max(0L, position.Quantity);
        }

        return 0L;
    }

    private void Record(
        DateOnly date,
        double? spreadBp,
        double? z,
        PairRotationAction action,
        PairRotationDirection? direction = null,
        string? reason = null,
        decimal? rotationNotional = null)
        => _journal.Add(new PairRotationObservation(
            date,
            _a.LastClose,
            _b.LastClose,
            spreadBp,
            spreadBp is null ? null : _spread.Mean,
            spreadBp is null ? null : _spread.SampleStandardDeviation,
            z,
            action,
            direction,
            reason,
            rotationNotional));

    private enum OrderKind
    {
        Base,
        EntrySell,
        EntryBuy,
        Exit
    }

    private sealed class WorkingOrder(OrderKind kind, int placedTradingDay)
    {
        public OrderKind Kind { get; } = kind;
        public int PlacedTradingDay { get; } = placedTradingDay;
        public long Remaining { get; set; }
    }

    private sealed class Rotation(PairRotationDirection direction, int entryTradingDay)
    {
        public PairRotationDirection Direction { get; } = direction;
        public int EntryTradingDay { get; } = entryTradingDay;
        public long SoldQuantity { get; set; }
        public decimal SoldProceeds { get; set; }
        public long BoughtQuantity { get; set; }
        public decimal BoughtCost { get; set; }
    }

    private sealed class Leg(string symbol, decimal annualCoupon)
    {
        public string Symbol { get; } = symbol;
        public decimal AnnualCoupon { get; } = annualCoupon;
        public HistoricalBar? PendingBar { get; set; }
        public DateOnly PendingBarDate { get; set; }
        public decimal? LastClose { get; private set; }
        public decimal? LastVolume { get; private set; }
        public int StaleDays { get; private set; }
        public Queue<decimal?> DollarVolumes { get; } = new();

        /// <summary>Rolls the leg forward one trading day.</summary>
        public void CloseDay(bool printed, int liquidityLookback)
        {
            if (printed)
            {
                LastClose = PendingBar!.Close;
                LastVolume = PendingBar.TradedQuantity;
                StaleDays = 0;
            }
            else
            {
                // Price carries forward; volume never does. A missing print is a zero-volume day.
                LastVolume = 0;
                if (LastClose is null)
                    return;
                StaleDays++;
            }

            DollarVolumes.Enqueue(printed ? PendingBar!.Notional : 0m);
            while (DollarVolumes.Count > liquidityLookback)
                DollarVolumes.Dequeue();
        }

        public decimal MedianDollarVolume()
        {
            if (DollarVolumes.Count == 0)
                return 0m;

            var sorted = DollarVolumes.Select(value => value!.Value).Order().ToArray();
            var middle = sorted.Length / 2;
            return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2m;
        }
    }
}
