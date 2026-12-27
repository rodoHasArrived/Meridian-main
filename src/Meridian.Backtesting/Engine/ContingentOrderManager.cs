using Meridian.FSharp.Trading;

namespace Meridian.Backtesting.Engine;

internal static class ContingentOrderManager
{
    public static IReadOnlyList<Order> CreateContingentOrders(Order parentOrder, FillEvent fill)
    {
        var exits = SimulatedOrderRules.PlanExits(parentOrder.ParentOrderId.HasValue, fill.FilledQuantity,
            parentOrder.TakeProfitPrice, parentOrder.StopLossPrice);
        if (exits.Quantity == 0)
            return [];

        var ocoGroupId = exits.IsPair ? Guid.NewGuid() : (Guid?)null;

        var orders = new List<Order>(capacity: 2);

        if (exits.TakeProfit is { } takeProfitPrice)
        {
            orders.Add(new Order(
                Guid.NewGuid(),
                parentOrder.Symbol,
                OrderType.Limit,
                exits.Quantity,
                takeProfitPrice,
                null,
                fill.FilledAt,
                TimeInForce: TimeInForce.GoodTilCancelled,
                ExecutionModel: parentOrder.ExecutionModel,
                AllowPartialFills: parentOrder.AllowPartialFills,
                ProviderParameters: parentOrder.ProviderParameters,
                AccountId: fill.AccountId ?? parentOrder.AccountId,
                ParentOrderId: parentOrder.OrderId,
                OcoGroupId: ocoGroupId));
        }

        if (exits.StopLoss is { } stopLossPrice)
        {
            orders.Add(new Order(
                Guid.NewGuid(),
                parentOrder.Symbol,
                OrderType.StopMarket,
                exits.Quantity,
                null,
                stopLossPrice,
                fill.FilledAt,
                TimeInForce: TimeInForce.GoodTilCancelled,
                ExecutionModel: parentOrder.ExecutionModel,
                AllowPartialFills: parentOrder.AllowPartialFills,
                ProviderParameters: parentOrder.ProviderParameters,
                AccountId: fill.AccountId ?? parentOrder.AccountId,
                ParentOrderId: parentOrder.OrderId,
                OcoGroupId: ocoGroupId));
        }

        return orders;
    }

    /// <summary>
    /// Adjusts the outstanding quantity of any OCO sibling of <paramref name="filledOrder"/> after
    /// a (partial) fill. When one leg of an OCO pair executes, the other leg's remaining quantity is
    /// reduced by the same absolute number of shares that were filled. If the sibling's remaining
    /// quantity reaches zero, it is cancelled immediately.
    ///
    /// <para>
    /// Reduction semantics: the sibling is reduced proportionally to the fill size rather than
    /// cancelled outright on any partial fill. This allows OCO orders that are themselves partially
    /// filled (e.g. from an <see cref="ExecutionModel.OrderBook"/> fill model) to wind down
    /// gracefully. A sibling with <c>RemainingQuantity == 0</c> after the reduction is set to
    /// <see cref="OrderStatus.Cancelled"/>.
    /// </para>
    /// </summary>
    public static void ReconcileOcoSiblings(List<Order> pendingOrders, Order filledOrder, FillEvent fill)
    {
        if (filledOrder.OcoGroupId is not { } ocoGroupId)
            return;

        for (var i = 0; i < pendingOrders.Count; i++)
        {
            var sibling = pendingOrders[i];
            var change = SimulatedOrderRules.ReconcileSibling(filledOrder.OrderId, ocoGroupId, fill.FilledQuantity,
                sibling.OrderId, sibling.OcoGroupId, sibling.Quantity, sibling.FilledQuantity);
            if (change.IsCancel)
                pendingOrders[i] = sibling with { Status = OrderStatus.Cancelled };
            else if (change.IsResize)
                pendingOrders[i] = sibling with { Quantity = change.TotalQuantity };
        }
    }
}
