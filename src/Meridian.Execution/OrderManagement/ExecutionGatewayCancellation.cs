using Meridian.Execution.Sdk;

namespace Meridian.Execution.OrderManagement;

/// <summary>
/// The one place that decides how a cancellation reaches a gateway, shared by the OMS cancel path
/// and the cancel-all sweep.
/// </summary>
internal static class ExecutionGatewayCancellation
{
    /// <summary>
    /// Cancels through <see cref="IExplicitOrderCancellationGateway"/> when the gateway implements
    /// it, so the gateway is told which namespace the identifier belongs to. Any other gateway
    /// receives the bare identifier value.
    /// </summary>
    internal static Task<ExecutionReport> CancelByIdentifierAsync(
        this IExecutionGateway gateway,
        OrderCancellationIdentifier identifier,
        CancellationToken ct) =>
        gateway is IExplicitOrderCancellationGateway explicitCancellationGateway
            ? explicitCancellationGateway.CancelOrderAsync(identifier, ct)
            : gateway.CancelOrderAsync(identifier.Value, ct);
}
