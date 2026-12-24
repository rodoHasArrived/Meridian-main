using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public sealed partial class AlpacaBrokerageGateway
{
    /// <summary>
    /// Maps an Alpaca order status. Every status Alpaca documents has an explicit arm, so the
    /// default arm is reached only by a status Meridian has not modelled. That arm keeps the order
    /// working (PendingNew), which is the safe reading for a kill-switch sweep and for exposure, but
    /// it is logged once per status value instead of being absorbed silently.
    /// <para>
    /// Statuses for orders that are still open at Alpaca but will not trade right now
    /// (<c>done_for_day</c>, <c>stopped</c>, <c>suspended</c>, <c>calculated</c>) map to Accepted:
    /// they remain cancellable working orders, and a cumulative fill on them reads as a partial fill.
    /// <c>replaced</c> stays PendingNew because the modification and recovery flows read the raw
    /// status and resolve the replacement chain themselves; <c>held</c> is a bracket leg waiting on
    /// its parent.
    /// </para>
    /// </summary>
    private static OrderStatus MapAlpacaStatus(string? status) => status switch
    {
        "new" => OrderStatus.Accepted,
        "accepted" => OrderStatus.Accepted,
        "accepted_for_bidding" => OrderStatus.Accepted,
        "pending_new" => OrderStatus.PendingNew,
        "held" => OrderStatus.PendingNew,
        "replaced" => OrderStatus.PendingNew,
        "pending_replace" => OrderStatus.Accepted,
        "partially_filled" => OrderStatus.PartiallyFilled,
        "filled" => OrderStatus.Filled,
        "done_for_day" => OrderStatus.Accepted,
        "stopped" => OrderStatus.Accepted,
        "suspended" => OrderStatus.Accepted,
        "calculated" => OrderStatus.Accepted,
        "pending_cancel" => OrderStatus.PendingCancel,
        "canceled" => OrderStatus.Cancelled,
        "expired" => OrderStatus.Expired,
        "rejected" => OrderStatus.Rejected,
        _ => MapUnrecognisedAlpacaStatus(status)
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> s_unrecognisedAlpacaStatuses =
        new(StringComparer.Ordinal);

    /// <summary>Statuses the mapper has had to treat as working because it does not model them.</summary>
    internal static IReadOnlyCollection<string> UnrecognisedAlpacaStatusesSeen => s_unrecognisedAlpacaStatuses.Keys.ToArray();

    private static OrderStatus MapUnrecognisedAlpacaStatus(string? status)
    {
        var key = status ?? "<null>";
        // Bounded: one entry per distinct value, and Alpaca's status vocabulary is small.
        if (s_unrecognisedAlpacaStatuses.Count < 64 && s_unrecognisedAlpacaStatuses.TryAdd(key, 0))
        {
            Meridian.Core.Logging.LoggingSetup.ForContext("AlpacaOrderStatus").Warning(
                "Alpaca reported order status {AlpacaStatus}, which Meridian does not model; the order is treated as working until a recognised status arrives",
                key);
        }

        return OrderStatus.PendingNew;
    }
}
