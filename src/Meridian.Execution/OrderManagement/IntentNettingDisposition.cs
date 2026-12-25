using Meridian.Execution.Sdk;

namespace Meridian.Execution.OrderManagement;

/// <summary>What the netting window did with one originating strategy order.</summary>
public static class IntentNettingDispositionKinds
{
    /// <summary>Routed inside one combined same-side order; its fills are allocated back in proportion to its quantity.</summary>
    public const string Aggregated = "Aggregated";

    /// <summary>Held in the window, then routed on its own (no other run joined, or the combined order was refused).</summary>
    public const string RoutedIndividually = "RoutedIndividually";

    /// <summary>Not held: the account was under the kill switch, so the order went straight to the gateway.</summary>
    public const string Bypassed = "Bypassed";

    /// <summary>Never sent to the gateway.</summary>
    public const string Refused = "Refused";
}

/// <summary>Reason codes retained with netting dispositions and refusals.</summary>
public static class IntentNettingReasonCodes
{
    public const string SingleRunWindow = "NETTING_SINGLE_RUN_WINDOW";
    public const string CombinedOrderRefused = "NETTING_COMBINED_ORDER_REFUSED";
    public const string KillSwitchBypass = "NETTING_BYPASSED_KILL_SWITCH";
    /// <summary>
    /// The kill switch tripped while the order was held and the operator controls, consulted again
    /// when the window closed, still admitted it (a close-only reduction): it was routed on its own.
    /// </summary>
    public const string KillSwitchFlush = "NETTING_FLUSHED_BY_KILL_SWITCH";
    public const string DispatchCheckRefused = "NETTING_DISPATCH_CHECK_REFUSED";

    /// <summary>The operator controls, consulted again when the window closed, refused the order; it was not sent.</summary>
    public const string ControlsClosed = "NETTING_OPERATOR_CONTROLS_REFUSED";

    /// <summary>
    /// The order-connection check, consulted last when the window closed, refused without a code of
    /// its own; the order was not sent.
    /// </summary>
    public const string ConnectionClosed = "NETTING_ORDER_CONNECTION_REFUSED";

    /// <summary>The order-connection setting could not be consulted when the window closed; the order was not sent.</summary>
    public const string ConnectionUnavailable = "NETTING_ORDER_CONNECTION_UNAVAILABLE";

    /// <summary>A cancel-all or kill-switch sweep ran while the order was held; it was not sent.</summary>
    public const string SweepRefused = "NETTING_REFUSED_BY_SWEEP";

    /// <summary>The order's owner cancelled it while it was held; it was not sent.</summary>
    public const string CancelledWhileHeld = "NETTING_CANCELLED_WHILE_HELD";

    /// <summary>The process stopped while the order was held in an open window; it was never sent and is not replayed.</summary>
    public const string WindowInterrupted = "NETTING_WINDOW_INTERRUPTED";

    public const string Shutdown = "NETTING_WINDOW_SHUTDOWN";
    public const string Withdrawn = "NETTING_INTENT_WITHDRAWN";
    public const string JournalUnavailable = "NETTING_JOURNAL_UNAVAILABLE";

    /// <summary>
    /// Retained for records written before held orders could be cancelled: a cancellation of a
    /// held order now withdraws it unsent (<see cref="CancelledWhileHeld"/>).
    /// </summary>
    public const string WindowOpen = "NETTING_WINDOW_OPEN";

    /// <summary>One run cannot cancel or amend its share of a combined order on its own.</summary>
    public const string MemberActionUnsupported = "NETTED_MEMBER_ACTION_UNSUPPORTED";
}

/// <summary>
/// The retained outcome of one strategy order that entered the netting path. Same-side
/// aggregation only: opposite-side orders are never crossed, so no quantity is transferred
/// between runs and no internal reference price is used.
/// </summary>
public sealed record IntentNettingDisposition
{
    public required string WindowId { get; init; }
    public required string OrderId { get; init; }
    public required string RunId { get; init; }
    public required Guid FundAccountId { get; init; }
    public required string Symbol { get; init; }
    public required OrderSide Side { get; init; }
    public required decimal RequestedQuantity { get; init; }

    /// <summary>One of <see cref="IntentNettingDispositionKinds"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>The client order id of the combined order, for an aggregated order.</summary>
    public string? CombinedOrderId { get; init; }

    /// <summary>Total quantity of the combined order, for an aggregated order.</summary>
    public decimal? CombinedQuantity { get; init; }

    /// <summary>This order's share of what was routed: its requested quantity, or zero when refused.</summary>
    public decimal RoutedQuantity { get; init; }

    public string? ReasonCode { get; init; }
    public string? Reason { get; init; }
    public required DateTimeOffset DecidedAtUtc { get; init; }
}
