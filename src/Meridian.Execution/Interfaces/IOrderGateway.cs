using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using GatewayExecutionMode = Meridian.Execution.Models.ExecutionMode;

namespace Meridian.Execution.Interfaces;

/// <summary>
/// Read-only, broker-agnostic view of the execution gateway the OMS routes through: its name,
/// mode, capabilities, order pre-flight validation and order-status updates.
/// </summary>
/// <remarks>
/// This contract deliberately has no submit, cancel or modify member. Orders are placed and
/// cancelled only through <see cref="IOrderManager"/>, which runs the pre-trade gate stack and owns
/// the authoritative order state, so resolving <see cref="IOrderGateway"/> cannot bypass it.
/// </remarks>
public interface IOrderGateway : IAsyncDisposable
{
    /// <summary>Human-readable name of the broker or simulator (e.g., "Paper", "Alpaca").</summary>
    string BrokerName { get; }

    /// <summary>Indicates whether this gateway routes paper or live orders.</summary>
    GatewayExecutionMode Mode { get; }

    /// <summary>
    /// Provider-independent capability matrix for this gateway. Provider-specific
    /// nuances can be exposed via metadata without leaking provider types.
    /// </summary>
    OrderGatewayCapabilities Capabilities { get; }

    /// <summary>
    /// Validates a request against provider-independent constraints and any provider-specific
    /// implementation rules published through <see cref="OrderGatewayCapabilities"/>.
    /// </summary>
    Task<OrderValidationResult> ValidateOrderAsync(OrderRequest request, CancellationToken ct = default);

    /// <summary>
    /// Streams all order lifecycle events (fills, partial fills, cancellations, rejections)
    /// for this session. Callers should consume this stream on a dedicated background task.
    /// </summary>
    IAsyncEnumerable<OrderStatusUpdate> StreamOrderUpdatesAsync(CancellationToken ct = default);
}
