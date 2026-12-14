using System.Collections.Frozen;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using PaperExecutionGateway = Meridian.Execution.PaperTradingGateway;

namespace Meridian.Execution.Adapters;

/// <summary>
/// Read-only view that exposes health, capabilities and validation from the same
/// <see cref="IExecutionGateway"/> instance owned by the OMS. <see cref="IOrderGateway"/> has no
/// submit or cancel member, so there is only one authoritative order state and one risk-gated path.
/// </summary>
/// <remarks>
/// The view never reads <see cref="IExecutionGateway.StreamExecutionReportsAsync"/>: the OMS is
/// that stream's only consumer, and a gateway such as the paper simulator hands each report to
/// exactly one reader. A second reader would take resting-order fills away from the OMS, leaving
/// its order state and portfolio unapplied. Order-state transitions are observed through
/// <see cref="OrderManagementSystem.SubscribeOrderStateChanges"/>.
/// </remarks>
public sealed class OmsGovernedExecutionOrderGateway : IOrderGateway
{
    private readonly IExecutionGateway _inner;

    /// <param name="inner">The OMS's execution gateway.</param>
    public OmsGovernedExecutionOrderGateway(IExecutionGateway inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public string BrokerName => _inner.GatewayId;

    /// <summary>The mode the routed gateway states; a gateway that states none is read as paper.</summary>
    public ExecutionMode Mode => _inner is IExecutionGatewayModeProvider
    {
        ExecutionMode: ExecutionMode.Live or ExecutionMode.Simulation
    } modeProvider
        ? modeProvider.ExecutionMode
        : ExecutionMode.Paper;

    public OrderGatewayCapabilities Capabilities =>
        _inner is PaperExecutionGateway paper ? paper.Capabilities : FallbackCapabilities;

    private static OrderGatewayCapabilities FallbackCapabilities { get; } = new(
        Enum.GetValues<OrderType>().ToFrozenSet(),
        Enum.GetValues<TimeInForce>().ToFrozenSet(),
        Enum.GetValues<ExecutionMode>().ToFrozenSet(),
        SupportsOrderModification: true,
        SupportsPartialFills: true);

    public Task<OrderValidationResult> ValidateOrderAsync(OrderRequest request, CancellationToken ct = default)
    {
        if (_inner is PaperExecutionGateway paper)
            return paper.ValidateOrderAsync(request, ct);

        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (request.Quantity <= 0m)
        {
            return Task.FromResult(new OrderValidationResult(false, "Order quantity must be positive."));
        }

        if (request.Type is OrderType.Limit or OrderType.StopLimit && request.LimitPrice is not > 0m)
        {
            return Task.FromResult(new OrderValidationResult(false, "Limit-style orders require a positive limit price."));
        }

        return Task.FromResult(new OrderValidationResult(true));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
