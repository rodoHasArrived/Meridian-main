using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.FSharp.Trading;

namespace Meridian.Backtesting.FillModels;

/// <summary>Maps SDK orders and market observations to the pure F# fill rules.</summary>
internal static class OrderFillRules
{
    private static FillOrderKind Kind(OrderType type) => type switch
    {
        OrderType.Market => FillOrderKind.Market,
        OrderType.Limit => FillOrderKind.Limit,
        OrderType.StopMarket => FillOrderKind.StopMarket,
        OrderType.StopLimit => FillOrderKind.StopLimit,
        _ => FillOrderKind.Unsupported
    };

    internal static TriggerDecision EvaluateBook(Order order, LOBSnapshot book)
    {
        var isBuy = order.Quantity > 0;
        decimal? bestPrice = null;
        if (!order.IsTriggered && order.StopPrice.HasValue)
        {
            if (isBuy && book.Asks.Count > 0)
                bestPrice = book.Asks.Min(static level => level.Price);
            else if (!isBuy && book.Bids.Count > 0)
                bestPrice = book.Bids.Max(static level => level.Price);
        }

        return EvaluateBook(order, bestPrice);
    }

    internal static TriggerDecision EvaluateBook(Order order, decimal? bestPrice) =>
        FillRules.ResolveTrigger(Kind(order.Type), order.Quantity > 0, order.IsTriggered, order.StopPrice, bestPrice);

    /// <remarks>
    /// <c>SlippageBasisPoints</c> is the rate charged to an order that executes at the market, before
    /// tick rounding and market impact. It is null for an order that rests or executes at its limit,
    /// which is charged none.
    /// </remarks>
    internal static (TriggerDecision Trigger, decimal? Price, PriceConstraint Bound, decimal? SlippageBasisPoints) EvaluateBar(
        Order order, HistoricalBar bar, FillConservatism conservatism, decimal slippageBasisPoints,
        decimal volatilityMultiplier = 0m)
    {
        var isBuy = order.Quantity > 0;
        var conservative = conservatism == FillConservatism.Conservative;
        var (trigger, price) = FillRules.EvaluateBar(Kind(order.Type), isBuy, order.IsTriggered,
            conservative, order.StopPrice, order.LimitPrice, bar.Open, bar.High, bar.Low, bar.Close);
        decimal? charged = null;
        if (trigger.Action.IsMarket && price is { } raw)
        {
            if (slippageBasisPoints != 0m)
            {
                price = FillPricing.ApplySlippage(isBuy, raw, slippageBasisPoints, bar.High, bar.Low,
                    volatilityMultiplier).ExecutablePrice;
            }

            // An accepted price means the same rate was already computed without overflow.
            if (price is not null)
                charged = FillPricing.SlippageRate(raw, slippageBasisPoints, bar.High, bar.Low, volatilityMultiplier);
        }

        var bound = conservative && trigger.NewlyTriggered && order.Type == OrderType.StopMarket
            ? PriceConstraint.NewStop(order.StopPrice.GetValueOrDefault())
            : LimitOrMarket(order, trigger);
        return (trigger, price, bound, charged);
    }

    internal static PriceConstraint LimitOrMarket(Order order, TriggerDecision trigger) =>
        trigger.Action.IsLimit ? PriceConstraint.NewLimit(order.LimitPrice.GetValueOrDefault()) : PriceConstraint.Market;

    internal static decimal TickAt(string symbol, IReadOnlyDictionary<string, decimal>? tickSizes,
        ReplayTickHistory? history, DateTimeOffset at) =>
        history is null ? tickSizes?.GetValueOrDefault(symbol) ?? 0m : history.TickAt(symbol, at);
}
