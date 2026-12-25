using Meridian.Execution.Models;
using Meridian.Execution.Interfaces;
using Meridian.Ledger;
using OrderRequest = Meridian.Backtesting.Sdk.OrderRequest;
using OrderType = Meridian.Backtesting.Sdk.OrderType;

namespace Meridian.Strategies.Live;

/// <summary>
/// Live-session context handed to strategy code. Implements <see cref="IBacktestContext"/> so the
/// same strategy callbacks that run under <c>BacktestEngine</c> can place orders against a live
/// session, and <see cref="IExecutionContext"/> so lifecycle-aware strategies see the gateway,
/// feed, and portfolio surfaces. Orders are queued and drained by the live engine each event,
/// mirroring the backtest engine's collect-then-route loop; they are then routed through the
/// governed order management system rather than filled locally.
/// </summary>
public sealed partial class LiveStrategyExecutionContext : IBacktestContext, IExecutionContext
{
    private readonly ILiveFeedAdapter _feed;
    private readonly IPortfolioState _portfolio;
    private readonly IPortfolioState _visiblePortfolio;
    private readonly Lock _orderLock = new();
    private readonly List<Order> _pendingOrders = [];
    private readonly List<Guid> _pendingCancellations = [];
    private readonly List<Guid> _locallyCancelledOrders = [];

    // The price in the market event the strategy was handling when it placed each queued order,
    // kept only for orders in that event's own symbol. Guarded by _orderLock.
    private readonly Dictionary<Guid, Meridian.Execution.Sdk.OrderMarketReference> _decisionReferences = [];
    private (string Symbol, Meridian.Execution.Sdk.OrderMarketReference Reference)? _eventInHand;
    private readonly string _defaultAccountId;
    private readonly string? _accountingFinancialAccountId;
    private readonly string? _accountingStrategyRunId;
    private Meridian.Ledger.Ledger _sessionLedger = new();

    /// <summary>A context whose strategy sees <paramref name="portfolio"/> directly.</summary>
    public LiveStrategyExecutionContext(
        IOrderGateway gateway,
        ILiveFeedAdapter feed,
        IPortfolioState portfolio,
        IReadOnlySet<string> universe,
        string defaultAccountId = BacktestDefaults.DefaultBrokerageAccountId,
        string? accountingFinancialAccountId = null,
        string? accountingStrategyRunId = null)
        : this(gateway, feed, portfolio, universe, defaultAccountId, accountingFinancialAccountId,
            accountingStrategyRunId, runBook: null)
    {
    }

    /// <param name="portfolio">
    /// The portfolio the run trades against. Strategies see it only when neither an accounting
    /// account scope nor a <paramref name="runBook"/> is supplied.
    /// </param>
    /// <param name="runBook">
    /// The run's own book, for a run without a scoped accounting account. When supplied,
    /// strategies see the run's own cash, value, positions and account (marked at the feed
    /// price) instead of the shared portfolio, which also holds other runs' trades, manual
    /// orders and holdings that predate the run.
    /// </param>
    internal LiveStrategyExecutionContext(
        IOrderGateway gateway,
        ILiveFeedAdapter feed,
        IPortfolioState portfolio,
        IReadOnlySet<string> universe,
        string defaultAccountId,
        string? accountingFinancialAccountId,
        string? accountingStrategyRunId,
        LiveRunBook? runBook)
    {
        Gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _feed = feed ?? throw new ArgumentNullException(nameof(feed));
        ArgumentNullException.ThrowIfNull(portfolio);
        _accountingFinancialAccountId = string.IsNullOrWhiteSpace(accountingFinancialAccountId) ? null : accountingFinancialAccountId;
        if (runBook is not null && _accountingFinancialAccountId is not null)
            throw new ArgumentException("A run with a scoped accounting account observes that account, not a run book.", nameof(runBook));
        RunBook = runBook;
        _portfolio = runBook is null ? portfolio : runBook.AsPortfolioState(GetLastPrice);
        Universe = universe ?? throw new ArgumentNullException(nameof(universe));
        _defaultAccountId = defaultAccountId;
        _accountingStrategyRunId = string.IsNullOrWhiteSpace(accountingStrategyRunId) ? null : accountingStrategyRunId;
        _visiblePortfolio = _accountingFinancialAccountId is null ? _portfolio : new ScopedPortfolioView(this);
        CurrentTime = DateTimeOffset.UtcNow;
        CurrentDate = DateOnly.FromDateTime(CurrentTime.UtcDateTime);
    }

    // ── IExecutionContext ────────────────────────────────────────────────────

    /// <inheritdoc/>
    public IOrderGateway Gateway { get; }

    /// <inheritdoc/>
    public ILiveFeedAdapter Feed => _feed;

    /// <inheritdoc/>
    public IPortfolioState Portfolio => _visiblePortfolio;

    /// <inheritdoc cref="IBacktestContext.Universe"/>
    public IReadOnlySet<string> Universe { get; }

    /// <inheritdoc cref="IBacktestContext.CurrentTime"/>
    public DateTimeOffset CurrentTime { get; private set; }

    /// <inheritdoc/>
    IReadOnlyLedger? IExecutionContext.Ledger => _sessionLedger;

    // ── IBacktestContext ─────────────────────────────────────────────────────

    /// <inheritdoc/>
    public DateOnly CurrentDate { get; private set; }

    /// <inheritdoc/>
    public decimal Cash => _accountingFinancialAccountId is null ? _portfolio.Cash : ReadScopedAccountSnapshot().Cash;

    /// <inheritdoc/>
    public decimal PortfolioValue => _accountingFinancialAccountId is null ? _portfolio.PortfolioValue
        : RequireEquity(ReadScopedAccountSnapshot());

    /// <inheritdoc/>
    public IReadOnlyDictionary<string, Position> Positions => ToStrategyPositions(_accountingFinancialAccountId is null
        ? _portfolio.Positions.Values : ReadScopedAccountSnapshot().Positions);

    private static IReadOnlyDictionary<string, Position> ToStrategyPositions(IEnumerable<Meridian.Execution.Sdk.IPosition> positions) =>
        positions.ToDictionary(
            static item => item.Symbol,
            static item => new Position(item.Symbol, item.Quantity, item.AverageCostBasis, item.UnrealizedPnl, item.RealizedPnl)
            {
                // The unrounded size travels with the position: a strategy attributing ownership
                // cannot tell a foreign fractional holding from no holding without it.
                ExactQuantity = item.ExactQuantity
            },
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Signed market value from what <see cref="Meridian.Execution.Sdk.IPosition"/> exposes: open cost plus unrealised
    /// P&amp;L equals quantity × multiplier × mark for an ordinary position. A variation-margin
    /// position reports only its unsettled change as unrealised, so this approximates its exposure.
    /// </summary>
    private static decimal SignedMarketValue(Meridian.Execution.Sdk.IPosition position)
    {
        var (quantity, multiplier) = position is ExecutionPosition execution
            ? (execution.ExactQuantity, execution.ContractMultiplier)
            : ((decimal)position.Quantity, 1m);
        return (quantity * multiplier * position.AverageCostBasis) + position.UnrealizedPnl;
    }

    /// <summary>
    /// The holdings strategies observe through <see cref="Positions"/> (the scoped account, or the
    /// shared portfolio), at their exact size and with their contract multiplier. Throws as
    /// <see cref="Positions"/> does when the scoped account cannot be read.
    /// </summary>
    internal IReadOnlyList<Promotions.StrategyRunHolding> CaptureObservedHoldings() =>
        (_accountingFinancialAccountId is null ? _portfolio.Positions.Values : ReadScopedAccountSnapshot().Positions)
            .Select(static position => new Promotions.StrategyRunHolding(position.Symbol, position.ExactQuantity,
                position is ExecutionPosition { ContractMultiplier: > 0m } execution ? execution.ContractMultiplier : 1m))
            .ToArray();

    /// <summary>The run's own book, when strategies trade against it; otherwise null.</summary>
    internal LiveRunBook? RunBook { get; }

    /// <summary>True when strategies observe a scoped accounting account rather than a run book or the shared portfolio.</summary>
    internal bool HasScopedAccounting => _accountingFinancialAccountId is not null;

    /// <inheritdoc/>
    public IReadOnlyDictionary<string, FinancialAccountSnapshot> Accounts
    {
        get
        {
            if (_accountingFinancialAccountId is not null)
                return ToStrategyAccount(ReadScopedAccountSnapshot());
            if (RunBook is { } book)
                return book.Value(GetLastPrice).Accounts;

            var positions = Positions;
            var longMarketValue = 0m;
            var shortMarketValue = 0m;
            var holdsShort = false;
            foreach (var position in _portfolio.Positions.Values)
            {
                var value = SignedMarketValue(position);
                // Exact, not whole-share, quantity: a -0.5 short rounds to 0 and would be filed long.
                if (position.ExactQuantity < 0m)
                {
                    holdsShort = true;
                    shortMarketValue += value;
                }
                else
                {
                    longMarketValue += value;
                }
            }

            var cash = _portfolio.Cash;
            var snapshot = new FinancialAccountSnapshot(
                AccountId: _defaultAccountId,
                DisplayName: "Live Session Account",
                Kind: FinancialAccountKind.Brokerage,
                Institution: Gateway.BrokerName,
                Cash: cash,
                MarginBalance: Math.Min(0m, cash),
                LongMarketValue: longMarketValue,
                ShortMarketValue: shortMarketValue,
                Equity: _portfolio.PortfolioValue,
                Positions: positions,
                // Permissions come from the broker's account snapshot when one is supplied. Buying
                // power above cash is not evidence of a margin account (it can include unsettled
                // proceeds), so without a snapshot margin is reported unavailable. Holding a short is
                // the only state that proves the broker permits short selling.
                Rules: ResolveFallbackRules(holdsShort));
            return new Dictionary<string, FinancialAccountSnapshot>(StringComparer.OrdinalIgnoreCase)
            {
                [_defaultAccountId] = snapshot
            };
        }
    }

    /// <summary>
    /// Supplies the broker's latest account snapshot for the shared-portfolio view. When it returns a
    /// snapshot, margin and short-sale permissions come from its margin regime and short flag; an
    /// unreported value is treated as not permitted.
    /// </summary>
    internal Func<Meridian.Execution.Sdk.BrokerageAccountSnapshotDto?>? AccountSnapshotAccessor { get; init; }

    private FinancialAccountRules ResolveFallbackRules(bool holdsShort)
    {
        if (AccountSnapshotAccessor?.Invoke() is { } account)
        {
            var marginAccount = account.MarginRegime is Meridian.Execution.Sdk.BrokerageMarginRegime.RegulationT or Meridian.Execution.Sdk.BrokerageMarginRegime.PortfolioMargin;
            return new FinancialAccountRules(
                AllowMargin: marginAccount,
                AllowShortSelling: marginAccount && account.ShortingEnabled == true);
        }

        return new FinancialAccountRules(AllowMargin: false, AllowShortSelling: holdsShort);
    }

    /// <inheritdoc/>
    public IReadOnlyLedger Ledger => _sessionLedger;

    /// <summary>Shows strategies the run's own journal. Called once, before the strategy starts.</summary>
    internal void AttachRunLedger(Meridian.Ledger.Ledger ledger)
        => _sessionLedger = ledger ?? throw new ArgumentNullException(nameof(ledger));

    /// <inheritdoc/>
    public decimal? GetLastPrice(string symbol)
    {
        if (_feed.GetLastTrade(symbol) is { Price: > 0m } trade)
        {
            return trade.Price;
        }

        if (_feed.GetLastQuote(symbol) is { IsTwoSided: true } quote)
        {
            var mid = quote.MidPrice ?? (quote.BidPrice + quote.AskPrice) / 2m;
            if (mid > 0m)
            {
                return mid;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public Guid PlaceOrder(OrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.TakeProfitPrice.HasValue || request.StopLossPrice.HasValue)
        {
            throw new NotSupportedException(
                "Contingent take-profit/stop-loss exits are not supported by the live trading engine yet. " +
                "Place explicit exit orders instead of attached brackets.");
        }

        return Enqueue(new Order(
            OrderId: Guid.NewGuid(),
            Symbol: request.Symbol,
            Type: request.Type,
            Quantity: request.Quantity,
            LimitPrice: request.LimitPrice,
            StopPrice: request.StopPrice,
            SubmittedAt: CurrentTime,
            TimeInForce: request.TimeInForce,
            ExecutionModel: request.ExecutionModel,
            AllowPartialFills: request.AllowPartialFills,
            ProviderParameters: request.ProviderParameters,
            AccountId: request.AccountId ?? _defaultAccountId));
    }

    /// <inheritdoc/>
    public Guid PlaceBracketOrder(BracketOrderRequest request)
        => throw new NotSupportedException(
            "Bracket orders are not supported by the live trading engine yet. " +
            "Place explicit entry and exit orders instead.");

    /// <inheritdoc/>
    public Guid PlaceMarketOrder(string symbol, long quantity) =>
        PlaceMarketOrder(symbol, quantity, _defaultAccountId);

    /// <inheritdoc/>
    public Guid PlaceMarketOrder(string symbol, long quantity, string accountId) =>
        PlaceOrder(new OrderRequest(symbol, quantity, OrderType.Market, AccountId: accountId));

    /// <inheritdoc/>
    public Guid PlaceLimitOrder(string symbol, long quantity, decimal limitPrice) =>
        PlaceLimitOrder(symbol, quantity, limitPrice, _defaultAccountId);

    /// <inheritdoc/>
    public Guid PlaceLimitOrder(string symbol, long quantity, decimal limitPrice, string accountId) =>
        PlaceOrder(new OrderRequest(symbol, quantity, OrderType.Limit, LimitPrice: limitPrice, AccountId: accountId));

    /// <inheritdoc/>
    public Guid PlaceStopMarketOrder(string symbol, long quantity, decimal stopPrice) =>
        PlaceStopMarketOrder(symbol, quantity, stopPrice, _defaultAccountId);

    /// <inheritdoc/>
    public Guid PlaceStopMarketOrder(string symbol, long quantity, decimal stopPrice, string accountId) =>
        PlaceOrder(new OrderRequest(symbol, quantity, OrderType.StopMarket, StopPrice: stopPrice, AccountId: accountId));

    /// <inheritdoc/>
    public Guid PlaceStopLimitOrder(string symbol, long quantity, decimal stopPrice, decimal limitPrice) =>
        PlaceStopLimitOrder(symbol, quantity, stopPrice, limitPrice, _defaultAccountId);

    /// <inheritdoc/>
    public Guid PlaceStopLimitOrder(string symbol, long quantity, decimal stopPrice, decimal limitPrice, string accountId) =>
        PlaceOrder(new OrderRequest(
            symbol, quantity, OrderType.StopLimit, LimitPrice: limitPrice, StopPrice: stopPrice, AccountId: accountId));

    /// <inheritdoc/>
    public void CancelOrder(Guid orderId)
    {
        lock (_orderLock)
        {
            // An order still queued locally can be cancelled before it ever reaches the OMS.
            var queuedIndex = _pendingOrders.FindIndex(order => order.OrderId == orderId);
            if (queuedIndex >= 0)
            {
                _pendingOrders.RemoveAt(queuedIndex);
                _decisionReferences.Remove(orderId);
                _orderDecisions.Remove(orderId);
                _orderSizing.Remove(orderId);

                // This cancellation is already terminal and produces no execution report, so a
                // strategy tracking the order would never hear about it. Recorded here so the run
                // session can tell it, the same way it reports outcomes that do come back from the
                // gateway.
                _locallyCancelledOrders.Add(orderId);
                return;
            }

            _pendingCancellations.Add(orderId);
        }
    }

    /// <inheritdoc/>
    public void CancelContingentOrders(Guid parentOrderId)
    {
        // Contingent exits cannot be created in live sessions (PlaceBracketOrder and
        // take-profit/stop-loss requests are rejected), so there is nothing to cancel.
    }

    // ── Engine surface ───────────────────────────────────────────────────────

    /// <summary>Advances the session clock to the timestamp of the event being processed.</summary>
    internal void Advance(DateTimeOffset time)
    {
        CurrentTime = time;
        CurrentDate = DateOnly.FromDateTime(time.UtcDateTime);
    }

    /// <summary>Captures one native receipt for one authorized account without rebuilding money from quotes.</summary>
    internal PositionAccountingEvidenceSnapshot? CapturePositionAccountingEvidence()
    {
        if (_accountingFinancialAccountId is null || _accountingStrategyRunId is null
            || _portfolio is not IPositionAccountingEvidenceSource source)
            return null;
        var captured = source.CapturePositionAccountingEvidence();
        if (!captured.CoveredFinancialAccountIds.Contains(_accountingFinancialAccountId, StringComparer.OrdinalIgnoreCase))
            return null;
        var positions = captured.Positions
            .Where(position => string.Equals(position.FinancialAccountId, _accountingFinancialAccountId, StringComparison.OrdinalIgnoreCase))
            .Where(position => position.StrategyRunId is null || position.StrategyRunId == _accountingStrategyRunId)
            .Select(position => position with
            {
                Quantity = position.StrategyRunId is null ? null : position.Quantity,
                MonetaryBasis = position.StrategyRunId is null ? null : position.MonetaryBasis,
                CoverageFailure = position.StrategyRunId is null
                    ? $"The captured account position has missing or mixed strategy-run acquisition history. {position.CoverageFailure}".TrimEnd()
                    : position.CoverageFailure,
                EvidenceReferences = position.EvidenceReferences is null ? null : Array.AsReadOnly(position.EvidenceReferences.ToArray())
            }).ToArray();
        return captured with
        {
            Positions = Array.AsReadOnly(positions),
            CoveredFinancialAccountIds = Array.AsReadOnly(new[] { _accountingFinancialAccountId }),
            Accounts = Array.AsReadOnly(captured.Accounts.Where(account =>
                string.Equals(account.AccountId, _accountingFinancialAccountId, StringComparison.OrdinalIgnoreCase)).ToArray())
        };
    }

    /// <summary>One native capture supplies every metric in this observation.</summary>
    internal LivePortfolioObservation CapturePortfolioObservation()
    {
        if (_accountingFinancialAccountId is null)
            return new(Cash, PortfolioValue, Positions, Accounts, null);
        var captured = CapturePositionAccountingEvidence();
        if (captured is null && _portfolio is IPositionAccountingEvidenceSource)
            throw new InvalidOperationException("The native source does not cover the run's authorized financial-account observation.");
        var account = captured is not null ? SelectCapturedAccount(captured)
            : (_portfolio as IMultiAccountPortfolioState)?.GetAccount(_accountingFinancialAccountId)?.TakeSnapshot()
                ?? throw new InvalidOperationException("The run's authorized financial-account partition is unavailable.");
        return new(account.Cash, RequireEquity(account), ToStrategyPositions(account.Positions), ToStrategyAccount(account), captured);
    }

    private ExecutionAccountDetailSnapshot ReadScopedAccountSnapshot()
    {
        if (_portfolio is IPositionAccountingEvidenceSource source)
            return SelectCapturedAccount(source.CapturePositionAccountingEvidence());
        return (_portfolio as IMultiAccountPortfolioState)?.GetAccount(_accountingFinancialAccountId!)?.TakeSnapshot()
            ?? throw new InvalidOperationException("The run's authorized financial-account partition is unavailable.");
    }

    private ExecutionAccountDetailSnapshot SelectCapturedAccount(PositionAccountingEvidenceSnapshot captured)
    {
        if (!captured.CoveredFinancialAccountIds.Contains(_accountingFinancialAccountId!, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("The native source does not cover the run's authorized financial account.");
        var accounts = captured.Accounts.Where(account =>
            string.Equals(account.AccountId, _accountingFinancialAccountId, StringComparison.OrdinalIgnoreCase)).ToArray();
        return accounts.Length == 1 ? accounts[0]
            : throw new InvalidOperationException("The native account observation is missing or ambiguous.");
    }

    private static decimal RequireEquity(ExecutionAccountDetailSnapshot account) => account.AccountingEquity
        ?? throw new InvalidOperationException("The native account has no retained accounting equity measurement.");

    private IReadOnlyDictionary<string, FinancialAccountSnapshot> ToStrategyAccount(ExecutionAccountDetailSnapshot account)
    {
        var snapshot = new FinancialAccountSnapshot(account.AccountId, account.DisplayName,
            account.Kind == AccountKind.Bank ? FinancialAccountKind.Bank : FinancialAccountKind.Brokerage,
            Gateway.BrokerName, account.Cash, -account.MarginBalance,
            account.AccountingLongMarketValue ?? throw new InvalidOperationException("Native long carrying market value is unavailable."),
            account.AccountingShortMarketValue ?? throw new InvalidOperationException("Native short carrying market value is unavailable."),
            RequireEquity(account), ToStrategyPositions(account.Positions),
            // The native account reports its margin type; buying power above cash is not margin evidence.
            new FinancialAccountRules(AllowMargin: account.MarginType != Meridian.Execution.Margin.MarginAccountType.Cash,
                AllowShortSelling: account.Positions.Any(static position => position.ExactQuantity < 0m)))
        { FunctionalCurrency = account.FunctionalCurrency };
        return new Dictionary<string, FinancialAccountSnapshot>(StringComparer.OrdinalIgnoreCase) { [account.AccountId] = snapshot };
    }

    private sealed class ScopedPortfolioView(LiveStrategyExecutionContext context) : IPortfolioState
    {
        public decimal Cash => context.Cash;
        public decimal PortfolioValue => context.PortfolioValue;
        public decimal UnrealisedPnl => context.ReadScopedAccountSnapshot().UnrealisedPnl;
        public decimal RealisedPnl => context.ReadScopedAccountSnapshot().RealisedPnl;
        public decimal BuyingPower => context.ReadScopedAccountSnapshot().BuyingPower;
        public IReadOnlyDictionary<string, Meridian.Execution.Sdk.IPosition> Positions => context.ReadScopedAccountSnapshot().Positions
            .ToDictionary(static position => position.Symbol, static position => (Meridian.Execution.Sdk.IPosition)position,
                StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Marks the market event a strategy callback is about to handle, so orders it places in
    /// <paramref name="symbol"/> retain that event's price and time. A trade gives its price, a
    /// bar its close, and a quote its midpoint only when both sides are positive and uncrossed.
    /// Any other payload gives nothing.
    /// </summary>
    internal void BeginMarketEvent(string symbol, DateTimeOffset timestamp, Meridian.Contracts.Domain.Events.MarketEventPayload payload)
    {
        (decimal Price, string Source)? observed = payload switch
        {
            Meridian.Contracts.Domain.Models.Trade { Price: > 0m } trade => (trade.Price, Meridian.Execution.Sdk.OrderDecisionReferenceSources.Trade),
            Meridian.Contracts.Domain.Models.HistoricalBar { Close: > 0m } bar => (bar.Close, Meridian.Execution.Sdk.OrderDecisionReferenceSources.BarClose),
            Meridian.Contracts.Domain.Models.BboQuotePayload { BidPrice: > 0m } quote when quote.AskPrice >= quote.BidPrice
                => ((quote.BidPrice + quote.AskPrice) / 2m, Meridian.Execution.Sdk.OrderDecisionReferenceSources.QuoteMidpoint),
            _ => null
        };
        lock (_orderLock)
        {
            _eventInHand = observed is { } value ? (symbol, new(value.Price, timestamp, value.Source)) : null;
        }
    }

    /// <summary>Ends the event marked by <see cref="BeginMarketEvent"/>; later orders retain no decision price.</summary>
    internal void EndMarketEvent()
    {
        lock (_orderLock)
        {
            _eventInHand = null;
        }
    }

    /// <summary>
    /// Returns, once, the event price and time retained when the strategy placed
    /// <paramref name="orderId"/>; null when it was not placed while handling a priced event in its own symbol.
    /// </summary>
    internal Meridian.Execution.Sdk.OrderMarketReference? TakeDecisionReference(Guid orderId)
    {
        lock (_orderLock)
        {
            return _decisionReferences.Remove(orderId, out var reference) ? reference : null;
        }
    }

    /// <summary>Returns and clears the orders queued by strategy callbacks since the last drain.</summary>
    internal IReadOnlyList<Order> DrainPendingOrders()
    {
        lock (_orderLock)
        {
            if (_pendingOrders.Count == 0)
            {
                return [];
            }

            var drained = _pendingOrders.ToArray();
            _pendingOrders.Clear();
            return drained;
        }
    }

    /// <summary>
    /// Returns and clears the orders cancelled before they were ever submitted. These are terminal
    /// on the spot: no gateway ever saw them, so no execution report will report their end.
    /// </summary>
    internal IReadOnlyList<Guid> DrainLocallyCancelledOrders()
    {
        lock (_orderLock)
        {
            if (_locallyCancelledOrders.Count == 0)
            {
                return [];
            }

            var drained = _locallyCancelledOrders.ToArray();
            _locallyCancelledOrders.Clear();
            return drained;
        }
    }

    /// <summary>Returns and clears the cancellation requests queued since the last drain.</summary>
    internal IReadOnlyList<Guid> DrainPendingCancellations()
    {
        lock (_orderLock)
        {
            if (_pendingCancellations.Count == 0)
            {
                return [];
            }

            var drained = _pendingCancellations.ToArray();
            _pendingCancellations.Clear();
            return drained;
        }
    }

    private Guid Enqueue(Order order)
    {
        if (order.Quantity == 0)
        {
            throw new ArgumentException("Order quantity cannot be zero.", nameof(order));
        }

        lock (_orderLock)
        {
            _pendingOrders.Add(order);
            // Only the event being handled is evidence of what the strategy was acting on. An
            // order in another symbol, or one placed outside a market event, retains nothing:
            // an older price from the feed cache would be a guess about the decision.
            if (_eventInHand is { } inHand && string.Equals(inHand.Symbol, order.Symbol, StringComparison.OrdinalIgnoreCase))
                _decisionReferences[order.OrderId] = inHand.Reference;
            if (CurrentDecision() is { } decision)
                _orderDecisions[order.OrderId] = decision;
        }

        return order.OrderId;
    }
}
