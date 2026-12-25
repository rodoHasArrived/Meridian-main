namespace Meridian.Execution;

/// <summary>
/// Runtime options for <see cref="OrderManagementSystem"/>.
/// </summary>
public sealed class OrderManagementSystemOptions
{
    public const string SectionKey = "Execution:OrderManagement";

    public const int DefaultMaxRetainedOrders = 5_000;
    public const int DefaultExecutionChannelCapacity = 1_000;
    public const int DefaultCancelAllMaxConcurrency = 8;
    public static readonly TimeSpan DefaultExecutionSubscriberDrainTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultCancelAllInFlightSettleTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Maximum number of order states retained in memory before completed terminal orders are trimmed.
    /// </summary>
    public int MaxRetainedOrders { get; init; } = DefaultMaxRetainedOrders;

    /// <summary>
    /// Bounded execution-report channel capacity used by portfolio and audit subscribers.
    /// </summary>
    public int ExecutionChannelCapacity { get; init; } = DefaultExecutionChannelCapacity;

    /// <summary>
    /// Maximum number of broker cancel requests issued concurrently by <see cref="IOrderManager.CancelAllAsync"/>.
    /// </summary>
    public int CancelAllMaxConcurrency { get; init; } = DefaultCancelAllMaxConcurrency;

    /// <summary>
    /// Maximum normal-shutdown window in which an authoritative execution-report subscriber may
    /// drain reports already accepted by the OMS. Any reports still buffered at the deadline are
    /// routed through that subscription's explicit recovery/failure handler.
    /// </summary>
    public TimeSpan ExecutionSubscriberDrainTimeout { get; init; } = DefaultExecutionSubscriberDrainTimeout;

    /// <summary>
    /// Maximum time <see cref="IOrderManager.CancelAllAsync"/> waits for submissions already past
    /// the operator-control gate to be acknowledged by the gateway before it snapshots the book.
    /// A submission still unacknowledged at the deadline is reported as working rather than
    /// ignored, so the window bounds the sweep's latency, not its honesty.
    /// </summary>
    public TimeSpan CancelAllInFlightSettleTimeout { get; init; } = DefaultCancelAllInFlightSettleTimeout;

    /// <summary>
    /// Requires risk, portfolio-state, and operator-control dependencies during construction.
    /// Supported production composition enables this so order routing cannot silently degrade.
    /// </summary>
    public bool RequireProductionSafetyDependencies { get; init; }

    /// <summary>Identifies the single account and workspace that own this simulator's shared book.</summary>
    public PaperOrderIntentScope? PaperIntentScope { get; init; }

    /// <summary>
    /// Opt-in aggregation of same-side strategy-run market orders on one fund account. Off by
    /// default; when off, routing is unchanged.
    /// </summary>
    public IntentNettingOptions IntentNetting { get; init; } = new();

    public int ValidatedMaxRetainedOrders => MaxRetainedOrders > 0
        ? MaxRetainedOrders
        : DefaultMaxRetainedOrders;

    public int ValidatedExecutionChannelCapacity => ExecutionChannelCapacity > 0
        ? ExecutionChannelCapacity
        : DefaultExecutionChannelCapacity;

    public int ValidatedCancelAllMaxConcurrency => CancelAllMaxConcurrency > 0
        ? CancelAllMaxConcurrency
        : DefaultCancelAllMaxConcurrency;

    public TimeSpan ValidatedCancelAllInFlightSettleTimeout =>
        CancelAllInFlightSettleTimeout > TimeSpan.Zero
        && CancelAllInFlightSettleTimeout != Timeout.InfiniteTimeSpan
            ? CancelAllInFlightSettleTimeout
            : DefaultCancelAllInFlightSettleTimeout;

    public TimeSpan ValidatedExecutionSubscriberDrainTimeout =>
        ExecutionSubscriberDrainTimeout > TimeSpan.Zero
        && ExecutionSubscriberDrainTimeout != Timeout.InfiniteTimeSpan
            ? ExecutionSubscriberDrainTimeout
            : DefaultExecutionSubscriberDrainTimeout;
}

/// <summary>
/// Options for the per-account netting window (see <c>OrderManagementSystem.IntentNetting.cs</c>).
/// Within one window, Day market orders in one symbol and side from two or more strategy runs on
/// the same fund account are routed as one combined order and its fills are allocated back to each
/// originating order in proportion to its quantity. Opposite sides are not crossed.
/// </summary>
public sealed class IntentNettingOptions
{
    public static readonly TimeSpan MinimumWindow = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan MaximumWindow = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMilliseconds(500);

    /// <summary>Enables the netting window. Default false.</summary>
    public bool Enabled { get; init; }

    /// <summary>How long the first eligible order waits for others; clamped to 250 ms – 2 s.</summary>
    public TimeSpan Window { get; init; } = DefaultWindow;

    /// <summary>
    /// The largest combined quantity routed as one order. A window whose combined quantity exceeds
    /// it routes its orders individually. Null or non-positive means no cap.
    /// </summary>
    public decimal? MaxCombinedQuantity { get; init; }

    public TimeSpan ValidatedWindow =>
        Window < MinimumWindow ? MinimumWindow : Window > MaximumWindow ? MaximumWindow : Window;
}

public sealed record PaperOrderIntentScope
{
    public string TenantId { get; init; } = "";
    public string CompanyId { get; init; } = "";
    public Guid FundAccountId { get; init; }

    public bool CanAccess(string? tenantId, string? companyId, Guid accountId) =>
        accountId != Guid.Empty && accountId == FundAccountId &&
        !string.IsNullOrWhiteSpace(TenantId) && !string.IsNullOrWhiteSpace(CompanyId) &&
        string.Equals(TenantId.Trim(), tenantId?.Trim(), StringComparison.Ordinal) &&
        string.Equals(CompanyId.Trim(), companyId?.Trim(), StringComparison.Ordinal);
}
