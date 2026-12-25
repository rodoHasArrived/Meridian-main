using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using static Meridian.Execution.OrderManagement.OrderAuditMetadata;
using static Meridian.Execution.OrderManagement.OrderRiskSizingPolicy;
using static Meridian.Execution.OrderManagement.OrderAmendmentBook;

namespace Meridian.Execution;

public sealed partial class OrderManagementSystem
{
    private readonly OrderAmendmentBook _amendmentBook;

    /// <inheritdoc />
    public async Task<OrderResult> ModifyOrderAsync(string orderId, OrderModification modification, CancellationToken ct = default)
    {
        using var operation = EnterOperation();

        if (RefuseNettedModification(orderId) is { } nettedRefusal)
            return nettedRefusal;

        if (_portfolioState is PaperTradingPortfolio { UsesCanonicalAccounting: true })
            return new OrderResult
            {
                Success = false,
                OrderId = orderId,
                ErrorMessage = "Canonical accounting supports immediate synthetic fills only; order amendments require a separate reviewed mode."
            };

        if (!_orders.TryGetValue(orderId, out var state))
        {
            await _executionAudit.RecordLifecycleAsync(
                action: "OrderModifyRejected",
                outcome: "Rejected",
                orderId: orderId,
                state: null,
                report: null,
                message: "Order not found",
                ct: ct).ConfigureAwait(false);

            return new OrderResult { Success = false, OrderId = orderId, ErrorMessage = "Order not found" };
        }
        if (_amendmentBook.Contains(orderId) || OrderStatusFacts.IsTerminal(state.Status))
            return new OrderResult
            {
                Success = false,
                OrderId = orderId,
                OrderState = state,
                ErrorMessage = "The order is terminal or an earlier amendment requires broker reconciliation."
            };

        // Malformed terms must be refused before a pending amendment is created and persisted:
        // a retained zero quantity would poison the recovery store and every later restart.
        if (DescribeInvalidModification(state, modification) is { } invalid)
        {
            await _executionAudit.RecordLifecycleAsync(
                action: "OrderModifyRejected",
                outcome: "Rejected",
                orderId: orderId,
                state: state,
                report: null,
                message: invalid,
                ct: ct).ConfigureAwait(false);
            return new OrderResult { Success = false, OrderId = orderId, OrderState = state, ErrorMessage = invalid };
        }

        if (EvaluateAmendmentConnection(state, modification) is { } connectionRefusal)
        {
            await _executionAudit.RecordLifecycleAsync(
                action: "OrderModifyRejected",
                outcome: "Rejected",
                orderId: orderId,
                state: state,
                report: null,
                message: connectionRefusal,
                ct: ct).ConfigureAwait(false);
            return new OrderResult { Success = false, OrderId = orderId, OrderState = state, ErrorMessage = connectionRefusal };
        }

        // Persisted with the pending amendment before dispatch; see BeginOrderAmendmentAsync.
        if (_gateway is IPreassignedReplacementReferenceGateway && string.IsNullOrWhiteSpace(modification.ReplacementClientOrderId))
            modification = modification with { ReplacementClientOrderId = Guid.NewGuid().ToString("N") };

        // A quantity increase or any supplied limit/stop price is a new risk decision. Notional
        // increases are not the only dangerous direction: lowering a sell limit or a buy stop can
        // move an accepted order straight through the market. Validation and the amended
        // reservation run under the same gate as placement so neither exposure nor price controls
        // can be bypassed through modification.
        OrderState? speculativeReservation = null;
        RiskValidationResult? amendmentDecision = null;
        var amendmentDispatchAttempted = false;
        IReadOnlyList<string>? amendmentWarnings = null;
        if (RequiresRiskRevalidation(state, modification))
        {
            var gate = await ReserveAmendedExposureAsync(orderId, state, modification, ct).ConfigureAwait(false);
            amendmentWarnings = gate.Warnings;
            if (gate.Refusal is not null)
            {
                await _executionAudit.RecordLifecycleAsync(
                    action: "OrderModifyRejected",
                    outcome: "Rejected",
                    orderId: orderId,
                    state: state,
                    report: null,
                    message: gate.Refusal,
                    metadata: BuildOrderModificationAuditMetadata(modification, state, report: null, amendmentWarnings, gate.RiskDecision),
                    ct: ct).ConfigureAwait(false);

                return new OrderResult
                {
                    Success = false,
                    OrderId = orderId,
                    OrderState = state,
                    ErrorMessage = gate.Refusal,
                    RiskWarnings = amendmentWarnings
                };
            }

            speculativeReservation = gate.Reservation;
            amendmentDecision = gate.RiskDecision;
        }

        ExecutionReport report;
        PendingOrderAmendment? amendment = null;
        Meridian.Contracts.DataQuality.ProviderDisagreementLookup? providerDispute = null;
        try
        {
            // Display-first, as for a new order's Dispatch: the disagreement in force at the
            // replacement send is recorded and never consulted by admission or routing.
            providerDispute = CaptureProviderDispute(state.Symbol, "Replace");
            await RecordJournalOperationAsync(state, "ReplaceIntent", ct, modification, providerDispute: providerDispute).ConfigureAwait(false);
            amendment = await BeginOrderAmendmentAsync(orderId, state, modification, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (RequiresRiskRevalidation(state, modification))
            {
                var dispatchProbe = BuildAmendmentProbe(state, modification);
                if (await _admissionPolicy.EvaluateDispatchMarketChecksAsync(dispatchProbe, ct).ConfigureAwait(false) is { } marketRefusal)
                    throw new BrokerageRequestNotSentException(marketRefusal.Reason ?? "Current market conditions do not allow replacement dispatch.");
            }
            var replacement = BuildAmendedRequest(state, modification);
            var identifier = _brokerIdentities.TryGetActiveId(orderId, out var brokerOrderId)
                ? new OrderCancellationIdentifier(brokerOrderId, OrderCancellationIdentifierKind.BrokerOrderId)
                : new OrderCancellationIdentifier(orderId, OrderCancellationIdentifierKind.ClientOrderId);
            if (_admissionPolicy.UsesLiveStrategyAuthorization)
            {
                if (_gateway is not IGuardedOrderModificationGateway guarded)
                    throw new BrokerageRequestNotSentException("This gateway does not support live authorization at the replacement send. Cancel and submit an authorized new order.");
                report = await guarded.ModifyOrderAsync(identifier, modification, async sendToken =>
                {
                    if (await _admissionPolicy.EvaluateReplacementAuthorityAsync(state, replacement, sendToken).ConfigureAwait(false) is { } refusal)
                        throw new BrokerageRequestNotSentException(refusal.Reason ?? "Live replacement authority was withdrawn.");

                    var authorization = await _admissionPolicy.AcquireLiveStrategyAuthorizationAsync(
                        replacement, state.RunId, state.StrategyArtifactId, resolved: null, sendToken, orderId: state.OrderId).ConfigureAwait(false);
                    if (authorization.Refusal is { } reason)
                    {
                        var reasonCode = authorization.ReasonCode;
                        await authorization.DisposeAsync().ConfigureAwait(false);
                        throw new BrokerageRequestNotSentException(reason) { ReasonCode = reasonCode };
                    }
                    if (EvaluateAmendmentConnection(state, modification) is { } sendRefusal)
                    {
                        await authorization.DisposeAsync().ConfigureAwait(false);
                        throw new BrokerageRequestNotSentException(sendRefusal);
                    }
                    amendmentDispatchAttempted = true;
                    return authorization;
                }, ct).ConfigureAwait(false);
            }
            else
            {
                if (EvaluateAmendmentConnection(state, modification) is { } dispatchRefusal)
                    throw new BrokerageRequestNotSentException(dispatchRefusal);
                amendmentDispatchAttempted = true;
                report = _gateway is IExplicitOrderModificationGateway explicitModification
                    ? await explicitModification.ModifyOrderAsync(identifier, modification, ct).ConfigureAwait(false)
                    : await _gateway.ModifyOrderAsync(orderId, modification, ct).ConfigureAwait(false);
            }
            // The operation itself proves which local order this replacement belongs to.
            report = report with { ClientOrderId = orderId };
        }
        catch (BrokerageRequestNotSentException notSent)
        {
            // The gateway proved it failed before sending anything to the venue, so the
            // amendment was never dispatched: release every reservation and reject normally.
            SettleRiskReservations(amendmentDecision, commit: false, orderId);
            if (amendment is not null)
                await AbandonOrderAmendmentAsync(orderId, amendment).ConfigureAwait(false);
            RollBackSpeculativeReservation(orderId, speculativeReservation, state);
            var rejectedState = _orders.TryGetValue(orderId, out var currentOrder) ? currentOrder : state;
            await _executionAudit.RecordLifecycleAsync(
                action: "OrderModifyRejected",
                outcome: "Rejected",
                orderId: orderId,
                state: rejectedState,
                report: null,
                message: notSent.Message,
                metadata: BuildOrderModificationAuditMetadata(modification, rejectedState, report: null, amendmentWarnings, amendmentDecision),
                ct: CancellationToken.None).ConfigureAwait(false);

            return new OrderResult
            {
                Success = false,
                OrderId = orderId,
                OrderState = rejectedState,
                ErrorMessage = notSent.Message,
                RiskWarnings = amendmentWarnings,
                AuthorityDecision = notSent.ReasonCode is { } notSentCode && rejectedState.Origin is { } origin
                    ? new AuthorityDecisionSummary(origin, IsAuthorized: false, notSentCode, notSent.Message,
                        Checkpoint: "dispatch", ReadinessSnapshotVersion: null, PromotionAuditReference: null)
                    : null
            };
        }
        catch
        {
            // The gateway never accepted the amendment: the speculative reservation must
            // not outlive the attempt, or the order table and every exposure snapshot
            // would keep reserving a size the broker does not hold.
            //
            // The rate slot follows the placement path's rule rather than the state
            // reservation's: a modify that threw after dispatch may still have reached the venue,
            // so it is committed. Over-counting a rate window is the safe direction.
            // Cancellation after the gateway call began is ambiguous, not pre-dispatch. Gateways
            // that send and then await acknowledgement on the same token — the brokerage adapter
            // does — cancel while the venue already holds the amended exposure. The only proof of
            // pre-dispatch is the check before the call, which throws before the flag is set.
            SettleRiskReservations(amendmentDecision, commit: amendmentDispatchAttempted, orderId);
            if (!amendmentDispatchAttempted)
            {
                if (amendment is not null)
                    await AbandonOrderAmendmentAsync(orderId, amendment).ConfigureAwait(false);
                RollBackSpeculativeReservation(orderId, speculativeReservation, state);
            }
            else
            {
                MarkBrokerageRecoveryRequired(orderId);
                await RecordJournalOperationAsync(state, "ReplaceOutcomeUnconfirmed", CancellationToken.None, modification,
                    "Replacement acknowledgement unavailable. Reconcile predecessor and candidate identities before retrying.").ConfigureAwait(false);
            }
            throw;
        }

        if (report.ReportType is ExecutionReportType.ModificationPending)
        {
            SettleRiskReservations(amendmentDecision, commit: true, orderId);
            var resolvedOutcome = await ProcessPendingAmendmentReportAsync(orderId, amendment, report).ConfigureAwait(false);
            if (resolvedOutcome is { } confirmed)
            {
                // The live report stream resolved the amendment before this pending answer was
                // applied. Report that authoritative outcome rather than an uncertain one.
                var resolvedState = _orders.TryGetValue(orderId, out var resolvedOrder) ? resolvedOrder : state;
                await _executionAudit.RecordLifecycleAsync(
                    action: confirmed ? "OrderModified" : "OrderModifyRejected",
                    outcome: resolvedState.Status.ToString(),
                    orderId: orderId,
                    state: resolvedState,
                    report: report,
                    message: confirmed ? null : "Broker kept the original order terms.",
                    metadata: WithProviderDispute(BuildOrderModificationAuditMetadata(modification, resolvedState, report, amendmentWarnings), providerDispute?.Evidence),
                    ct: CancellationToken.None).ConfigureAwait(false);
                return new OrderResult
                {
                    Success = confirmed,
                    OrderId = orderId,
                    OrderState = resolvedState,
                    ErrorMessage = confirmed ? null : "Modify request rejected",
                    RiskWarnings = amendmentWarnings
                };
            }
            var pending = _orders.TryGetValue(orderId, out var retained) ? retained : state;
            await _executionAudit.RecordLifecycleAsync("OrderModifyPending", "RecoveryRequired", orderId,
                pending, report, report.RejectReason ?? "Amendment outcome requires broker reconciliation.",
                ct: CancellationToken.None).ConfigureAwait(false);
            return new OrderResult
            {
                Success = false,
                OrderId = orderId,
                OrderState = pending,
                ErrorMessage = report.RejectReason ?? "Amendment outcome requires broker reconciliation.",
                RiskWarnings = amendmentWarnings
            };
        }

        if (report.OrderStatus is OrderStatus.Rejected || report.ReportType is ExecutionReportType.ModificationRejected)
        {
            // The broker refused the amendment outright, so nothing routed.
            SettleRiskReservations(amendmentDecision, commit: false, orderId);
            if (report.ReportType is not ExecutionReportType.ModificationRejected)
                report = report with
                {
                    ReportType = ExecutionReportType.ModificationRejected,
                    OrderStatus = state.Status,
                    Symbol = state.Symbol,
                    Side = state.Side
                };
            await ProcessGatewayReportAsync(report, CancellationToken.None, amendment.Original.Quantity).ConfigureAwait(false);
            var observedState = _orders.TryGetValue(orderId, out var current) ? current : state;
            // Do not apply a rejected modify to order state: ApplyReport would let the terminal
            // Rejected overwrite a completed Filled/Cancelled order, and returning Success would
            // misreport that overwrite as a successful modify. Mirror the cancel path and fail.
            await _executionAudit.RecordLifecycleAsync(
                action: "OrderModifyRejected",
                outcome: report.OrderStatus.ToString(),
                orderId: orderId,
                state: observedState,
                report: report,
                message: report.RejectReason ?? "Modify request rejected",
                // The replacement was sent, so the dispute recorded on its ReplaceIntent applies here too.
                metadata: WithProviderDispute(BuildOrderModificationAuditMetadata(modification, state, report, amendmentWarnings), providerDispute?.Evidence),
                ct: ct).ConfigureAwait(false);

            return new OrderResult
            {
                Success = false,
                OrderId = orderId,
                OrderState = observedState,
                ErrorMessage = report.RejectReason ?? "Modify request rejected"
            };
        }

        // The amendment reached the venue and was accepted, so its capacity is spent.
        SettleRiskReservations(amendmentDecision, commit: true, orderId);

        // The gateway report stream is not an authorization channel. Only this locally
        // initiated modification may change the quantity cap, and it may do so only to
        // the quantity the caller requested; never to a gateway-supplied quantity.
        await ProcessGatewayReportAsync(report, CancellationToken.None, amendment.Proposed.Quantity).ConfigureAwait(false);
        var updated = _orders.TryGetValue(orderId, out var amendedState) ? amendedState : state;
        await RecordSessionOrderUpdateAsync(updated.PaperSessionId, updated, ct).ConfigureAwait(false);
        await _executionAudit.RecordLifecycleAsync(
            action: "OrderModified",
            outcome: updated.Status.ToString(),
            orderId: orderId,
            state: updated,
            report: report,
            message: report.RejectReason,
            metadata: WithProviderDispute(BuildOrderModificationAuditMetadata(modification, updated, report, amendmentWarnings), providerDispute?.Evidence),
            ct: ct).ConfigureAwait(false);

        // Warnings raised while approving the amendment describe the exposure the caller
        // now holds, so they travel with the accepted result — not only with a refusal.
        return new OrderResult
        {
            Success = !_amendmentBook.Contains(orderId),
            OrderId = orderId,
            OrderState = updated,
            RiskWarnings = amendmentWarnings
        };
    }


    /// <summary>
    /// A turned-off broker connection accepts only an amendment that purely reduces the order. Any
    /// price or trail change can fill the order sooner, so it needs an enabled connection. A smaller
    /// quantity sent with the price the order already has changes no price.
    /// </summary>
    private string? EvaluateAmendmentConnection(OrderState state, OrderModification modification)
    {
        var changes = modification.NewQuantity is { } quantity && quantity < state.Quantity
            ? modification with
            {
                NewLimitPrice = modification.NewLimitPrice == state.LimitPrice ? null : modification.NewLimitPrice,
                NewStopPrice = modification.NewStopPrice == state.StopPrice ? null : modification.NewStopPrice
            }
            : modification;
        return !RequiresRiskRevalidation(state, changes) && changes.NewTrail is null
            ? null
            : _admissionPolicy.EvaluateOrderConnection() is { } refusal
                ? $"{refusal.Reason} Only a smaller quantity is accepted for a working order while new orders are stopped."
                : null;
    }

    private ExecutionReport NormalizeBrokerOrderIdentity(ExecutionReport report) =>
        _brokerIdentities.Normalize(report, orderId => _orders.TryGetValue(orderId, out var state) ? state : null);

    private string[] GetBrokerOrderAliases(string localId) => _brokerIdentities.GetAliases(localId);
}
