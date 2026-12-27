using Meridian.Execution.Models;
using Meridian.Execution.Sdk;

namespace Meridian.Execution.Interfaces;

/// <summary>
/// Read-only, broker-agnostic view of the execution gateway the OMS routes through: its name,
/// mode, capabilities and order pre-flight validation.
/// </summary>
/// <remarks>
/// This contract deliberately has no submit, cancel or modify member. Orders are placed and
/// cancelled only through <see cref="IOrderManager"/>, which runs the pre-trade gate stack and owns
/// the authoritative order state, so resolving <see cref="IOrderGateway"/> cannot bypass it.
/// Order state is likewise read from the OMS, never from this view: retained orders through
/// <see cref="IOrderManager"/>, and transitions as they happen through
/// <see cref="OrderManagementSystem.SubscribeOrderStateChanges"/>.
/// </remarks>
public interface IOrderGateway : IAsyncDisposable
{
    /// <summary>Human-readable name of the broker or simulator (e.g., "Paper", "Alpaca").</summary>
    string BrokerName { get; }

    /// <summary>Indicates whether this gateway routes paper or live orders.</summary>
    ExecutionMode Mode { get; }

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
}
