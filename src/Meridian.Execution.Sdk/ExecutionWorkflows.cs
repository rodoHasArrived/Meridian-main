namespace Meridian.Execution.Sdk;

public enum OrderSessionIntent { RegularOnly, QueueNextSession, ExtendedHours }

public sealed record OrderCheck(string Code, string Status, string Message)
{
    /// <summary>
    /// The market is open overnight and the order is eligible for it. Whether the broker accepts
    /// overnight orders is a separate question, answered by
    /// <see cref="BrokerageCapabilities.SupportsOvernightTrading"/>.
    /// </summary>
    public const string OvernightSession = "OVERNIGHT_SESSION_CHECKED";

    /// <summary>
    /// The late session after an early close is open and the order is eligible for it. Whether the
    /// broker trades in it is answered by <see cref="BrokerageCapabilities.SupportsEarlyCloseLateSession"/>.
    /// </summary>
    public const string EarlyCloseLateSession = "EARLY_CLOSE_LATE_SESSION_CHECKED";
}
public sealed record OrderMarketReference(decimal Price, DateTimeOffset ObservedAt, string Source);
public sealed record OrderPreviewResult(
    OrderRequest Request, string Fingerprint, DateTimeOffset EvaluatedAt, DateTimeOffset ExpiresAt,
    bool CanSubmit, bool RequiresApproval, decimal? EstimatedNotional, decimal? EstimatedFees,
    OrderMarketReference? Reference, IReadOnlyList<OrderCheck> Checks)
{
    /// <summary>Exact, read-only evidence for this ticket. A missing holding quantity does not mean flat.</summary>
    public OrderImpact? Impact { get; init; }
}

/// <summary>
/// Signed position quantities describe a complete fill. Estimated notional is unsigned and excludes
/// costs. Decimal strings use invariant notation. Revision compares evidence and grants no authority.
/// </summary>
public sealed record OrderImpact(
    Guid? FundAccountId, string Symbol, Guid? SecurityId, string Side, string OrderType, string ExecutionMode,
    string Quantity, string? CurrentQuantity, string? ProjectedQuantity, string? Price, string? PriceBasis,
    DateTimeOffset? ObservedAt, string? Currency, string? Unit, string? ContractMultiplier,
    string? EstimatedNotional, string? UnavailableReason, string Revision);

public interface IOrderPreviewService
{
    Task<OrderPreviewResult> PreviewAsync(OrderRequest request, CancellationToken ct = default);
}

public interface IOrderSessionPolicy
{
    Task<OrderCheck> EvaluateAsync(OrderRequest request, CancellationToken ct = default);
}

/// <summary>Fresh executable-side prices; absence is never represented as zero.</summary>
public interface IOrderMarketReferenceSource
{
    OrderMarketReference? GetReference(string symbol, OrderSide side);
}

public interface IOrderInstrumentCoverageSource
{
    Task<bool> IsUsdEquityAsync(OrderRequest request, CancellationToken ct = default);

    /// <summary>Only an authoritative identity may link a reviewed ticket to an existing holding.</summary>
    Task<Guid?> ResolveUsdEquityIdAsync(OrderRequest request, CancellationToken ct = default) =>
        Task.FromResult<Guid?>(null);
}

/// <summary>Broker observations for the currently bound account. Available units exclude working sells.</summary>
public sealed record OrderAccountPermissions(DateTimeOffset AsOf, bool IsFresh, bool? TradingBlocked,
    bool? ShortingEnabled, int? OptionsApprovedLevel, decimal? AvailableUnits);

public interface IOrderAccountPermissionSource
{
    /// <summary>Requires an explicit fund-to-external account binding for this connected gateway.</summary>
    Meridian.Execution.Services.AccountPermissionOverrideScope? GetOverrideScope(Guid fundAccountId, IExecutionGateway gateway) => null;

    OrderAccountPermissions? GetPermissions(Guid fundAccountId, string symbol, string? excludingOrderId = null);
}
