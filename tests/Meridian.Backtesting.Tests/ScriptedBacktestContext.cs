namespace Meridian.Backtesting.Tests;

/// <summary>
/// Minimal <see cref="IBacktestContext"/> for rule-level strategy tests: it holds cash, prices
/// and positions, and fills every pending order for a symbol in full at the price it is given,
/// so a test can isolate one strategy rule without the engine's fill models.
/// </summary>
internal sealed class ScriptedBacktestContext(decimal cash, params string[] universe) : IBacktestContext
{
    private readonly Dictionary<string, Position> _positions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, decimal> _prices = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(Guid Id, OrderRequest Request)> _pending = [];

    public List<OrderRequest> Orders { get; } = [];
    public IReadOnlySet<string> Universe { get; } = new HashSet<string>(universe, StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset CurrentTime => new(CurrentDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
    public DateOnly CurrentDate { get; set; }
    public decimal Cash { get; private set; } = cash;
    public decimal PortfolioValue => Cash + _positions.Values.Sum(p => p.Quantity * _prices[p.Symbol]);
    public IReadOnlyDictionary<string, Position> Positions => _positions;
    public IReadOnlyDictionary<string, FinancialAccountSnapshot> Accounts => throw new NotSupportedException();
    public IReadOnlyLedger Ledger => throw new NotSupportedException();

    public void SetPrice(string symbol, decimal price) => _prices[symbol] = price;

    public decimal? GetLastPrice(string symbol) => _prices.TryGetValue(symbol, out var price) ? price : null;

    public List<FillEvent> FillPending(string symbol, decimal price)
    {
        var fills = new List<FillEvent>();
        foreach (var (id, request) in _pending.Where(order => order.Request.Symbol == symbol).ToArray())
        {
            _pending.Remove((id, request));
            var held = _positions.TryGetValue(symbol, out var position) ? position.Quantity : 0L;
            _positions[symbol] = new Position(symbol, held + request.Quantity, price, 0m, 0m);
            Cash -= request.Quantity * price;
            fills.Add(new FillEvent(Guid.NewGuid(), id, symbol, request.Quantity, price, 0m, CurrentTime));
        }

        return fills;
    }

    public Guid PlaceOrder(OrderRequest request)
    {
        var id = Guid.NewGuid();
        Orders.Add(request);
        _pending.Add((id, request));
        return id;
    }

    public void CancelOrder(Guid orderId) => _pending.RemoveAll(order => order.Id == orderId);

    public Guid PlaceBracketOrder(BracketOrderRequest request) => throw new NotSupportedException();
    public Guid PlaceMarketOrder(string symbol, long quantity) => throw new NotSupportedException();
    public Guid PlaceMarketOrder(string symbol, long quantity, string accountId) => throw new NotSupportedException();
    public Guid PlaceLimitOrder(string symbol, long quantity, decimal limitPrice) => throw new NotSupportedException();
    public Guid PlaceLimitOrder(string symbol, long quantity, decimal limitPrice, string accountId) => throw new NotSupportedException();
    public Guid PlaceStopMarketOrder(string symbol, long quantity, decimal stopPrice) => throw new NotSupportedException();
    public Guid PlaceStopMarketOrder(string symbol, long quantity, decimal stopPrice, string accountId) => throw new NotSupportedException();
    public Guid PlaceStopLimitOrder(string symbol, long quantity, decimal stopPrice, decimal limitPrice) => throw new NotSupportedException();
    public Guid PlaceStopLimitOrder(string symbol, long quantity, decimal stopPrice, decimal limitPrice, string accountId) => throw new NotSupportedException();
    public void CancelContingentOrders(Guid parentOrderId) => throw new NotSupportedException();
}
