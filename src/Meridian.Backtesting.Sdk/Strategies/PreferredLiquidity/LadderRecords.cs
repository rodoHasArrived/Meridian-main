namespace Meridian.Backtesting.Sdk.Strategies.PreferredLiquidity;

/// <summary>What a <see cref="LadderDecision"/> records.</summary>
public enum LadderAction
{
    CoreBuyPlaced,
    CoreBuyRefused,
    RungPlaced,
    RungRefused,
    RungRepriced,
    RungFilled,
    ExitPlaced,
    ExitBlocked,
    ExitFilled,
    Paused,
    Resumed,
    LotAgingReview,
    LotReclassifiedToCore,
    Unavailable
}

/// <summary>
/// One decision or event of the ladder, with the inputs that explain it. Amounts include fees
/// where they are commitments or costs.
/// </summary>
/// <param name="Date">Session date the decision was made or the event happened.</param>
/// <param name="Action">What happened.</param>
/// <param name="Rung">Rung index, when the decision concerns a rung.</param>
/// <param name="LotId">Open lot concerned, when there is one.</param>
/// <param name="OrderId">Order placed, cancelled or filled, when there is one.</param>
/// <param name="Price">Limit or fill price.</param>
/// <param name="Quantity">Shares ordered or filled.</param>
/// <param name="Cash">Cash committed, spent or received.</param>
/// <param name="Reason">Short machine-readable reason.</param>
public sealed record LadderDecision(
    DateOnly Date,
    LadderAction Action,
    int? Rung,
    Guid? LotId,
    Guid? OrderId,
    decimal? Price,
    long? Quantity,
    decimal? Cash,
    string Reason);

/// <summary>A trading lot the ladder bought and may sell only through its own exit.</summary>
/// <param name="LotId">The portfolio lot this record follows.</param>
/// <param name="Rung">Rung whose buy opened the lot.</param>
/// <param name="EntryOrderId">The rung's buy order.</param>
/// <param name="EntryFillId">The fill that opened the lot.</param>
/// <param name="OpenedOn">Session date of the fill.</param>
/// <param name="Quantity">Shares still held.</param>
/// <param name="CostPerShare">Acquisition cost per share, including the entry commission.</param>
/// <param name="SessionsHeld">Weekday sessions since the lot opened.</param>
/// <param name="BarsObserved">Bars of the traded security seen since the lot opened.</param>
/// <param name="ExitOrderId">Working exit, when one is placed.</param>
public sealed record TradingLot(
    Guid LotId,
    int Rung,
    Guid EntryOrderId,
    Guid EntryFillId,
    DateOnly OpenedOn,
    long Quantity,
    decimal CostPerShare,
    int SessionsHeld,
    int BarsObserved,
    Guid? ExitOrderId);

/// <summary>
/// Where the strategy's result came from. Acquisition costs include entry commissions and
/// realized results are net of exit commissions, so commissions are shown for information and
/// are already inside the other components.
/// </summary>
public sealed record LadderAttribution(
    long CoreShares,
    decimal CoreCost,
    decimal CoreUnrealized,
    decimal TradingRealized,
    long TradingSharesOpen,
    decimal TradingCostOpen,
    decimal TradingUnrealized,
    int TradingLotsClosed,
    decimal Commissions)
{
    /// <summary>Price results of the core and trading inventory, before income.</summary>
    public decimal PriceResult => CoreUnrealized + TradingRealized + TradingUnrealized;
}
