using Meridian.Execution.Logging;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.FSharp.Trading;

namespace Meridian.Execution;

public sealed partial class OrderManagementSystem
{
    /// <inheritdoc />
    public async Task<OrderResult> CancelOrderAsync(string orderId, CancellationToken ct = default)
    {
        using var operation = _lifecycle.EnterOperation(allowCancellationAfterFailure: true);
        return await CancelOrderCoreAsync(orderId, ct).ConfigureAwait(false);
    }

    /// <summary>Cancels the order incarnation the caller authorized after reading its state.</summary>
    public async Task<OrderResult> CancelObservedOrderAsync(OrderState observedOrder, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(observedOrder);
        using var operation = _lifecycle.EnterOperation(allowCancellationAfterFailure: true);
        return await CancelOrderCoreAsync(observedOrder.OrderId, ct, observedOrder: observedOrder).ConfigureAwait(false);
    }

    /// <param name="authority">
    /// The authority the cancellation runs under, recorded on its journal and audit evidence. Only
    /// the kill-switch sweep supplies one today; a cancellation is never refused on authority.
    /// </param>
    private async Task<OrderResult> CancelOrderCoreAsync(
        string orderId,
        CancellationToken ct,
        string? gatewayOrderId = null,
        OrderSubmissionAuthority? authority = null,
        string? cancelAllIncidentId = null,
        OrderState? observedOrder = null)
    {
        _orders.TryGetValue(orderId, out var state);
        if ((state is null || OrderStatusFacts.IsTerminal(state.Status)) &&
            _approvalReservations.GetParkedOrder(orderId) is { } parked)
        {
            if (!MatchesObservedOrder(observedOrder, ProjectParkedOrder(parked)))
                return CancellationObservationChanged(orderId);

            return await CancelParkedOrderAsync(parked, ct, authority, cancelAllIncidentId).ConfigureAwait(false);
        }

        if (state is null)
        {
            await _executionAudit.RecordLifecycleAsync(
                action: "OrderCancelRejected",
                outcome: "Rejected",
                orderId: orderId,
                state: null,
                report: null,
                message: "Order not found",
                ct: ct,
                authority: authority,
                cancelAllIncidentId: cancelAllIncidentId).ConfigureAwait(false);

            return new OrderResult { Success = false, OrderId = orderId, ErrorMessage = "Order not found" };
        }

        if (!MatchesObservedOrder(observedOrder, state))
            return CancellationObservationChanged(orderId);

        var netted = ResolveNettedCancellation(orderId, state,
            sweep: cancelAllIncidentId is not null || authority?.Origin == OrderCommandOrigin.KillSwitch,
            authority, cancelAllIncidentId);
        if (netted is { Answer: { } nettingAnswer })
            return await nettingAnswer().ConfigureAwait(false);

        gatewayOrderId ??= _gateway is IExplicitOrderCancellationGateway
            && _brokerIdentities.TryGetActiveId(orderId, out var knownBrokerId) ? knownBrokerId : null;
        var cancellationIdentifier = string.IsNullOrWhiteSpace(gatewayOrderId)
            ? new OrderCancellationIdentifier(orderId, OrderCancellationIdentifierKind.ClientOrderId)
            : new OrderCancellationIdentifier(gatewayOrderId, OrderCancellationIdentifierKind.BrokerOrderId);
        await RecordCancellationEvidenceAsync(orderId,
            () => RecordJournalOperationAsync(state, "CancelIntent", ct, authority: authority), ct).ConfigureAwait(false);
        string? unresolvedCandidate;
        ExecutionReport report;
        try
        {
            // After a restart the gateway may have lost its replacement bookkeeping. The
            // retained successor can also be working and must be included in the cancellation.
            unresolvedCandidate = await ReconcileRetainedReplacementReferenceAsync(orderId, ct).ConfigureAwait(false)
                ?? await CancelRetainedReplacementCandidateAsync(state, gatewayOrderId, ct).ConfigureAwait(false);
            report = netted is { Cancel: { } cancelCombined }
                ? await cancelCombined().ConfigureAwait(false)
                : await _gateway.CancelByIdentifierAsync(cancellationIdentifier, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await RecordCancellationEvidenceAsync(orderId,
                () => RecordJournalOperationAsync(state, "CancelOutcomeUnconfirmed", CancellationToken.None,
                    detail: "Cancellation acknowledgement unavailable. Reconcile the retained broker identity before retrying.",
                    authority: authority)).ConfigureAwait(false);
            throw;
        }
        if (unresolvedCandidate is not null
            && report.OrderStatus is OrderStatus.Cancelled && report.ReportType is not ExecutionReportType.CancelRejected)
        {
            // The predecessor is gone but its possible successor is not proven inactive (or has
            // fills only amendment recovery may book), so the order stays in cancellation sweeps.
            report = report with
            {
                ReportType = ExecutionReportType.CancelRejected,
                OrderStatus = OrderStatus.PendingCancel,
                RejectReason = unresolvedCandidate
            };
        }
        if (_gateway is not IExplicitOrderCancellationGateway
            && report.ReportType is ExecutionReportType.Rejected && report.OrderStatus is OrderStatus.Rejected)
        {
            // Legacy gateways reuse Rejected for the command result. Only their ordinary
            // execution stream can establish a separate terminal order rejection.
            report = report with
            {
                ReportType = ExecutionReportType.CancelRejected,
                OrderStatus = state.Status,
                Symbol = state.Symbol,
                Side = state.Side,
                OrderQuantity = state.Quantity,
                FilledQuantity = state.FilledQuantity,
                FillPrice = state.AverageFillPrice
            };
        }
        RememberBrokerOrderId(orderId, report);
        report = report with { ClientOrderId = orderId };
        if (report.OrderStatus is not OrderStatus.Cancelled || report.ReportType is ExecutionReportType.CancelRejected)
        {
            // A cancellation can lose a race to execution. Alpaca confirms that race by re-reading
            // the broker order after its DELETE acknowledgement and returns the cumulative fill.
            // Apply it through the same idempotent funnel as the gateway report pump before
            // returning the failed cancellation, so a synchronous result cannot be lost if the
            // adapter's observer stream is absent, delayed, or racing this call.
            if (report.ReportType is ExecutionReportType.CancelRejected
                || OrderStatusFacts.IsTerminal(report.OrderStatus)
                || BrokerOrderRules.HasCumulativeFillEvidence(report))
            {
                await ProcessGatewayReportAsync(report, CancellationToken.None, cancellationAcknowledgement: true).ConfigureAwait(false);
            }

            var observedState = _orders.TryGetValue(orderId, out var currentState)
                ? currentState
                : state;
            await _executionAudit.RecordLifecycleAsync(
                action: "OrderCancelRejected",
                outcome: report.ReportType is ExecutionReportType.CancelRejected ? "Rejected" : report.OrderStatus.ToString(),
                orderId: orderId,
                state: observedState,
                report: report,
                message: report.RejectReason ?? "Cancel request failed",
                ct: ct,
                authority: authority,
                cancelAllIncidentId: cancelAllIncidentId).ConfigureAwait(false);

            return new OrderResult
            {
                Success = false,
                OrderId = orderId,
                OrderState = observedState,
                ErrorMessage = report.RejectReason ?? "Cancel request failed"
            };
        }

        // A broker can confirm cancellation with a non-zero cumulative fill (the last partial
        // execution raced the cancel). Route the same authoritative report through the normal
        // fill funnel so portfolio, accounting, session, and report subscribers all receive the
        // execution before the locally tracked order becomes a completed cancellation result.
        await ProcessGatewayReportAsync(report, CancellationToken.None, cancellationAcknowledgement: true).ConfigureAwait(false);
        var updated = _orders.TryGetValue(orderId, out var current) ? current : state;
        await _executionAudit.RecordLifecycleAsync(
            action: "OrderCancelled",
            outcome: updated.Status.ToString(),
            orderId: orderId,
            state: updated,
            report: report,
            message: report.RejectReason,
            ct: ct,
            authority: authority,
            cancelAllIncidentId: cancelAllIncidentId).ConfigureAwait(false);

        return new OrderResult
        {
            Success = true,
            OrderId = orderId,
            OrderState = updated
        };
    }

    private static bool MatchesObservedOrder(OrderState? observed, OrderState current) => observed is null
        || (observed.FundAccountId == current.FundAccountId
            && observed.CreatedAt == current.CreatedAt
            && observed.JournalAttemptId == current.JournalAttemptId
            && observed.IntentId == current.IntentId
            && (observed.Status == OrderStatus.AwaitingApproval) == (current.Status == OrderStatus.AwaitingApproval));

    private static OrderResult CancellationObservationChanged(string orderId) => new()
    {
        Success = false,
        OrderId = orderId,
        ErrorMessage = "The order changed after it was read. Refresh the order before cancelling."
    };

    private async Task RecordCancellationEvidenceAsync(string orderId, Func<Task> record, CancellationToken ct = default)
    {
        try
        {
            await record().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Retain and apply the broker response through the normal recovery and accounting
            // path even if the operational journal cannot record this exposure-reducing action.
            _logger.LogError(ex, "Execution journal could not retain cancellation evidence for order {OrderId}",
                LogSanitizer.Sanitize(orderId));
            _executionFailureState.MarkJournalFailure(ex, "Execution journal retention failed during cancellation.");
        }
    }

    /// <returns>null when there is no retained candidate or it is proven inactive without fills;
    /// otherwise why the cancellation cannot complete yet.</returns>
    private async Task<string?> CancelRetainedReplacementCandidateAsync(
        OrderState state, string? predecessorBrokerId, CancellationToken ct)
    {
        var orderId = state.OrderId;
        // Only an amendment restored from the recovery store needs this: in-process, the gateway
        // still holds the replacement attempt and cancels and books the candidate itself, and a
        // second, racing cancellation here would only obscure that authoritative path.
        if (_gateway is not IExplicitOrderCancellationGateway
            || GetPendingAmendmentForRecovery(orderId) is not { CandidateBrokerOrderId: { Length: > 0 } candidateId } pending
            || !_amendmentBook.IsRestoredAttempt(orderId, pending)
            || string.Equals(candidateId, predecessorBrokerId, StringComparison.Ordinal))
            return null;
        ExecutionReport candidate;
        try
        {
            candidate = await _gateway.CancelByIdentifierAsync(
                new OrderCancellationIdentifier(candidateId, OrderCancellationIdentifierKind.BrokerOrderId), ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RecordCancellationEvidenceAsync(orderId,
                () => RecordJournalOperationAsync(state, "CancelOutcomeUnconfirmed", CancellationToken.None,
                    detail: $"Cancellation acknowledgement for replacement candidate {candidateId} is unavailable.")).ConfigureAwait(false);
            _logger.LogError(ex, "Replacement cancellation was unconfirmed for order {OrderId}", LogSanitizer.Sanitize(orderId));
            return $"Cancellation of replacement candidate {candidateId} could not be confirmed. Verify it at the broker.";
        }
        if (candidate.FilledQuantity > 0m)
        {
            MarkBrokerageRecoveryRequired(orderId);
            return $"Replacement candidate {candidateId} has fills that amendment recovery must book.";
        }
        return candidate.OrderStatus is OrderStatus.Cancelled or OrderStatus.Rejected or OrderStatus.Expired
            ? null
            : $"Replacement candidate {candidateId} is not proven inactive.";
    }

    /// <summary>
    /// A restored amendment known only by its replacement client reference cannot be cancelled by
    /// broker id, and a gateway that keys replacement chains in process (Robinhood) has lost the
    /// link after a restart, so the ordinary cancel would never reach the possible successor. Run
    /// the gateway's own reference reconciliation first and apply its outcome; once it adopts the
    /// successor, the cancel that follows targets it.
    /// </summary>
    /// <returns>null when the outcome is settled or nothing needs reconciling; otherwise why the
    /// cancellation cannot complete yet.</returns>
    private async Task<string?> ReconcileRetainedReplacementReferenceAsync(string orderId, CancellationToken ct)
    {
        if (_gateway is IExplicitOrderCancellationGateway
            || _gateway is not IBrokerageOrderAmendmentRecoveryGateway recoveryGateway
            || GetPendingAmendmentForRecovery(orderId) is not { CandidateBrokerOrderId: null, CandidateClientOrderId: { Length: > 0 } candidateRef } pending
            || !_amendmentBook.IsRestoredAttempt(orderId, pending)
            || !_orders.TryGetValue(orderId, out var state))
            return null;
        try
        {
            var report = await recoveryGateway.GetAmendmentForRecoveryAsync(orderId, state, pending, ct)
                .ConfigureAwait(false);
            if (report is null || report.ReportType is ExecutionReportType.ModificationPending)
                return $"Replacement {candidateRef} is not proven inactive.";
            await ReconcileRecoveryOrderCoreAsync(report, ct, cancellationAcknowledgement: true).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Replacement reconciliation failed for order {OrderId}", LogSanitizer.Sanitize(orderId));
            return $"Replacement {candidateRef} could not be reconciled before cancellation. Verify it at the broker.";
        }
    }

    private void RememberBrokerOrderId(string localOrderId, ExecutionReport report) =>
        _brokerIdentities.Remember(localOrderId, report);
}
