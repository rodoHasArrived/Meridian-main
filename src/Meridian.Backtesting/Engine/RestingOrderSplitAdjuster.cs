using Meridian.Backtesting.Sdk;

namespace Meridian.Backtesting.Engine;

/// <summary>
/// Carries resting orders across a stored split or reverse split in the default (stored-action)
/// replay mode, the way a broker adjusts good-til-cancelled orders: quantities scale by the split
/// factor and every price level divides by it.
/// </summary>
/// <remarks>
/// Before this, only canonical replay looked at pending orders on a split (and refused them), so in
/// the default mode a pre-split GTC sell stop at 190 on a 200 stock triggered on the post-split
/// 100 bar for the pre-split quantity (backtesting-001). An order whose adjusted quantity is not a
/// whole number of shares cannot be carried faithfully, so the run fails closed instead.
/// </remarks>
internal static class RestingOrderSplitAdjuster
{
    public static void Adjust(List<Order> pendingOrders, AssetEvent split)
    {
        ArgumentNullException.ThrowIfNull(pendingOrders);
        ArgumentNullException.ThrowIfNull(split);
        if (split.EventType is not (AssetEventType.Split or AssetEventType.ReverseSplit))
            return;

        var factor = split.PositionFactor;
        if (factor <= 0m || factor == 1m)
            return;

        for (var i = 0; i < pendingOrders.Count; i++)
        {
            var order = pendingOrders[i];
            if (order.IsComplete || !order.Symbol.Equals(split.Symbol, StringComparison.OrdinalIgnoreCase))
                continue;

            pendingOrders[i] = order with
            {
                Quantity = ScaleQuantity(order.Quantity, factor, order, split),
                FilledQuantity = ScaleQuantity(order.FilledQuantity, factor, order, split),
                LimitPrice = ScalePrice(order.LimitPrice, factor),
                StopPrice = ScalePrice(order.StopPrice, factor),
                TakeProfitPrice = ScalePrice(order.TakeProfitPrice, factor),
                StopLossPrice = ScalePrice(order.StopLossPrice, factor),
                DecisionPrice = ScalePrice(order.DecisionPrice, factor),
            };
        }
    }

    private static long ScaleQuantity(long quantity, decimal factor, Order order, AssetEvent split)
    {
        var scaled = quantity * factor;
        if (scaled != decimal.Truncate(scaled) || scaled > long.MaxValue || scaled < long.MinValue)
        {
            throw new NotSupportedException(
                $"Resting order {order.OrderId:D} for {order.Symbol} ({quantity} shares) cannot be carried across the " +
                $"{split.EventType} with factor {factor} on {split.EffectiveAt:yyyy-MM-dd} without a fractional share; cancel it before the ex-date.");
        }

        return (long)scaled;
    }

    private static decimal? ScalePrice(decimal? price, decimal factor) => price / factor;
}
