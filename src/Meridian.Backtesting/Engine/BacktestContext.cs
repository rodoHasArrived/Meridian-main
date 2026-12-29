using Meridian.Backtesting.Portfolio;

namespace Meridian.Backtesting.Engine;

/// <summary>
/// Mutable context object passed into every strategy callback during replay.
/// Wraps <see cref="SimulatedPortfolio"/> and collects submitted orders.
/// </summary>
internal sealed class BacktestContext(
    SimulatedPortfolio portfolio,
    IReadOnlySet<string> universe,
    BacktestLedger ledger,
    string defaultBrokerageAccountId) : IBacktestContext
{
    private readonly List<Order> _pendingOrders = [];
    private readonly HashSet<Guid> _cancelledOrderIds = [];
    private readonly HashSet<Guid> _cancelledParentOrderIds = [];

    public IReadOnlySet<string> Universe => universe;
    public DateTimeOffset CurrentTime { get; internal set; }
    public DateOnly CurrentDate { get; internal set; }
    public bool IsWarmingUp { get; internal set; }
    public Random Random { get; internal set; } = new(BacktestDefaults.RandomSeed);
    public decimal Cash => portfolio.Cash;
    public decimal PortfolioValue => portfolio.ComputeCurrentEquity();
    public IReadOnlyDictionary<string, Position> Positions => portfolio.GetCurrentPositions();
    public IReadOnlyDictionary<string, FinancialAccountSnapshot> Accounts => portfolio.GetAccountSnapshots();
    public IReadOnlyLedger Ledger => ledger;

    // A withdrawn midpoint is no longer usable by the strategy. The last observed
    // valuation remains part of the accounting history until it can be repriced.
    private readonly HashSet<string> _unavailable = new(StringComparer.OrdinalIgnoreCase);
    internal void MarkUnavailable(string symbol) => _unavailable.Add(symbol);
    internal void MarkAvailable(string symbol) => _unavailable.Remove(symbol);

    public decimal? GetLastPrice(string symbol) =>
        !_unavailable.Contains(symbol) && portfolio.LastPrices.TryGetValue(symbol, out var p) ? p : null;

    public Guid PlaceOrder(OrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Symbol);
        if (request.Quantity == 0)
            throw new ArgumentOutOfRangeException(nameof(request.Quantity), "Quantity cannot be zero.");

        if ((request.Type is OrderType.Limit or OrderType.StopLimit) && (!request.LimitPrice.HasValue || request.LimitPrice <= 0))
            throw new ArgumentOutOfRangeException(nameof(request.LimitPrice), "Limit price must be greater than zero.");

        if ((request.Type is OrderType.StopMarket or OrderType.StopLimit) && (!request.StopPrice.HasValue || request.StopPrice <= 0))
            throw new ArgumentOutOfRangeException(nameof(request.StopPrice), "Stop price must be greater than zero.");

        if (request.TakeProfitPrice.HasValue && request.TakeProfitPrice <= 0)
            throw new ArgumentOutOfRangeException(nameof(request.TakeProfitPrice), "Take-profit price must be greater than zero.");

        if (request.StopLossPrice.HasValue && request.StopLossPrice <= 0)
            throw new ArgumentOutOfRangeException(nameof(request.StopLossPrice), "Stop-loss price must be greater than zero.");

        var accountId = string.IsNullOrWhiteSpace(request.AccountId)
            ? defaultBrokerageAccountId
            : request.AccountId.Trim();

        var order = new Order(
            Guid.NewGuid(),
            request.Symbol,
            request.Type,
            request.Quantity,
            request.LimitPrice,
            request.StopPrice,
            CurrentTime,
            request.TimeInForce,
            request.ExecutionModel,
            request.AllowPartialFills,
            request.ProviderParameters,
            accountId,
            TakeProfitPrice: request.TakeProfitPrice,
            StopLossPrice: request.StopLossPrice)
        {
            TargetLotId = request.TargetLotId,
            DecisionPrice = GetLastPrice(request.Symbol)
        };

        _pendingOrders.Add(order);
        return order.OrderId;
    }

    public Guid PlaceBracketOrder(BracketOrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return PlaceOrder(new OrderRequest(
            request.Symbol,
            request.Quantity,
            request.EntryType,
            request.LimitPrice,
            request.StopPrice,
            request.TakeProfitPrice,
            request.StopLossPrice,
            request.TimeInForce,
            request.ExecutionModel,
            request.AllowPartialFills,
            request.ProviderParameters,
            request.AccountId));
    }

    public Guid PlaceMarketOrder(string symbol, long quantity)
        => PlaceOrder(new OrderRequest(symbol, quantity, OrderType.Market));

    public Guid PlaceMarketOrder(string symbol, long quantity, string accountId)
        => PlaceOrder(new OrderRequest(symbol, quantity, OrderType.Market, AccountId: accountId));

    public Guid PlaceLimitOrder(string symbol, long quantity, decimal limitPrice)
        => PlaceOrder(new OrderRequest(symbol, quantity, OrderType.Limit, LimitPrice: limitPrice));

    public Guid PlaceLimitOrder(string symbol, long quantity, decimal limitPrice, string accountId)
        => PlaceOrder(new OrderRequest(symbol, quantity, OrderType.Limit, LimitPrice: limitPrice, AccountId: accountId));

    public Guid PlaceStopMarketOrder(string symbol, long quantity, decimal stopPrice)
        => PlaceOrder(new OrderRequest(symbol, quantity, OrderType.StopMarket, StopPrice: stopPrice));

    public Guid PlaceStopMarketOrder(string symbol, long quantity, decimal stopPrice, string accountId)
        => PlaceOrder(new OrderRequest(symbol, quantity, OrderType.StopMarket, StopPrice: stopPrice, AccountId: accountId));

    public Guid PlaceStopLimitOrder(string symbol, long quantity, decimal stopPrice, decimal limitPrice)
    {
        return PlaceOrder(new OrderRequest(
            symbol,
            quantity,
            OrderType.StopLimit,
            LimitPrice: limitPrice,
            StopPrice: stopPrice));
    }

    public Guid PlaceStopLimitOrder(string symbol, long quantity, decimal stopPrice, decimal limitPrice, string accountId)
    {
        return PlaceOrder(new OrderRequest(
            symbol,
            quantity,
            OrderType.StopLimit,
            LimitPrice: limitPrice,
            StopPrice: stopPrice,
            AccountId: accountId));
    }

    public void CancelOrder(Guid orderId)
    {
        // An order not yet handed to the engine is simply dropped; one already working is
        // remembered so the engine stops working it before its next fill attempt.
        if (_pendingOrders.RemoveAll(o => o.OrderId == orderId) == 0)
            _cancelledOrderIds.Add(orderId);
    }

    public void CancelContingentOrders(Guid parentOrderId)
    {
        _pendingOrders.RemoveAll(o => o.ParentOrderId == parentOrderId);
        _cancelledParentOrderIds.Add(parentOrderId);
    }

    /// <summary>
    /// Removes from the engine's working orders everything the strategy cancelled since the
    /// last call, so a cancelled order cannot fill on a later event, and returns what was removed.
    /// </summary>
    internal IReadOnlyList<Order> ApplyCancellations(List<Order> workingOrders)
    {
        if (_cancelledOrderIds.Count == 0 && _cancelledParentOrderIds.Count == 0)
            return [];

        var cancelled = workingOrders
            .Where(o => _cancelledOrderIds.Contains(o.OrderId)
                || (o.ParentOrderId is { } parent && _cancelledParentOrderIds.Contains(parent)))
            .ToArray();
        _cancelledOrderIds.Clear();
        _cancelledParentOrderIds.Clear();
        if (cancelled.Length > 0)
            workingOrders.RemoveAll(o => cancelled.Contains(o));
        return cancelled;
    }

    internal IReadOnlyList<Order> DrainPendingOrders()
    {
        var orders = _pendingOrders.ToList();
        _pendingOrders.Clear();
        return orders;
    }
}
