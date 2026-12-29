namespace Meridian.Execution.Sdk;

/// <summary>
/// Order-status classification shared by the OMS, broker adapters and live strategy sessions, so
/// every component answers "can this order still trade?" from one definition.
/// </summary>
public static class OrderStatusFacts
{
    /// <summary>
    /// The order can no longer trade. An interrupted local paper order has lost its resting
    /// remainder. Retained ticket and broker identities still have their own replay protections.
    /// Excludes <see cref="OrderStatus.PendingCancel"/>: an order
    /// awaiting cancel confirmation is still working at the broker and its id must not be reused.
    /// </summary>
    public static bool IsTerminal(OrderStatus status) =>
        status is OrderStatus.Filled or OrderStatus.Cancelled or OrderStatus.Rejected or OrderStatus.Expired or OrderStatus.Interrupted;

    /// <summary>
    /// Pending new, accepted, partially filled or pending cancel: the order has been sent towards
    /// a venue and can still trade. This is not the complement of <see cref="IsTerminal"/>:
    /// <see cref="OrderStatus.AwaitingApproval"/> is neither, because a parked intent has not
    /// reached a gateway and so has nothing working at a broker to sweep, count or reconcile.
    /// </summary>
    public static bool IsWorking(OrderStatus status) =>
        status is OrderStatus.PendingNew or OrderStatus.Accepted or OrderStatus.PartiallyFilled or OrderStatus.PendingCancel;
}
