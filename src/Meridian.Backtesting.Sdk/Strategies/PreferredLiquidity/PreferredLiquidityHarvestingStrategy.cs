using Meridian.Backtesting.Sdk.Strategies.PreferredRotation;
using Meridian.Contracts.FundStructure;

namespace Meridian.Backtesting.Sdk.Strategies.PreferredLiquidity;

/// <summary>
/// Cash-funded liquidity ladder in one preferred share: a core position held for income, a ladder
/// of resting limit buys below a reference price, and one exit per acquired lot at a target
/// return net of costs.
/// </summary>
/// <remarks>
/// <para>
/// Decisions are made at day end from daily bars and orders fill from the next bar onward. Every
/// buy is admitted by <see cref="LadderCapitalGate"/> against the core or trading budget and the
/// cash above <see cref="PreferredLiquidityHarvestingParameters.ProtectedReserve"/>. Each filled
/// buy becomes a <see cref="TradingLot"/>; its exit nominates that lot
/// (<see cref="OrderRequest.TargetLotId"/>), so with
/// <see cref="PreferredLiquidityHarvestingParameters.RequiredAccountRules"/> an exit can never sell
/// core shares. A rung whose lot has exited is placed again after a cooldown, funded only by
/// settled cash.
/// </para>
/// <para>
/// Buying pauses, and working buys are cancelled, when the price is stale, when account equity
/// falls <see cref="PreferredLiquidityHarvestingParameters.DrawdownPauseFraction"/> below its
/// high-water mark, or on a five- or twenty-session decline; exits keep working. Each pause and
/// resumption is recorded with its reason in <see cref="Journal"/>.
/// </para>
/// <para>
/// Limits of this version: fills come from daily bars with no queue model; run with
/// <see cref="BacktestRequest.MaxParticipationRate"/> so resting rungs share each bar's volume.
/// The ladder anchor comes from <see cref="PreferredLiquidityHarvestingParameters.ReferencePrice"/>:
/// a price reference, a required yield, or a relative value against
/// <see cref="PreferredLiquidityHarvestingParameters.ReferenceSymbol"/>; each session's valuation
/// and its inputs are kept in <see cref="Valuations"/>. A stale reference pauses buying under the
/// relative-value method rather than reading as a zero spread. The yield methods assume a constant
/// forward dividend and do not value the security during a suspension. Cash
/// dividends come from the run's corporate actions or
/// <see cref="Strategies.PreferredRotation.PreferredDividendSchedule"/>, not from this strategy.
/// </para>
/// </remarks>
public sealed class PreferredLiquidityHarvestingStrategy : BacktestStrategyBase, IBacktestOrderTerminationObserver
{
    /// <summary>Rule-set version recorded with runs.</summary>
    public const string Version = "preferred-liquidity-harvesting-v2";

    private readonly PreferredLiquidityHarvestingParameters _p;
    private readonly string _symbol;
    private readonly Rung[] _rungs;
    private readonly Dictionary<Guid, TradingLot> _lots = [];
    private readonly Dictionary<Guid, WorkingOrder> _orders = [];
    private readonly HashSet<Guid> _coreLots = [];
    private readonly List<decimal> _closes = [];
    private readonly List<LadderDecision> _journal = [];
    private readonly List<PreferredValuation> _valuations = [];
    private readonly string? _referenceSymbol;
    private readonly RollingWindowStatistics _spread;
    private DateOnly? _referenceBarDate;
    private decimal _referenceBarClose;
    private decimal? _referenceClose;
    private int _referenceStaleDays;
    private readonly Queue<(Guid LotId, string Reason)> _reclassifications = new();
    private string _accountId = BacktestDefaults.DefaultBrokerageAccountId;
    private DateOnly? _barDate;
    private decimal _barClose;
    private bool _seenBar;
    private int _session;
    private int _staleDays;
    private decimal _highWaterMark;
    private string? _pauseReason;
    private Guid? _coreOrderId;
    private long _coreShares;
    private decimal _coreCost;
    private decimal _tradingRealized;
    private decimal _commissions;
    private int _lotsClosed;

    /// <summary>Creates the strategy with the default PCG-PA parameters.</summary>
    public PreferredLiquidityHarvestingStrategy()
        : this(new PreferredLiquidityHarvestingParameters())
    {
    }

    /// <summary>Creates the strategy with explicit parameters.</summary>
    public PreferredLiquidityHarvestingStrategy(PreferredLiquidityHarvestingParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.Validate();
        _p = parameters;
        _symbol = parameters.TradedSymbol.Trim().ToUpperInvariant();
        _rungs = Enumerable.Range(0, parameters.RungCount).Select(static index => new Rung(index)).ToArray();
        _referenceSymbol = string.IsNullOrWhiteSpace(parameters.ReferenceSymbol) ? null : parameters.ReferenceSymbol.Trim().ToUpperInvariant();
        _spread = new RollingWindowStatistics(
            Math.Max(2, parameters.RelativeValueWindowSessions),
            Math.Clamp(parameters.RelativeValueMinimumObservations, 2, Math.Max(2, parameters.RelativeValueWindowSessions)));
    }

    /// <inheritdoc/>
    public override string Name => $"Preferred Liquidity Harvesting {_symbol}";

    /// <summary>Parameters the strategy was built with.</summary>
    public PreferredLiquidityHarvestingParameters Parameters => _p;

    /// <summary>Every decision and lot event, in order.</summary>
    public IReadOnlyList<LadderDecision> Journal => _journal;

    /// <summary>Trading lots still held, keyed by lot id.</summary>
    public IReadOnlyDictionary<Guid, TradingLot> TradingLots => _lots;

    /// <summary>Lots held as the core position, including lots reclassified from trading.</summary>
    public IReadOnlyCollection<Guid> CoreLots => _coreLots;

    /// <summary>Each session's valuation and the inputs behind it.</summary>
    public IReadOnlyList<PreferredValuation> Valuations => _valuations;

    /// <summary>Latest close of the traded security, or <c>null</c> before the first bar.</summary>
    public decimal? LastClose => _closes.Count > 0 ? _closes[^1] : null;

    /// <summary>Why buying is paused, or <c>null</c> while it is not.</summary>
    public string? PauseReason => _pauseReason;

    /// <summary>
    /// Asks for a trading lot to become part of the core position at the next session end. Its
    /// exit is cancelled and the decision is recorded; the lot is never sold by the ladder again.
    /// </summary>
    public void RequestReclassifyToCore(Guid lotId, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        _reclassifications.Enqueue((lotId, reason.Trim()));
    }

    /// <summary>Splits the strategy's result into core, trading and cost components at <paramref name="price"/>.</summary>
    public LadderAttribution Attribute(decimal price)
    {
        var tradingShares = _lots.Values.Sum(static lot => lot.Quantity);
        var tradingCost = _lots.Values.Sum(static lot => lot.Quantity * lot.CostPerShare);
        return new LadderAttribution(
            _coreShares,
            _coreCost,
            _coreShares * price - _coreCost,
            _tradingRealized,
            tradingShares,
            tradingCost,
            tradingShares * price - tradingCost,
            _lotsClosed,
            _commissions);
    }

    /// <inheritdoc/>
    public override void Initialize(IBacktestContext ctx)
    {
        if (!string.IsNullOrWhiteSpace(_p.AccountId))
            _accountId = _p.AccountId.Trim();
        else if (ctx.Accounts.Count == 1)
            _accountId = ctx.Accounts.Keys.Single();

        if (ctx.Accounts.TryGetValue(_accountId, out var account)
            && account.Rules != PreferredLiquidityHarvestingParameters.RequiredAccountRules() with
            {
                AnnualMarginRate = account.Rules.AnnualMarginRate,
                AnnualShortRebateRate = account.Rules.AnnualShortRebateRate,
                AnnualCashInterestRate = account.Rules.AnnualCashInterestRate
            })
        {
            Record(ctx.CurrentDate, LadderAction.Unavailable, reason: "account_rules_differ_from_required");
        }
    }

    /// <inheritdoc/>
    public override void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        if (_referenceSymbol is not null && bar.Symbol.Equals(_referenceSymbol, StringComparison.OrdinalIgnoreCase))
        {
            _referenceBarDate = ctx.CurrentDate;
            _referenceBarClose = bar.Close;
            return;
        }

        if (!bar.Symbol.Equals(_symbol, StringComparison.OrdinalIgnoreCase))
            return;

        _barDate = ctx.CurrentDate;
        _barClose = bar.Close;
        _seenBar = true;
    }

    /// <inheritdoc/>
    public override void OnOrderFill(FillEvent fill, IBacktestContext ctx)
    {
        _commissions += fill.Commission;
        if (!_orders.TryGetValue(fill.OrderId, out var order))
            return;

        var quantity = Math.Abs(fill.FilledQuantity);
        switch (order.Kind)
        {
            case OrderKind.CoreBuy:
                if (FindOpenedLot(ctx, fill) is { } coreLot)
                    _coreLots.Add(coreLot.LotId);
                _coreShares += quantity;
                _coreCost += quantity * fill.FillPrice + fill.Commission;
                break;

            case OrderKind.RungBuy:
                var rung = _rungs[order.Rung!.Value];
                rung.Remaining -= quantity;
                if (FindOpenedLot(ctx, fill) is { } opened)
                {
                    _lots[opened.LotId] = new TradingLot(opened.LotId, rung.Index, fill.OrderId, fill.FillId, ctx.CurrentDate,
                        quantity, (quantity * fill.FillPrice + fill.Commission) / quantity, 0, 0, null);
                    Record(ctx.CurrentDate, LadderAction.RungFilled, rung.Index, opened.LotId, fill.OrderId, fill.FillPrice, quantity,
                        quantity * fill.FillPrice + fill.Commission, "filled");
                }
                else
                {
                    Record(ctx.CurrentDate, LadderAction.Unavailable, rung.Index, null, fill.OrderId, fill.FillPrice, quantity,
                        reason: "filled_lot_not_found");
                }

                break;

            case OrderKind.Exit when _lots.TryGetValue(order.LotId!.Value, out var lot):
                var proceeds = quantity * fill.FillPrice - fill.Commission;
                _tradingRealized += proceeds - quantity * lot.CostPerShare;
                var left = lot.Quantity - quantity;
                if (left > 0)
                {
                    _lots[lot.LotId] = lot with { Quantity = left };
                }
                else
                {
                    _lots.Remove(lot.LotId);
                    _lotsClosed++;
                    _rungs[lot.Rung].CooldownFromSession = _session;
                }

                Record(ctx.CurrentDate, LadderAction.ExitFilled, lot.Rung, lot.LotId, fill.OrderId, fill.FillPrice, quantity, proceeds,
                    left > 0 ? "partial" : "closed");
                break;

            case OrderKind.Exit:
                Record(ctx.CurrentDate, LadderAction.Unavailable, null, order.LotId, fill.OrderId, fill.FillPrice, quantity,
                    reason: "exit_filled_for_untracked_lot");
                break;
        }

        order.Remaining -= quantity;
    }

    /// <inheritdoc/>
    public void OnOrderTerminated(Guid orderId)
    {
        if (!_orders.Remove(orderId, out var order))
            return;

        switch (order.Kind)
        {
            case OrderKind.CoreBuy:
                _coreOrderId = null;
                break;
            case OrderKind.RungBuy:
                var rung = _rungs[order.Rung!.Value];
                rung.OrderId = null;
                rung.CancelRequested = false;
                break;
            case OrderKind.Exit when _lots.TryGetValue(order.LotId!.Value, out var lot) && lot.ExitOrderId == orderId:
                _lots[lot.LotId] = lot with { ExitOrderId = null };
                break;
        }
    }

    /// <inheritdoc/>
    public override void OnDayEnd(DateOnly date, IBacktestContext ctx)
    {
        if (!_seenBar || date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return;

        var printed = _barDate == date;
        _session++;
        if (printed)
        {
            _closes.Add(_barClose);
            _staleDays = 0;
        }
        else
        {
            _staleDays++;
        }

        UpdateReference(date, printed);
        AgeLots(date, printed);
        ApplyReclassifications(date, ctx);

        if (!ctx.Accounts.TryGetValue(_accountId, out var account))
        {
            Record(date, LadderAction.Unavailable, reason: "account_not_found");
            return;
        }

        _highWaterMark = Math.Max(_highWaterMark, account.Equity);
        UpdatePause(date, ctx, account);
        PlaceExits(date, ctx, account);

        if (_pauseReason is not null || !printed)
            return;

        CancelStaleRungs(date, ctx);
        ProposeBuys(date, ctx, account);
    }

    private void UpdateReference(DateOnly date, bool tradedPrinted)
    {
        if (_referenceSymbol is null)
            return;

        var referencePrinted = _referenceBarDate == date;
        if (referencePrinted)
        {
            _referenceClose = _referenceBarClose;
            _referenceStaleDays = 0;
        }
        else if (_referenceClose is not null)
        {
            _referenceStaleDays++;
        }

        if (ReferenceStale)
        {
            // A data gap invalidates the spread history: the next estimate needs fresh synchronized data.
            _spread.Clear();
            return;
        }

        if (tradedPrinted && referencePrinted
            && PreferredValuationFormulas.Yield(_p.AnnualDividendPerShare, _barClose) is { } tradedYield
            && PreferredValuationFormulas.Yield(_p.ReferenceAnnualDividendPerShare, _referenceBarClose) is { } referenceYield)
        {
            _spread.Add((double)(tradedYield - referenceYield));
        }
    }

    private bool ReferenceStale => _referenceClose is not null && _referenceStaleDays > _p.MaxReferenceStaleDays;

    private void AgeLots(DateOnly date, bool printed)
    {
        foreach (var lot in _lots.Values.ToArray())
        {
            var aged = lot with
            {
                SessionsHeld = lot.SessionsHeld + 1,
                BarsObserved = lot.BarsObserved + (printed ? 1 : 0)
            };
            _lots[lot.LotId] = aged;
            if (aged.SessionsHeld == _p.LotAgingReviewSessions)
                Record(date, LadderAction.LotAgingReview, lot.Rung, lot.LotId, lot.ExitOrderId, null, lot.Quantity,
                    lot.Quantity * lot.CostPerShare, $"held_{aged.SessionsHeld}_sessions_{aged.BarsObserved}_bars");
        }
    }

    private void ApplyReclassifications(DateOnly date, IBacktestContext ctx)
    {
        while (_reclassifications.TryDequeue(out var request))
        {
            if (!_lots.Remove(request.LotId, out var lot))
            {
                Record(date, LadderAction.Unavailable, null, request.LotId, null, null, null, reason: "reclassify_lot_not_held");
                continue;
            }

            if (lot.ExitOrderId is { } exitOrderId)
                ctx.CancelOrder(exitOrderId);

            _coreLots.Add(lot.LotId);
            _coreShares += lot.Quantity;
            _coreCost += lot.Quantity * lot.CostPerShare;
            Record(date, LadderAction.LotReclassifiedToCore, lot.Rung, lot.LotId, lot.ExitOrderId, null, lot.Quantity,
                lot.Quantity * lot.CostPerShare, request.Reason);
        }
    }

    private void UpdatePause(DateOnly date, IBacktestContext ctx, FinancialAccountSnapshot account)
    {
        var reason = PauseCondition(account);
        if (reason is null)
        {
            if (_pauseReason is not null)
                Record(date, LadderAction.Resumed, reason: $"cleared_{_pauseReason}");
            _pauseReason = null;
            return;
        }

        if (_pauseReason != reason)
            Record(date, LadderAction.Paused, reason: reason);
        _pauseReason = reason;

        foreach (var (orderId, order) in _orders)
        {
            if (order.Kind == OrderKind.Exit || order.CancelRequested)
                continue;
            order.CancelRequested = true;
            if (order.Rung is { } rung)
                _rungs[rung].CancelRequested = true;
            ctx.CancelOrder(orderId);
        }
    }

    private string? PauseCondition(FinancialAccountSnapshot account)
    {
        if (_staleDays > _p.MaxStalePriceDays)
            return "stale_price";
        if (_p.ReferencePrice == LadderReferencePrice.RelativeValue && ReferenceStale)
            return "reference_stale";
        if (_highWaterMark > 0m && 1m - account.Equity / _highWaterMark >= _p.DrawdownPauseFraction)
            return "drawdown";
        if (Decline(5) >= _p.FiveSessionDeclinePause)
            return "five_session_decline";
        if (Decline(20) >= _p.TwentySessionDeclinePause)
            return "twenty_session_decline";
        return null;
    }

    private decimal Decline(int sessions)
    {
        if (_closes.Count <= sessions || _closes[^(sessions + 1)] <= 0m)
            return 0m;
        return 1m - _closes[^1] / _closes[^(sessions + 1)];
    }

    private void PlaceExits(DateOnly date, IBacktestContext ctx, FinancialAccountSnapshot account)
    {
        foreach (var lot in _lots.Values.Where(static lot => lot.ExitOrderId is null).ToArray())
        {
            var held = account.OpenLots?.FirstOrDefault(open => open.LotId == lot.LotId);
            if (held is null || held.Quantity < lot.Quantity)
            {
                Record(date, LadderAction.ExitBlocked, lot.Rung, lot.LotId, null, null, lot.Quantity, reason: "nominated_lot_missing");
                continue;
            }

            var limit = LadderPricing.ExitLimitForCost(lot.CostPerShare, _p);
            var orderId = ctx.PlaceOrder(new OrderRequest(_symbol, -lot.Quantity, OrderType.Limit, LimitPrice: limit,
                TimeInForce: TimeInForce.GoodTilCancelled, AccountId: _accountId)
            {
                TargetLotId = lot.LotId
            });
            _orders[orderId] = new WorkingOrder(OrderKind.Exit, null, lot.LotId, lot.Quantity, limit);
            _lots[lot.LotId] = lot with { ExitOrderId = orderId };
            Record(date, LadderAction.ExitPlaced, lot.Rung, lot.LotId, orderId, limit, lot.Quantity,
                lot.Quantity * limit * (1m - _p.CostRate), "net_target");
        }
    }

    private void CancelStaleRungs(DateOnly date, IBacktestContext ctx)
    {
        foreach (var rung in _rungs)
        {
            if (rung.OrderId is not { } orderId || rung.CancelRequested || rung.Remaining != rung.Quantity
                || _session - rung.PlacedSession < _p.RepriceAfterSessions)
                continue;

            rung.CancelRequested = true;
            if (_orders.TryGetValue(orderId, out var order))
                order.CancelRequested = true;
            ctx.CancelOrder(orderId);
            Record(date, LadderAction.RungRepriced, rung.Index, null, orderId, rung.Limit, rung.Quantity, reason: "unfilled_reprice");
        }
    }

    private void ProposeBuys(DateOnly date, IBacktestContext ctx, FinancialAccountSnapshot account)
    {
        var reference = Anchor(date);
        var proposals = new List<(LadderBuyProposal Proposal, int? Rung, decimal Limit, long Quantity)>();

        if (_coreOrderId is null && _coreShares == 0 && _p.CoreBudget > 0m)
        {
            var limit = LadderPricing.FloorToTick(_barClose, _p.TickSize);
            var quantity = limit <= 0m ? 0L : (long)Math.Floor(_p.CoreBudget / (limit * (1m + _p.CostRate)));
            if (quantity > 0)
                proposals.Add((new LadderBuyProposal($"core-{_session}", LadderCapitalGate.CoreSleeve,
                    LadderPricing.Commitment(quantity, limit, _p.CostRate)), null, limit, quantity));
        }

        if (reference is null)
        {
            Record(date, LadderAction.Unavailable, reason: _valuations.Count > 0 && _valuations[^1].Date == date
                ? _valuations[^1].UnavailableReason ?? "reference_warming_up"
                : "reference_warming_up");
        }
        else
        {
            var workingShares = _orders.Values.Where(static order => order.Kind == OrderKind.RungBuy).Sum(static order => order.Remaining);
            var plannedShares = _lots.Values.Sum(static lot => lot.Quantity) + workingShares;
            foreach (var rung in _rungs)
            {
                if (rung.OrderId is not null || _lots.Values.Any(lot => lot.Rung == rung.Index)
                    || (rung.CooldownFromSession is { } from && _session - from < _p.ReplenishCooldownSessions))
                    continue;

                var limit = LadderPricing.RungLimit(reference.Value, rung.Index, _lots.Count, _p);
                var quantity = LadderPricing.RungQuantity(limit, _lots.Count, _p);
                if (quantity <= 0)
                    continue;
                if (_p.MaxTradingShares > 0 && plannedShares + quantity > _p.MaxTradingShares)
                {
                    Record(date, LadderAction.RungRefused, rung.Index, null, null, limit, quantity, reason: "max_trading_shares");
                    continue;
                }

                plannedShares += quantity;
                proposals.Add((new LadderBuyProposal($"rung-{rung.Index}-{_session}", LadderCapitalGate.TradingSleeve,
                    LadderPricing.Commitment(quantity, limit, _p.CostRate)), rung.Index, limit, quantity));
            }
        }

        if (proposals.Count == 0)
            return;

        var plan = LadderCapitalGate.Evaluate(_p, CapitalState(account), proposals.Select(static item => item.Proposal).ToArray(), ctx.CurrentTime);
        var decisions = plan.Decisions.ToDictionary(static decision => decision.RequestId, StringComparer.Ordinal);
        foreach (var (proposal, rungIndex, limit, quantity) in proposals)
        {
            var decision = decisions[proposal.RequestId];
            var isCore = rungIndex is null;
            if (decision.Outcome != SleeveCapitalReservationOutcome.Granted)
            {
                Record(date, isCore ? LadderAction.CoreBuyRefused : LadderAction.RungRefused, rungIndex, null, null, limit, quantity,
                    proposal.Commitment, decision.Outcome.ToString());
                continue;
            }

            var orderId = ctx.PlaceOrder(new OrderRequest(_symbol, quantity, OrderType.Limit, LimitPrice: limit,
                TimeInForce: TimeInForce.GoodTilCancelled, AccountId: _accountId));
            _orders[orderId] = new WorkingOrder(isCore ? OrderKind.CoreBuy : OrderKind.RungBuy, rungIndex, null, quantity, limit);
            if (isCore)
            {
                _coreOrderId = orderId;
                Record(date, LadderAction.CoreBuyPlaced, null, null, orderId, limit, quantity, proposal.Commitment, "granted");
                continue;
            }

            var rung = _rungs[rungIndex!.Value];
            rung.OrderId = orderId;
            rung.Limit = limit;
            rung.Quantity = quantity;
            rung.Remaining = quantity;
            rung.PlacedSession = _session;
            rung.CooldownFromSession = null;
            Record(date, LadderAction.RungPlaced, rung.Index, null, orderId, limit, quantity, proposal.Commitment, "granted");
        }
    }

    private LadderCapitalState CapitalState(FinancialAccountSnapshot account) =>
        new(
            account.SettledCash,
            _coreCost,
            _lots.Values.Sum(static lot => lot.Quantity * lot.CostPerShare),
            _orders
                .Where(static pair => pair.Value.Kind != OrderKind.Exit && pair.Value.Remaining > 0)
                .Select(pair => new LadderBuyProposal(
                    pair.Key.ToString("N"),
                    pair.Value.Kind == OrderKind.CoreBuy ? LadderCapitalGate.CoreSleeve : LadderCapitalGate.TradingSleeve,
                    LadderPricing.Commitment(pair.Value.Remaining, pair.Value.Limit, _p.CostRate)))
                .ToArray());

    private decimal? Anchor(DateOnly date)
    {
        if (_p.ReferencePrice is LadderReferencePrice.PriorClose or LadderReferencePrice.RollingMedian)
            return Reference();

        var valuation = Value(date);
        _valuations.Add(valuation);
        if (valuation.Price is not { } price)
            return null;
        return _p.AnchorAtOrBelowMarket ? Math.Min(price, _barClose) : price;
    }

    private PreferredValuation Value(DateOnly date)
    {
        var method = _p.ReferencePrice;
        var tradedYield = PreferredValuationFormulas.Yield(_p.AnnualDividendPerShare, _barClose);
        if (tradedYield is null)
            return new(date, method, null, "nonpositive_price", null, null, null, _spread.Count);

        if (method == LadderReferencePrice.RequiredYield)
        {
            var price = PreferredValuationFormulas.RequiredYieldPrice(_p.AnnualDividendPerShare, _p.RequiredYield);
            return new(date, method, price, price is null ? "nonpositive_yield_denominator" : null, tradedYield, null, null, 0);
        }

        if (ReferenceStale || _referenceClose is null)
            return new(date, method, null, _referenceClose is null ? "reference_unavailable" : "reference_stale", tradedYield, null, null, _spread.Count);

        var referenceYield = PreferredValuationFormulas.Yield(_p.ReferenceAnnualDividendPerShare, _referenceClose.Value);
        if (referenceYield is null)
            return new(date, method, null, "nonpositive_price", tradedYield, null, null, _spread.Count);
        if (_spread.Count < _spread.MinimumObservations || _spread.Mean is not { } mean)
            return new(date, method, null, "relative_value_warming_up", tradedYield, referenceYield, null, _spread.Count);

        var spread = (decimal)mean;
        var value = PreferredValuationFormulas.RelativeValuePrice(_p.AnnualDividendPerShare, referenceYield.Value, spread);
        return new(date, method, value, value is null ? "nonpositive_yield_denominator" : null, tradedYield, referenceYield, spread, _spread.Count);
    }

    private decimal? Reference()
    {
        if (_p.ReferencePrice == LadderReferencePrice.PriorClose)
            return _closes.Count > 0 ? _closes[^1] : null;

        if (_closes.Count < _p.ReferenceWindowSessions)
            return null;

        var window = _closes.Skip(_closes.Count - _p.ReferenceWindowSessions).Order().ToArray();
        var middle = window.Length / 2;
        return window.Length % 2 == 1 ? window[middle] : (window[middle - 1] + window[middle]) / 2m;
    }

    private OpenLot? FindOpenedLot(IBacktestContext ctx, FillEvent fill) =>
        ctx.Accounts.TryGetValue(_accountId, out var account)
            ? account.OpenLots?.FirstOrDefault(lot => lot.OpenFillId == fill.FillId && !lot.IsShort)
            : null;

    private void Record(DateOnly date, LadderAction action, int? rung = null, Guid? lotId = null, Guid? orderId = null,
        decimal? price = null, long? quantity = null, decimal? cash = null, string reason = "") =>
        _journal.Add(new LadderDecision(date, action, rung, lotId, orderId, price, quantity, cash, reason));

    private enum OrderKind
    {
        CoreBuy,
        RungBuy,
        Exit
    }

    private sealed class WorkingOrder(OrderKind kind, int? rung, Guid? lotId, long remaining, decimal limit)
    {
        public OrderKind Kind { get; } = kind;
        public int? Rung { get; } = rung;
        public Guid? LotId { get; } = lotId;
        public long Remaining { get; set; } = remaining;
        public decimal Limit { get; } = limit;
        public bool CancelRequested { get; set; }
    }

    private sealed class Rung(int index)
    {
        public int Index { get; } = index;
        public Guid? OrderId { get; set; }
        public decimal Limit { get; set; }
        public long Quantity { get; set; }
        public long Remaining { get; set; }
        public int PlacedSession { get; set; }
        public int? CooldownFromSession { get; set; }
        public bool CancelRequested { get; set; }
    }
}
