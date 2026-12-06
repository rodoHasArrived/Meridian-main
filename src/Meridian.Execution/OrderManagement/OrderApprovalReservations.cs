using System.Collections.Concurrent;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging;

namespace Meridian.Execution.OrderManagement;

/// <summary>
/// Owns the case-insensitive client identities held by governed approvals. Queue transitions
/// must succeed before a reservation is released; request tokens alone never authorize reuse.
/// Live order state and its session/audit effects remain with the command coordinator.
/// </summary>
internal sealed class OrderApprovalReservations(RiskEscalationQueueService? queue, ILogger logger)
{
    private readonly ConcurrentDictionary<string, string> _reservations = new(StringComparer.OrdinalIgnoreCase);
    private readonly RiskEscalationQueueService? _queue = queue;
    private readonly ILogger _logger = logger;

    internal void Reserve(string orderId, string escalationId) => _reservations[orderId] = escalationId;
    internal void Release(string orderId) => _reservations.TryRemove(orderId, out _);
    internal bool Contains(string orderId) => _reservations.ContainsKey(orderId);
    internal RiskEscalationEntry? GetParkedOrder(string orderId) =>
        _reservations.TryGetValue(orderId, out var id) && _queue?.TryGet(id) is
        { Status: RiskEscalationStatus.PendingApproval or RiskEscalationStatus.Approved } entry ? entry : null;
    internal string[] SnapshotOrderIds() => _reservations.Keys.ToArray();

    internal bool IsApprovedRelease(string orderId, OrderRequest request) =>
        _reservations.TryGetValue(orderId, out var escalationId) &&
        _queue?.TryGet(escalationId)?.Status == RiskEscalationStatus.Approved &&
        HasApprovalToken(request, escalationId);

    internal void RehydrateParkedOrderReservations()
    {
        if (_queue is null)
        {
            return;
        }

        var reclaimed = 0;
        foreach (var entry in _queue.GetUnresolved().Reverse())
        {
            if (entry.Request.ClientOrderId is not { Length: > 0 } clientOrderId)
            {
                continue;
            }

            if (_reservations.TryAdd(clientOrderId, entry.EscalationId))
            {
                reclaimed++;
            }
        }

        if (reclaimed > 0)
        {
            _logger.LogInformation(
                "Reserved {Count} client order id(s) held by governed approvals that outlived the previous host",
                reclaimed);
        }
    }

    internal bool WasRiskApprovalDeclined(string orderId)
    {
        if (!_reservations.TryGetValue(orderId, out var escalationId))
        {
            // Never parked, or the escalation's own release already reclaimed the id — in
            // which case the order routed and the report stream owns it from here.
            return false;
        }

        var entry = _queue?.TryGet(escalationId);
        if (entry is not null && entry.Status is not RiskEscalationStatus.Denied)
        {
            return false;
        }

        // A denied escalation can never be released, so the reservation on this client
        // order id is dead too; drop it here rather than waiting for the next placement
        // to clear it lazily.
        _reservations.TryRemove(new KeyValuePair<string, string>(orderId, escalationId));
        return true;
    }

    internal bool IsReservedByLiveEscalation(string orderId, OrderRequest request)
    {
        if (!_reservations.TryGetValue(orderId, out var escalationId))
        {
            return false;
        }

        var entry = _queue?.TryGet(escalationId);
        if (entry is null ||
            entry.Status is RiskEscalationStatus.Denied or RiskEscalationStatus.Released)
        {
            _reservations.TryRemove(new KeyValuePair<string, string>(orderId, escalationId));
            return false;
        }

        // Only an APPROVED escalation's release may pass. The token is just the escalation
        // id, which the submitter already received in their own parked response; honouring
        // it while the entry is still pending would let them resubmit, and if the market or
        // the configured threshold had since moved so the rule no longer escalates, the
        // order would route with no operator decision behind it at all.
        //
        // The reservation is NOT dropped here. Several gates still stand between this check
        // and the approval actually being consumed — placement, live readiness, operator
        // controls, security master — and any of them can refuse the release while the
        // approval stays armed. Freeing the id now would let a tokenless retry take it and
        // execute, after which the original approval could still release a second order
        // under the same id. ReleaseParkedOrderReservation clears it once the order is
        // registered, and the live order itself guards the id from then on.
        return entry.Status != RiskEscalationStatus.Approved || !HasApprovalToken(request, escalationId);
    }

    private static bool HasApprovalToken(OrderRequest request, string escalationId) =>
        request.Metadata is not null &&
        request.Metadata.TryGetValue(RiskEscalationQueueService.ApprovalMetadataKey, out var tokens) &&
        RiskEscalationQueueService.SplitTokens(tokens).Contains(escalationId, StringComparer.OrdinalIgnoreCase);

    internal void RestoreConsumedApprovals(string? consumedApprovalId, string cause, string? rearmedOrderId = null)
    {
        if (consumedApprovalId is null || _queue is null)
        {
            return;
        }

        foreach (var escalationId in RiskEscalationQueueService.SplitTokens(consumedApprovalId))
        {
            if (_queue.TryRestoreApproval(escalationId))
            {
                if (rearmedOrderId is not null)
                {
                    _reservations[rearmedOrderId] = escalationId;
                }

                _logger.LogInformation(
                    "Governed approval {EscalationId} re-armed after {Cause}",
                    escalationId,
                    cause);
            }
        }
    }

    internal RiskEscalationEntry? TryWithdrawEscalation(string orderId, string escalationId)
    {
        if (_queue is null || !_reservations.TryGetValue(orderId, out var reservedId) ||
            !string.Equals(reservedId, escalationId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var withdrawn = _queue.Withdraw(
                escalationId,
                actor: "order-management-system",
                reason: "The submitter cancelled the order while it awaited governed approval.");
        if (withdrawn is not null)
        {
            _reservations.TryRemove(new KeyValuePair<string, string>(orderId, reservedId));
        }

        return withdrawn;
    }
}
