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

        return FillRules.ResolveTrigger(Kind(order.Type), isBuy, order.IsTriggered, order.StopPrice, bestPrice);
    }

    internal static (TriggerDecision Trigger, decimal? Price) EvaluateBar(
        Order order, HistoricalBar bar, FillConservatism conservatism) =>
        FillRules.EvaluateBar(Kind(order.Type), order.Quantity > 0, order.IsTriggered,
            conservatism == FillConservatism.Conservative, order.StopPrice, order.LimitPrice,
            bar.Open, bar.High, bar.Low, bar.Close);

    /// <summary>
    /// Moves <paramref name="price"/> against the order by <paramref name="slippageBasisPoints"/>:
    /// up for a buy, down for a sell.
    /// </summary>
    public static decimal ApplySlippage(decimal price, decimal slippageBasisPoints, bool isBuy)
    {
        var slip = price * (slippageBasisPoints / 10_000m);
        return isBuy ? price + slip : price - slip;
    }

    /// <summary>
    /// Rounds <paramref name="price"/> to the nearest multiple of the symbol's tick size, with
    /// exact half-ticks going to the even multiple. A symbol with no positive tick size is
    /// returned unchanged.
    /// </summary>
    public static decimal SnapToTick(decimal price, string symbol, IReadOnlyDictionary<string, decimal>? tickSizes,
        ReplayTickHistory? history, DateTimeOffset at)
    {
        var tickSize = history is null ? tickSizes?.GetValueOrDefault(symbol) ?? 0m : history.TickAt(symbol, at);
        if (tickSize <= 0m)
            return price;
        return Math.Round(price / tickSize, MidpointRounding.ToEven) * tickSize;
    }
}
