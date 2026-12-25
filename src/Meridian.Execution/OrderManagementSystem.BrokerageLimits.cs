using System.Diagnostics;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;

namespace Meridian.Execution;

public sealed partial class OrderManagementSystem
{
    // Longest a broker snapshot may age while its order waits for the gate.
    private static readonly TimeSpan BrokerSnapshotMaxAge = TimeSpan.FromSeconds(2);

    private sealed record BrokerOrderSnapshot(IReadOnlyList<BrokerOrder> Orders, long ReadAt);

    /// <summary>
    /// Reads the broker's open orders before the order queues for _preTradeReservationGate, so that one
    /// slow broker call does not hold up every other submission. Null when no limit needs it, or when the
    /// read failed; the check under the gate then reads for itself.
    /// </summary>
    private async Task<BrokerOrderSnapshot?> ReadBrokerOrdersAheadAsync(CancellationToken ct)
    {
        if (_brokerageConfiguration is not { MaxOpenOrders: > 0 } || _gateway is not IBrokerageGateway brokerage)
            return null;

        try
        {
            var readAt = Stopwatch.GetTimestamp();
            return await brokerage.GetOpenOrdersAsync(ct).ConfigureAwait(false) is { } orders ? new(orders, readAt) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    // Runs under _preTradeReservationGate, before registering PendingNew. The registration
    // reserves a slot before the next admission, even while the broker has not acknowledged
    // this order or its open-order endpoint still returns an older snapshot. Local orders are counted
    // here, so one sent after the snapshot is still charged. A snapshot can also list an order that has
    // finished since, so it may admit an order but never refuse one: a refusal needs a read made now.
    private async Task<string?> EvaluateBrokerageAdmissionLimitsAsync(
        GatewayResolvedOrder order, BrokerOrderSnapshot? ahead, CancellationToken ct)
    {
        if (ahead is not null && Stopwatch.GetElapsedTime(ahead.ReadAt) <= BrokerSnapshotMaxAge
            && await EvaluateBrokerageAdmissionLimitsAsync(order, ct, ahead.Orders).ConfigureAwait(false) is null)
            return null;
        return await EvaluateBrokerageAdmissionLimitsAsync(order, ct).ConfigureAwait(false);
    }

    internal async Task<string?> EvaluateBrokerageAdmissionLimitsAsync(
        GatewayResolvedOrder order, CancellationToken ct, IReadOnlyList<BrokerOrder>? knownBrokerOrders = null)
    {
        var notionalRefusal = _admissionPolicy.EvaluateBrokerageNotionalLimit(order);
        if (notionalRefusal is not null)
            return notionalRefusal;

        if (_brokerageConfiguration is not { MaxOpenOrders: > 0 } configuration)
            return null;

        var workingOrders = GetOpenOrders().Concat(GetAmendmentExposureReservations())
            .DistinctBy(order => order.OrderId).ToList();
        var count = workingOrders.Count;
        if (count >= configuration.MaxOpenOrders)
            return $"Open order count exceeds configured maximum of {configuration.MaxOpenOrders}.";

        if (_gateway is IBrokerageGateway brokerage)
        {
            IReadOnlyList<BrokerOrder> brokerOrders;
            try
            {
                brokerOrders = knownBrokerOrders ?? await brokerage.GetOpenOrdersAsync(ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Broker returned no open-order snapshot.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return "Unable to evaluate configured open order limit: broker open-order snapshot is unavailable.";
            }

            // Count external broker orders too, without charging twice for tracked orders
            // that appear in both books. Broker ids and client ids are separate namespaces.
            var clientIds = workingOrders.Select(order => order.OrderId).ToHashSet(StringComparer.Ordinal);
            var brokerIds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var workingOrder in workingOrders)
            {
                if (_brokerIdentities.TryGetActiveId(workingOrder.OrderId, out var brokerId))
                    brokerIds.TryAdd(brokerId, workingOrder.OrderId);
            }
            // A broker snapshot can still expose a predecessor after the replacement was
            // acknowledged locally. Its retained identity belongs to the same working slot.
            foreach (var alias in _brokerIdentities.GetAliasOwners())
            {
                if (clientIds.Contains(alias.Value))
                    brokerIds.TryAdd(alias.Key, alias.Value);
            }
            var matchedClientIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var brokerOrder in brokerOrders)
            {
                if (OrderStatusFacts.IsTerminal(brokerOrder.Status))
                    continue;

                var matchingClientId = brokerIds.GetValueOrDefault(brokerOrder.OrderId);
                if (matchingClientId is null && brokerOrder.ClientOrderId is { } clientId
                    && clientIds.Contains(clientId) && !_brokerIdentities.TryGetActiveId(clientId, out _))
                    matchingClientId = clientId;

                // At most one broker row can overlap one local slot. Duplicate client ids
                // at different broker identities still consume separate broker capacity.
                if (matchingClientId is not null && matchedClientIds.Add(matchingClientId))
                    continue;
                count++;
            }
        }

        return count >= configuration.MaxOpenOrders
            ? $"Open order count exceeds configured maximum of {configuration.MaxOpenOrders}."
            : null;
    }
}
