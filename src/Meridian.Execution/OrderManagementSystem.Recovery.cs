using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using static Meridian.Execution.OrderManagement.OrderAmendmentBook;

namespace Meridian.Execution;

public sealed partial class OrderManagementSystem
{
    private string GenerateOrderId()
    {
        return $"MDN-{Guid.NewGuid():N}";
    }

    private static OrderState ApplyReport(
        OrderState current,
        ExecutionReport report,
        decimal? locallyAuthorizedModifiedQuantity = null,
        decimal? pendingExecutionLimit = null)
    {
        ValidateBrokerAccountEvidence(current, report);
        var brokerAccount = current.BrokerAccountId ?? report.BrokerAccountId;
        var authorizedQuantity = report.ReportType is ExecutionReportType.Modified
            && report.OrderStatus is not OrderStatus.Rejected
            && locallyAuthorizedModifiedQuantity is > 0m
            ? Math.Max(locallyAuthorizedModifiedQuantity.Value, current.FilledQuantity)
            : current.Quantity;

        // Cancel/expiry can arrive ahead of an already executed fill. Preserve terminal
        // state unless authoritative cumulative execution advances; never reopen or resize.
        if (OrderStatusFacts.IsTerminal(current.Status))
        {
            if (!string.Equals(current.Symbol, report.Symbol, StringComparison.OrdinalIgnoreCase)
                || current.Side != report.Side)
                return current;
            if (report.FilledQuantity <= current.FilledQuantity || report.FillPrice is not > 0m)
            {
                // IB may report the actual account only after a status-only terminal fill.
                // Validated identity evidence can enrich ownership without reopening the
                // order, changing its economics/timestamp, or publishing another fill.
                return current.BrokerAccountId == brokerAccount
                    ? current : current with { BrokerAccountId = brokerAccount };
            }
            var terminalQuantity = pendingExecutionLimit is > 0m
                ? Math.Max(current.Quantity, Math.Min(pendingExecutionLimit.Value, report.FilledQuantity)) : current.Quantity;
            var filled = Math.Min(terminalQuantity, report.FilledQuantity);
            return current with
            {
                Quantity = terminalQuantity,
                FilledQuantity = filled,
                AverageFillPrice = ComputeAverageFillPrice(current, filled, report.FillPrice),
                Status = filled >= terminalQuantity ? OrderStatus.Filled : current.Status,
                BrokerAccountId = brokerAccount,
                LastUpdatedAt = report.Timestamp
            };
        }

        // Gateway-streamed modifications are not trusted to authorize a quantity change.
        // A quantity may change only while applying the response to a locally initiated
        // modification, and is capped to the local request rather than report data.
        if (pendingExecutionLimit is > 0m && report.FillPrice is > 0m)
            authorizedQuantity = Math.Max(authorizedQuantity, Math.Min(pendingExecutionLimit.Value, report.FilledQuantity));
        var filledQuantity = Math.Min(authorizedQuantity, Math.Max(report.FilledQuantity, current.FilledQuantity));
        return current with
        {
            Status = ResolveWorkingStatus(current.Status, report.OrderStatus, filledQuantity),
            BrokerAccountId = brokerAccount,
            Quantity = authorizedQuantity,
            FilledQuantity = filledQuantity,
            AverageFillPrice = ComputeAverageFillPrice(current, filledQuantity, report.FillPrice),
            LastUpdatedAt = report.Timestamp
        };
    }

    /// <summary>
    /// Keeps lifecycle status consistent with retained fills when reports arrive out of order.
    /// Filled quantity is already monotonic; without this a late <c>PendingNew</c>/<c>Accepted</c>
    /// acknowledgement would overwrite <c>PartiallyFilled</c> and present an order holding fills
    /// as untouched. An acknowledgement also never walks <c>Accepted</c> back to <c>PendingNew</c>.
    /// Every other transition (pending cancel, terminal states, fills) is the broker's to report.
    /// </summary>
    private static OrderStatus ResolveWorkingStatus(OrderStatus current, OrderStatus reported, decimal filledQuantity)
    {
        if (reported is not (OrderStatus.PendingNew or OrderStatus.Accepted))
            return reported;
        if (filledQuantity > 0m)
            return OrderStatus.PartiallyFilled;
        return reported == OrderStatus.PendingNew && current == OrderStatus.Accepted ? current : reported;
    }

    private static void ValidateBrokerAccountEvidence(OrderState current, ExecutionReport report)
    {
        if (current.BrokerAccountId is { } retainedAccount && report.BrokerAccountId is { } reportedAccount
            && !string.Equals(retainedAccount, reportedAccount, StringComparison.Ordinal))
            throw new InvalidDataException("Broker order evidence names a different external account.");
    }

    private static decimal? ComputeAverageFillPrice(OrderState current, decimal filledQuantity, decimal? incrementPrice)
    {
        var increment = filledQuantity - current.FilledQuantity;
        if (increment <= 0m || incrementPrice is null)
            return current.AverageFillPrice;
        if (current.FilledQuantity == 0m || current.AverageFillPrice is null)
            return incrementPrice;
        return (current.FilledQuantity * current.AverageFillPrice.Value + increment * incrementPrice.Value) / filledQuantity;
    }

    // Recovery lookups and the live report stream share the same cumulative-fill watermark.
    // Serial admission keeps both from booking the same missing increment concurrently.
    private readonly SemaphoreSlim _brokerageRecoveryReportGate = new(1, 1);

    private async Task ProcessGatewayReportAsync(ExecutionReport report, CancellationToken ct, decimal? authorizedQuantity = null,
        bool completeAcceptedReport = false, bool cancellationAcknowledgement = false)
    {
        await _brokerageRecoveryReportGate.WaitAsync(completeAcceptedReport ? CancellationToken.None : ct).ConfigureAwait(false);
        try
        {
            await ProcessGatewayReportCoreAsync(report, ct, authorizedQuantity, cancellationAcknowledgement).ConfigureAwait(false);
        }
        finally
        {
            _brokerageRecoveryReportGate.Release();
            TrimRetainedOrdersIfNeeded();
        }
    }

    /// <summary>Retained dispatches requiring authoritative broker evidence before resuming.</summary>
    public IReadOnlyList<OrderState> GetRecoveryOrders(Guid? fundAccountId = null) =>
        GetRetainedBrokerageOrders(fundAccountId).Where(order => _recoveryJournal.RequiresRecovery(order.OrderId)).ToArray();

    /// <summary>
    /// The same orders as <see cref="GetRecoveryOrders"/>, each with the broker identity and
    /// amendment state retained for it, oldest first. A read for an operator who must decide what
    /// to check at the broker; it changes nothing and resolves nothing.
    /// </summary>
    public IReadOnlyList<BrokerageOrderAwaitingEvidence> GetOrdersAwaitingBrokerEvidence(Guid? fundAccountId = null) =>
        GetRecoveryOrders(fundAccountId)
            .OrderBy(static order => order.CreatedAt)
            .ThenBy(static order => order.OrderId, StringComparer.Ordinal)
            .Select(order => new BrokerageOrderAwaitingEvidence(
                order,
                GetBrokerOrderChainForRecovery(order.OrderId).ActiveBrokerOrderId,
                GetPendingAmendmentForRecovery(order.OrderId) is not null))
            .ToArray();

    /// <summary>
    /// Broker identities retained for an order: the chain's current member, when an
    /// acknowledgement was retained, and its earlier, replaced members.
    /// </summary>
    internal (string? ActiveBrokerOrderId, string[] PriorChainBrokerOrderIds) GetBrokerOrderChainForRecovery(string orderId)
    {
        var active = _brokerIdentities.TryGetActiveId(orderId, out var brokerOrderId) ? brokerOrderId : null;
        return (active, _brokerIdentities.GetAliases(orderId)
            .Where(alias => !string.Equals(alias, active, StringComparison.Ordinal)
                && !string.Equals(alias, orderId, StringComparison.Ordinal))
            .ToArray());
    }

    /// <summary>Working and completed broker-dispatched identities retained for recovery.</summary>
    public IReadOnlyList<OrderState> GetRetainedBrokerageOrders(Guid? fundAccountId = null) =>
        _orders.Values.Where(order => _recoveryJournal.IsDispatched(order.OrderId)
            && (fundAccountId is null || order.FundAccountId == fundAccountId)).ToArray();

    /// <summary>Uncapped state snapshot, including registered orders awaiting dispatch and adopted fills.</summary>
    public IReadOnlyList<OrderState> GetAllRetainedOrderStates() => _orders.Values.ToArray();

    private void RestoreBrokerageOrders()
    {
        if (!_recoveryJournal.HasStore)
            return;
        var restored = _recoveryJournal.Restore(_gateway.GatewayId);
        foreach (var tombstone in restored.Tombstones)
            _brokerIdentities.Restore(tombstone);
        foreach (var retained in restored.Orders)
        {
            var state = retained.State;
            _orders[state.OrderId] = state;
            _amendmentBook.Restore(retained);
            _brokerIdentities.Restore(retained);
        }
        TrimRetainedOrdersIfNeeded();
    }

    private void RetainBrokerageDispatch(OrderState state)
    {
        EnsureBrokerageRecoveryScope();
        _brokerIdentities.TryGetActiveId(state.OrderId, out var brokerOrderId);
        _recoveryJournal.RetainDispatch(state, brokerOrderId, GetBrokerOrderAliases(state.OrderId));
    }

    /// <summary>Refuses recovery/routing across a broker account or paper/live environment change.</summary>
    public void EnsureBrokerageRecoveryScope(IBrokerageGateway? gateway = null)
    {
        if (gateway is not null && !ReferenceEquals(_gateway, gateway))
            throw new InvalidOperationException("Order recovery must use the OMS active brokerage gateway.");
        if (_gateway is IBrokerageConnectionState connection && _recoveryJournal.HasStore)
        {
            if (string.IsNullOrWhiteSpace(connection.ScopeIdentity))
                throw new InvalidOperationException("The brokerage account and trading environment have not been verified for order recovery.");
            _recoveryJournal.BindScope(connection.ScopeIdentity);
        }
    }

    private void MarkBrokerageRecoveryRequired(string orderId) => _recoveryJournal.RequireRecovery(orderId);

    private long GetBrokerageRecoveryVersion(string orderId) => _recoveryJournal.CaptureVersion(orderId);

    private void RetainProcessedBrokerageOrder(string orderId, ExecutionReport report, long observedRecoveryVersion)
    {
        if (!_recoveryJournal.IsDispatched(orderId) || !_orders.TryGetValue(orderId, out var state))
            return;
        // Submit acknowledgments do not hold the shared report gate. Sample these owners at
        // the journal's lock boundary so a wait cannot overwrite a newer amendment or alias.
        var brokerIdentities = _brokerIdentities;
        var pendingAmendments = _amendmentBook;
        _recoveryJournal.CheckpointProcessed(state, report, observedRecoveryVersion, () =>
        {
            var hasPendingAmendment = pendingAmendments.Contains(orderId);
            brokerIdentities.TryGetActiveId(orderId, out var brokerOrderId);
            return new BrokerageOrderCheckpointEvidence(brokerOrderId, brokerIdentities.GetAliases(orderId),
                hasPendingAmendment, pendingAmendments.GetPending(orderId));
        });
    }

    private bool RetainedForAnotherOrder(string? brokerOrderId, string orderId)
        => brokerOrderId is { Length: > 0 }
            && _brokerIdentities.TryResolveAlias(brokerOrderId, out var owner)
            && !string.Equals(owner, orderId, StringComparison.Ordinal);

    /// <summary>Applies broker-proven recovery evidence through the ordinary idempotent fill path.</summary>
    public async Task ReconcileRecoveryOrderAsync(ExecutionReport report, CancellationToken ct = default)
    {
        using var operation = EnterOperation();
        await ReconcileRecoveryOrderCoreAsync(report, ct).ConfigureAwait(false);
    }

    private async Task ReconcileRecoveryOrderCoreAsync(ExecutionReport report, CancellationToken ct,
        bool cancellationAcknowledgement = false)
    {
        EnsureBrokerageRecoveryScope();
        await _brokerageRecoveryReportGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var orderId = report.ClientOrderId ?? report.OrderId;
            if (_orders.TryGetValue(orderId, out var retainedAccountState))
                ValidateBrokerAccountEvidence(retainedAccountState, report);
            if (_dispatchRegistry.Contains(orderId))
                throw new InvalidOperationException("Order submission is still in progress; broker recovery must wait for its outcome.");
            // Processing normalizes a report to the order its broker id is retained for. A later
            // session can reuse a broker id still retained for another order, and the evidence
            // validated here for this order would then be booked against that one.
            if (RetainedForAnotherOrder(report.GatewayOrderId ?? report.OrderId, orderId)
                || RetainedForAnotherOrder(report.ReplacesOrderId, orderId))
                throw new InvalidDataException("Broker recovery evidence names a broker order id retained for another order.");
            if (report.ReportType is ExecutionReportType.ModificationPending)
            {
                // A pending outcome can still book fills, so it must prove the same identity and
                // fill economics as a resolved one; only its order quantity stays undetermined.
                var pendingTerms = GetPendingAmendmentForRecovery(orderId);
                // The live stream can resolve the amendment while its lookup is in flight. Checked
                // under the report gate, a pending answer for a resolved amendment is stale: it books
                // nothing and must not re-block an order no amendment recovery will revisit.
                if (pendingTerms is null)
                    return;
                var maximumQuantity = Math.Max(pendingTerms.Original.Quantity, pendingTerms.Proposed.Quantity);
                if (!_orders.TryGetValue(orderId, out var pendingState)
                    || !_recoveryJournal.IsDispatched(orderId)
                    || !string.Equals(pendingState.Symbol, report.Symbol, StringComparison.OrdinalIgnoreCase)
                    || pendingState.Side != report.Side
                    || report.FilledQuantity < pendingState.FilledQuantity
                    || report.FilledQuantity > maximumQuantity
                    || (report.FilledQuantity > pendingState.FilledQuantity && report.FillPrice is not > 0m))
                    throw new InvalidDataException("Broker recovery evidence does not match the retained order.");
                await ProcessGatewayReportCoreAsync(report, ct, cancellationAcknowledgement: cancellationAcknowledgement).ConfigureAwait(false);
                MarkBrokerageRecoveryRequired(orderId);
                return;
            }
            var pending = GetPendingAmendmentForRecovery(orderId);
            var selectedTerms = pending is null ? null : SelectAmendmentTerms(report, pending);
            var confirmedQuantity = selectedTerms?.Quantity ?? _orders.GetValueOrDefault(orderId)?.Quantity ?? 0m;
            // A rejected successor echoes the refused proposal's quantity, not the order's: the
            // original terms stand, so only its fills are checked against them.
            var rejectedSuccessor = pending is not null && report.ReportType is ExecutionReportType.ModificationRejected
                && !string.Equals(report.GatewayOrderId ?? report.OrderId, pending.OriginalBrokerOrderId, StringComparison.Ordinal);
            if (!_orders.TryGetValue(orderId, out var state)
                || !_recoveryJournal.IsDispatched(orderId)
                || !string.Equals(state.Symbol, report.Symbol, StringComparison.OrdinalIgnoreCase)
                || state.Side != report.Side
                || report.FilledQuantity < state.FilledQuantity
                || report.FilledQuantity > confirmedQuantity
                || (report.FilledQuantity > state.FilledQuantity && report.FillPrice is not > 0m)
                || (report.OrderQuantity > 0m && report.OrderQuantity != confirmedQuantity && !rejectedSuccessor)
                || (OrderStatusFacts.IsTerminal(state.Status) && report.OrderStatus != state.Status
                    && !(pending is not null && OrderStatusFacts.IsTerminal(report.OrderStatus))
                    && !(report.FilledQuantity > state.FilledQuantity
                        && report.OrderStatus is OrderStatus.Filled or OrderStatus.PartiallyFilled)))
                throw new InvalidDataException("Broker recovery evidence does not match the retained order.");
            if (report.FilledQuantity > state.FilledQuantity && state.FilledQuantity > 0m)
            {
                if (state.AverageFillPrice is not > 0m)
                    throw new InvalidDataException("Retained fills lack cumulative economics required for broker recovery.");
                // Lookup snapshots quote the average across every fill, while the ordinary fill
                // path consumes only the missing increment. Recover its actual notional first.
                var increment = report.FilledQuantity - state.FilledQuantity;
                var incrementPrice = (report.FilledQuantity * report.FillPrice!.Value
                    - state.FilledQuantity * state.AverageFillPrice.Value) / increment;
                if (incrementPrice <= 0m)
                    throw new InvalidDataException("Broker recovery fill economics contradict retained executions.");
                report = report with { FillPrice = incrementPrice, FillPriceIsCumulativeAverage = false };
            }
            var recoveryVersion = GetBrokerageRecoveryVersion(orderId);
            var canResolveAmendment = !OrderStatusFacts.IsTerminal(state.Status) || OrderStatusFacts.IsTerminal(report.OrderStatus);
            if (selectedTerms is not null)
            {
                if (canResolveAmendment)
                {
                    var confirmed = ApplyAmendmentTerms(state, selectedTerms);
                    if (OrderStatusFacts.IsTerminal(state.Status) && OrderStatusFacts.IsTerminal(report.OrderStatus)
                        && selectedTerms == pending?.Proposed
                        && !(report.ReportType is ExecutionReportType.ModificationRejected
                            && report.GatewayOrderId == pending?.OriginalBrokerOrderId))
                        confirmed = confirmed with { Status = report.OrderStatus };
                    _orders[orderId] = confirmed;
                    if (pending is not null)
                        _amendmentBook.RecordOutcome(pending, ReferenceEquals(selectedTerms, pending.Proposed));
                }
                if (report.GatewayOrderId is { Length: > 0 } confirmedBrokerId)
                {
                    _brokerIdentities.Confirm(orderId, confirmedBrokerId);
                }
            }
            await ProcessGatewayReportCoreAsync(report, ct, cancellationAcknowledgement: cancellationAcknowledgement).ConfigureAwait(false);
            if (canResolveAmendment && _amendmentBook.Remove(orderId))
                RetainProcessedBrokerageOrder(orderId, report, recoveryVersion);
        }
        finally
        {
            _brokerageRecoveryReportGate.Release();
            TrimRetainedOrdersIfNeeded();
        }
    }
}

/// <summary>
/// A dispatched order whose outcome the broker has not yet established for this process.
/// <see cref="State"/> is the last state fully processed here, not the broker's.
/// </summary>
/// <param name="State">Last locally processed state, including its cumulative fill.</param>
/// <param name="BrokerOrderId">The broker's identity for the order when an acknowledgement was retained; null when none was.</param>
/// <param name="HasPendingAmendment">Whether a replace was sent and its outcome is not established.</param>
public sealed record BrokerageOrderAwaitingEvidence(OrderState State, string? BrokerOrderId, bool HasPendingAmendment);
