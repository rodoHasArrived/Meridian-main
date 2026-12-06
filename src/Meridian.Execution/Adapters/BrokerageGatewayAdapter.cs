using System.Runtime.CompilerServices;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using GatewayExecutionMode = Meridian.Execution.Models.ExecutionMode;
using GatewayOrderStatus = Meridian.Execution.Models.OrderStatus;
using SdkOrderStatus = Meridian.Execution.Sdk.OrderStatus;
using SdkOrderType = Meridian.Execution.Sdk.OrderType;

namespace Meridian.Execution.Adapters;

/// <summary>
/// The read-only <see cref="IOrderGateway"/> view of a live <see cref="IBrokerageGateway"/>: broker
/// name, capabilities, order pre-flight validation and the broker's execution reports mapped to
/// <see cref="OrderStatusUpdate"/>.
/// </summary>
/// <remarks>
/// The view has no submit or cancel member. Live order submission and cancellation are owned
/// exclusively by <see cref="OrderManagementSystem"/> (the OMS), which runs the pre-trade gate
/// stack (placement gate, live-order readiness, operator controls, security master, and risk
/// validation) before any order reaches a broker and tracks the resulting order state. A successful
/// <see cref="ValidateOrderAsync"/> therefore grants no submission path outside the OMS.
/// </remarks>
[ImplementsAdr("ADR-015", "Read-only IOrderGateway view of a live brokerage gateway")]
internal sealed class BrokerageGatewayAdapter : IOrderGateway
{
    private readonly IBrokerageGateway _inner;
    private readonly BrokerageConfiguration _configuration;
    private bool _disposed;

    public BrokerageGatewayAdapter(
        IBrokerageGateway inner,
        BrokerageConfiguration? configuration = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _configuration = configuration ?? new BrokerageConfiguration();
    }

    /// <inheritdoc />
    public string BrokerName => _inner.BrokerDisplayName;

    /// <inheritdoc />
    public GatewayExecutionMode Mode => GatewayExecutionMode.Live;

    /// <inheritdoc />
    public OrderGatewayCapabilities Capabilities
    {
        get
        {
            var bc = _inner.BrokerageCapabilities;
            return new OrderGatewayCapabilities(
                SupportedOrderTypes: bc.SupportedOrderTypes,
                SupportedTimeInForce: bc.SupportedTimeInForce,
                SupportedExecutionModes: new HashSet<GatewayExecutionMode> { GatewayExecutionMode.Live },
                SupportsOrderModification: bc.SupportsOrderModification,
                SupportsPartialFills: bc.SupportsPartialFills,
                ProviderExtensions: new Dictionary<string, string>(bc.Extensions, StringComparer.OrdinalIgnoreCase)
                {
                    ["supportsShortSelling"] = bc.SupportsShortSelling.ToString(),
                    ["supportsFractionalShares"] = bc.SupportsFractionalShares.ToString(),
                    ["supportsExtendedHours"] = bc.SupportsExtendedHours.ToString(),
                });
        }
    }

    /// <inheritdoc />
    public async Task<OrderValidationResult> ValidateOrderAsync(OrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var caps = _inner.BrokerageCapabilities;

        if (!caps.SupportedOrderTypes.Contains(request.Type))
            return new OrderValidationResult(false, $"Order type '{request.Type}' not supported by {BrokerName}.");

        if (!caps.SupportedTimeInForce.Contains(request.TimeInForce))
            return new OrderValidationResult(false, $"Time in force '{request.TimeInForce}' not supported by {BrokerName}.");

        if (request.Quantity <= 0)
            return new OrderValidationResult(false, "Order quantity must be positive.");

        if (request.Type is SdkOrderType.Limit or SdkOrderType.StopLimit or SdkOrderType.LimitOnOpen or SdkOrderType.LimitOnClose &&
            (!request.LimitPrice.HasValue || request.LimitPrice <= 0))
            return new OrderValidationResult(false, "Limit-style orders require a positive limit price.");

        if (request.Type is SdkOrderType.StopMarket or SdkOrderType.StopLimit &&
            (!request.StopPrice.HasValue || request.StopPrice <= 0))
            return new OrderValidationResult(false, "Stop/stop-limit orders require a positive stop price.");

        if (request.Type is SdkOrderType.TrailingStop &&
            (!HasExactlyOnePositiveTrail(request.TrailPrice, request.TrailPercent)))
            return new OrderValidationResult(false, "Trailing stop orders require exactly one positive trail price or trail percent.");

        if (_configuration.MaxOrderNotional > 0m)
        {
            var effectivePrice = ResolveEffectivePrice(request);
            if (!effectivePrice.HasValue)
                return new OrderValidationResult(false, "Unable to evaluate order notional for this order type without a price input.");

            if ((request.Quantity * effectivePrice.Value) > _configuration.MaxOrderNotional)
                return new OrderValidationResult(false, $"Order notional exceeds configured maximum of {_configuration.MaxOrderNotional}.");
        }

        if (_configuration.MaxOpenOrders > 0)
        {
            var openOrders = await _inner.GetOpenOrdersAsync(ct).ConfigureAwait(false);
            if (openOrders.Count >= _configuration.MaxOpenOrders)
                return new OrderValidationResult(false, $"Open order count exceeds configured maximum of {_configuration.MaxOpenOrders}.");
        }

        if (_configuration.MaxPositionSize > 0m)
        {
            var positions = await _inner.GetPositionsAsync(ct).ConfigureAwait(false);
            var aggregatePositionSize = positions.Sum(p => Math.Abs(p.Quantity));
            var projectedPositionSize = aggregatePositionSize + Math.Abs(request.Quantity);
            if (projectedPositionSize > _configuration.MaxPositionSize)
                return new OrderValidationResult(false, $"Projected position size exceeds configured maximum of {_configuration.MaxPositionSize}.");
        }

        return new OrderValidationResult(true);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<OrderStatusUpdate> StreamOrderUpdatesAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var report in _inner.StreamExecutionReportsAsync(ct).ConfigureAwait(false))
        {
            yield return new OrderStatusUpdate(
                OrderId: report.OrderId,
                ClientOrderId: report.ClientOrderId ?? report.OrderId,
                Symbol: report.Symbol,
                Status: MapStatus(report.OrderStatus),
                FilledQuantity: report.FilledQuantity,
                AverageFillPrice: report.FillPrice,
                RejectReason: report.RejectReason,
                Timestamp: report.Timestamp);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await _inner.DisposeAsync().ConfigureAwait(false);
    }

    private static GatewayOrderStatus MapStatus(SdkOrderStatus sdkStatus) => sdkStatus switch
    {
        SdkOrderStatus.PendingNew => GatewayOrderStatus.Accepted,
        SdkOrderStatus.Accepted => GatewayOrderStatus.Accepted,
        SdkOrderStatus.PartiallyFilled => GatewayOrderStatus.PartiallyFilled,
        SdkOrderStatus.Filled => GatewayOrderStatus.Filled,
        SdkOrderStatus.PendingCancel => GatewayOrderStatus.Working,
        SdkOrderStatus.Cancelled => GatewayOrderStatus.Cancelled,
        SdkOrderStatus.Rejected => GatewayOrderStatus.Rejected,
        SdkOrderStatus.Expired => GatewayOrderStatus.Cancelled,
        _ => GatewayOrderStatus.Rejected
    };

    private static bool HasExactlyOnePositiveTrail(decimal? trailPrice, decimal? trailPercent)
    {
        var hasTrailPrice = trailPrice.HasValue && trailPrice.Value > 0m;
        var hasTrailPercent = trailPercent.HasValue && trailPercent.Value > 0m;
        return hasTrailPrice ^ hasTrailPercent;
    }

    private static decimal? ResolveEffectivePrice(OrderRequest request) => request.Type switch
    {
        SdkOrderType.Limit or SdkOrderType.StopLimit or SdkOrderType.LimitOnOpen or SdkOrderType.LimitOnClose => request.LimitPrice,
        SdkOrderType.StopMarket => request.StopPrice,
        _ => request.LimitPrice ?? request.StopPrice
    };
}
