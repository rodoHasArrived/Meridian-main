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
    /// (<c>done_for_day</c>, <c>stopped</c>, <c>suspended</c>, <c>calculated</c>) map to Accepted in
    /// the broker open-order listing: they remain cancellable working orders. Execution reports use
    /// <see cref="MapAlpacaReportStatus"/>, which keeps their earlier reading.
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

    /// <summary>
    /// The status an <see cref="Meridian.Execution.Sdk.ExecutionReport"/> built from an Alpaca order
    /// carries. It is the reading these reports had before the explicit mapping above:
    /// <c>accepted_for_bidding</c>, <c>done_for_day</c>, <c>stopped</c>, <c>suspended</c> and
    /// <c>calculated</c> stay PendingNew. The trade-update store hashes the whole normalized report
    /// (<c>AlpacaTradeUpdateStateCodec.ComputeContentHash</c>) and refuses a redelivered event whose
    /// hash changed, so a different status here would make every such order saved by an earlier
    /// version fail reconciliation on each reconnect. Both readings are working states, so the OMS
    /// treats them alike. Only the broker open-order listing uses <see cref="MapAlpacaStatus"/>.
    /// </summary>
    private static OrderStatus MapAlpacaReportStatus(string? status) => status switch
    {
        "accepted_for_bidding" or "done_for_day" or "stopped" or "suspended" or "calculated" => OrderStatus.PendingNew,
        _ => MapAlpacaStatus(status)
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
