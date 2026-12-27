namespace Meridian.Execution.Sdk;

/// <summary>
/// Order recovery for a gateway whose broker does not link a replacement to the order it
/// replaced. Such a gateway amends by cancel and resubmit, so the original client reference
/// leads only to the first, cancelled member of an amended chain. The order manager supplies the
/// broker order identities it retained with the dispatch, and the gateway reads those instead of
/// guessing which later order is the successor.
/// </summary>
public interface IBrokerageChainOrderRecoveryGateway : IBrokerageOrderRecoveryGateway
{
    /// <summary>
    /// Looks up a retained order by its retained broker identities. Null means unresolved state,
    /// never permission to retry. FilledQuantity and FillPrice are the cumulative filled quantity
    /// and cumulative average execution price across the whole chain.
    /// </summary>
    /// <param name="clientOrderId">The order manager's identity for the order.</param>
    /// <param name="retainedOrder">The retained order; its instrument, side and quantity must match the broker's.</param>
    /// <param name="activeBrokerOrderId">
    /// Broker identity of the chain's current member, or null when no acknowledgement was retained.
    /// </param>
    /// <param name="priorChainBrokerOrderIds">Broker identities of the chain's earlier, replaced members.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ExecutionReport?> GetOrderForRecoveryAsync(
        string clientOrderId,
        OrderState retainedOrder,
        string? activeBrokerOrderId,
        IReadOnlyList<string> priorChainBrokerOrderIds,
        CancellationToken ct = default);
}
