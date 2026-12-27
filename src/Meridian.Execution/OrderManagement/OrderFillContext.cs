using Meridian.Execution.Sdk;

namespace Meridian.Execution.OrderManagement;

/// <summary>
/// Read-only access to current order ownership and sizing. The OMS retains mutations and their
/// existing gates; the fill processor can read context without receiving the OMS itself.
/// </summary>
internal sealed class OrderFillContext(
    IReadOnlyDictionary<string, OrderState> orders,
    bool captureAccountingSource = false,
    bool syntheticSource = false)
{
    internal bool CaptureAccountingSource => captureAccountingSource;
    internal bool SyntheticSource => syntheticSource;
    internal bool TryGetOrder(string orderId, out OrderState state) => orders.TryGetValue(orderId, out state!);
}
