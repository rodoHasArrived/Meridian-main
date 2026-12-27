namespace Meridian.Backtesting.Sdk;

/// <summary>Order type classification.</summary>
public enum OrderType
{
    Market,
    Limit,
    StopMarket,
    StopLimit
}

/// <summary>Controls how long an order should remain eligible for execution.</summary>
public enum TimeInForce
{
    Day,
    GoodTilCancelled,
    ImmediateOrCancel,
    FillOrKill
}

/// <summary>
/// Provider-independent execution model selection used by the historical simulator.
/// <see cref="Auto"/> lets the engine pick the most detailed model available for the
/// current market event, while the remaining values force a specific fill approach.
/// </summary>
public enum ExecutionModel
{
    Auto,
    BarMidpoint,
    OrderBook,
    /// <summary>
    /// Uses volume-dependent market impact with partial fills and spread-aware slippage.
    /// More realistic for large orders where participation rate matters.
    /// </summary>
    MarketImpact
}

/// <summary>Lifecycle state of a simulated order.</summary>
public enum OrderStatus
{
    Pending,
    PartiallyFilled,
    Filled,
    Cancelled,
    Rejected,
    Expired
}

/// <summary>
/// Convenience request for entry orders that should automatically attach
/// take-profit and/or stop-loss exits after the entry fills.
/// </summary>
public sealed record BracketOrderRequest(
    string Symbol,
    long Quantity,
    OrderType EntryType,
    decimal? TakeProfitPrice = null,
    decimal? StopLossPrice = null,
    decimal? LimitPrice = null,
    decimal? StopPrice = null,
    TimeInForce TimeInForce = TimeInForce.Day,
    ExecutionModel ExecutionModel = ExecutionModel.Auto,
    bool AllowPartialFills = true,
    IReadOnlyDictionary<string, string>? ProviderParameters = null,
    string? AccountId = null);

/// <summary>
/// Provider-independent order request accepted by the backtest context.
/// The simulator interprets the common fields directly and preserves any
/// provider-specific extensions in <see cref="ProviderParameters"/>. Setting
/// <see cref="TakeProfitPrice"/> and/or <see cref="StopLossPrice"/> creates
/// contingent exit orders after the entry order fills.
/// </summary>
public sealed record OrderRequest(
    string Symbol,
    long Quantity,
    OrderType Type,
    decimal? LimitPrice = null,
    decimal? StopPrice = null,
    decimal? TakeProfitPrice = null,
    decimal? StopLossPrice = null,
    TimeInForce TimeInForce = TimeInForce.Day,
    ExecutionModel ExecutionModel = ExecutionModel.Auto,
    bool AllowPartialFills = true,
    IReadOnlyDictionary<string, string>? ProviderParameters = null,
    string? AccountId = null)
{
    /// <summary>
    /// For a sell that closes long inventory: the open lot this order is permitted to relieve.
    /// The simulator stamps it on every fill of the order. An account whose rules set
    /// <see cref="FinancialAccountRules.RequireNominatedLot"/> refuses a fill whose nominated lot
    /// is missing or too small instead of relieving a different lot.
    /// </summary>
    public Guid? TargetLotId { get; init; }
}

/// <summary>
/// Immutable order record submitted to the backtest context. Parent entry orders can
/// carry contingent exit prices, while generated child orders link back through
/// <see cref="ParentOrderId"/> and <see cref="OcoGroupId"/>.
/// </summary>
public sealed record Order(
    Guid OrderId,
    string Symbol,
    OrderType Type,
    long Quantity,          // positive = buy; negative = sell / short
    decimal? LimitPrice,
    decimal? StopPrice,
    DateTimeOffset SubmittedAt,
    TimeInForce TimeInForce = TimeInForce.Day,
    ExecutionModel ExecutionModel = ExecutionModel.Auto,
    bool AllowPartialFills = true,
    IReadOnlyDictionary<string, string>? ProviderParameters = null,
    string? AccountId = null,
    OrderStatus Status = OrderStatus.Pending,
    long FilledQuantity = 0,
    bool IsTriggered = false,
    decimal? TakeProfitPrice = null,
    decimal? StopLossPrice = null,
    Guid? ParentOrderId = null,
    Guid? OcoGroupId = null)
{
    /// <summary>Open lot a closing sell is permitted to relieve; see <see cref="OrderRequest.TargetLotId"/>.</summary>
    public Guid? TargetLotId { get; init; }

    /// <summary>Commission already charged on accepted fills of this order.</summary>
    public decimal CommissionCharged { get; init; }

    /// <summary>Absolute notional of accepted fills, used for cumulative commission tiers.</summary>
    public decimal FilledNotional { get; init; }

    /// <summary>
    /// The symbol's last price when the strategy placed the order: the price it was acting on
    /// (the close of the bar it reacted to). Null for engine-generated contingent exits and when no
    /// price was known yet. Fills carry it so the run's cost can be measured from the decision.
    /// </summary>
    public decimal? DecisionPrice { get; init; }

    /// <summary>Absolute quantity that still needs to be executed.</summary>
    public long RemainingQuantity => Math.Max(0L, Math.Abs(Quantity) - Math.Abs(FilledQuantity));

    /// <summary>True when the order has no remaining quantity to execute.</summary>
    public bool IsComplete => RemainingQuantity == 0;

    /// <summary>
    /// True when the order was cancelled, expired or rejected: it stopped working with quantity
    /// still open. A method rather than a property so the record's printed and serialized shape
    /// is unchanged.
    /// </summary>
    public bool HasEndedUnfilled() =>
        Status is OrderStatus.Cancelled or OrderStatus.Expired or OrderStatus.Rejected;

    /// <summary>Signed quantity still open, retaining the original side of the order.</summary>
    public long RemainingSignedQuantity => RemainingQuantity == 0 ? 0 : Math.Sign(Quantity) * RemainingQuantity;
}
