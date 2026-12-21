using Meridian.Backtesting.Sdk;
using Meridian.FSharp.Trading;

namespace Meridian.Backtesting.FillModels;

/// <summary>
/// Applies simulation lifecycle decisions to SDK records. An immediate order spends its one
/// attempt on the first executable observation. An untriggered stop has no attempt yet.
/// </summary>
internal static class BarTimeInForce
{
    private static FillDuration Duration(Order order) => order.TimeInForce switch
    {
        TimeInForce.ImmediateOrCancel => FillDuration.ImmediateOrCancel,
        TimeInForce.FillOrKill => FillDuration.FillOrKill,
        _ => FillDuration.Resting
    };

    public static bool AllowsPartialFill(Order order) =>
        Duration(order).AllowsPartialFill(order.AllowPartialFills);

    public static OrderFillResult NoFillThisBar(Order order, TriggerDecision trigger) =>
        AfterAttempt(order, trigger, [], 0L, order.CommissionCharged, order.FilledNotional);

    public static OrderFillResult AfterAttempt(
        Order order,
        TriggerDecision trigger,
        IReadOnlyList<FillEvent> fills,
        long executed,
        decimal commissionCharged,
        decimal filledNotional)
    {
        var outcome = SimulatedOrderRules.AfterAttempt(Duration(order), order.RemainingQuantity,
            executed, attempted: !trigger.Action.IsResting, endedByModel: false);
        // A resting order with no new trigger has no state to copy.
        if (outcome.IsUnchanged && !trigger.NewlyTriggered)
            return new OrderFillResult(order, fills, RemoveOrder: false);

        var updated = order with
        {
            FilledQuantity = order.FilledQuantity + executed,
            CommissionCharged = commissionCharged,
            FilledNotional = filledNotional,
            Status = Status(order, outcome),
            IsTriggered = trigger.IsTriggered
        };
        return new OrderFillResult(updated, fills, outcome.RemoveOrder, trigger.NewlyTriggered);
    }

    // The account can refuse some or all of a model's proposals. Keep its accepted economics
    // only, while preserving trigger activation and the model's decision to end an order.
    public static Order? RemainingOrder(Order order, Order accepted, OrderFillResult proposal)
    {
        var executed = accepted.FilledQuantity - order.FilledQuantity;
        var outcome = SimulatedOrderRules.AfterAttempt(Duration(order), order.RemainingQuantity,
            executed, attempted: proposal.Fills.Count > 0,
            endedByModel: proposal.RemoveOrder && proposal.UpdatedOrder.HasEndedUnfilled());

        if (outcome.RemoveOrder)
            return null;
        if (outcome.IsUnchanged)
            return proposal.WasTriggered ? order with { IsTriggered = true } : order;

        return accepted with
        {
            Status = Status(order, outcome),
            IsTriggered = proposal.UpdatedOrder.IsTriggered
        };
    }

    private static OrderStatus Status(Order order, AttemptOutcome outcome) =>
        outcome.IsFilled ? OrderStatus.Filled :
        outcome.IsCancelled ? OrderStatus.Cancelled :
        outcome.IsPartiallyFilled ? OrderStatus.PartiallyFilled : order.Status;
}
