using Meridian.Contracts.Operations;
using Meridian.Execution.Logging;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Execution;

// Opt-in same-side aggregation of strategy-run market orders on one fund account. Each order is
// admitted in full as its own order first (authority, the run's capital budget, operator controls,
// risk and reservation, registration under its own id and run); only the gateway request is
// combined. See IntentNettingCoordinator for the window and NettedOrderGroup for fill allocation.
public sealed partial class OrderManagementSystem
{
    private readonly SemaphoreSlim _intentNettingStartGate = new(1, 1);
    private IOperationalCaseHistoryStore? _intentNettingHistory;
    private IntentNettingCoordinator? _intentNetting;
    private bool _intentNettingStarted;
    private TimeProvider _intentNettingClock = TimeProvider.System;

    /// <summary>Clock for the netting window. Tests substitute a controllable clock.</summary>
    internal TimeProvider IntentNettingClock
    {
        get => _intentNettingClock;
        init => _intentNettingClock = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>The active netting window, or null when netting is off or unavailable on this host.</summary>
    internal IntentNettingCoordinator? IntentNetting => _intentNetting;

    /// <summary>Every retained netting disposition, oldest first. Empty when netting is off.</summary>
    public async Task<IReadOnlyList<IntentNettingDisposition>> GetIntentNettingDispositionsAsync(CancellationToken ct = default) =>
        _intentNetting is { } netting ? await netting.Journal.ReadDispositionsAsync(ct).ConfigureAwait(false) : [];

    /// <summary>
    /// Decides at construction whether this host can net. Netting needs a durable journal and is
    /// limited to non-brokerage gateways without a broker recovery store: broker order recovery
    /// reconciles each order by its own client id, which the broker never sees for an aggregated
    /// order. Canonical accounting serializes every submission end to end, so it cannot hold one.
    /// </summary>
    private void ConfigureIntentNetting(IOperationalCaseHistoryStore? history, FileBrokerageOrderRecoveryStore? recoveryStore)
    {
        if (!_options.IntentNetting.Enabled)
            return;
        string? unavailable = history is null ? "no durable intent history store is configured"
            : _gateway is IBrokerageGateway || recoveryStore is not null ? "the gateway is a brokerage with broker order recovery"
            : _portfolioState is PaperTradingPortfolio { UsesCanonicalAccounting: true } ? "canonical accounting serializes submissions"
            : null;
        if (unavailable is not null)
        {
            _logger.LogWarning("Intent netting is enabled but stays off on gateway {GatewayId}: {Reason}",
                _gateway.GatewayId, unavailable);
            return;
        }

        _intentNettingHistory = history;
    }

    /// <summary>
    /// After the lifecycle starts, records orders a previous process held in a window that never
    /// resolved as refused, then opens netting. Until it opens, eligible orders route directly,
    /// exactly as without netting, so no new window can be mistaken for an interrupted one. A
    /// failure leaves netting off.
    /// </summary>
    private async Task StartIntentNettingAfterAsync(Task started, CancellationToken ct)
    {
        await started.ConfigureAwait(false);
        await _intentNettingStartGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_intentNettingStarted)
                return;
            _intentNettingStarted = true;
            var coordinator = new IntentNettingCoordinator(_options.IntentNetting, new IntentNettingJournal(_intentNettingHistory),
                new IntentNettingRoute(
                    IsRestricted: () => _operatorControls?.GetSnapshot().CircuitBreaker.IsOpen == true,
                    CheckCombined: CheckCombinedNettingOrderAsync,
                    CheckDispatch: async (request, token) =>
                        (await _admissionPolicy.EvaluateDispatchMarketChecksAsync(request, token).ConfigureAwait(false))?.Reason,
                    Submit: request => _gateway.SubmitOrderAsync(request, CancellationToken.None),
                    CancelByClientOrderId: orderId => _gateway.CancelByIdentifierAsync(
                        new OrderCancellationIdentifier(orderId, OrderCancellationIdentifierKind.ClientOrderId), CancellationToken.None),
                    CheckConnection: CheckNettingOrderConnection),
                _intentNettingClock, _logger);
            try
            {
                var refused = await coordinator.RefuseInterruptedAsync(ct).ConfigureAwait(false);
                if (refused > 0)
                    _logger.LogWarning("Refused {Count} strategy orders held in interrupted netting windows", refused);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                _logger.LogError(ex, "Interrupted netting windows could not be reviewed; intent netting stays off");
                return;
            }

            _intentNetting = coordinator;
        }
        finally
        {
            _intentNettingStartGate.Release();
        }
    }

    private Task ShutdownIntentNettingAsync() => _intentNetting?.ShutdownAsync() ?? Task.CompletedTask;

    /// <summary>
    /// The order as a netting member, or null when it routes directly: only typed strategy-run
    /// orders for a fund account, as Day market orders in whole units with unit sizing.
    /// </summary>
    private IntentNettingMember? TryCreateNettingMember(OrderState state, OrderRequest safeRequest,
        PreparedOrderAdmission prepared, bool usesFaceValue)
    {
        if (_intentNetting is null)
            return null;
        var root = OrderAuthorityResolver.Root(prepared.Authority);
        if (root.Origin != OrderCommandOrigin.StrategyRun || string.IsNullOrWhiteSpace(root.RunId) ||
            safeRequest.FundAccountId is not { } account || account == Guid.Empty)
            return null;
        if (safeRequest.Type != OrderType.Market || safeRequest.TimeInForce != TimeInForce.Day ||
            safeRequest.LimitPrice is not null || safeRequest.StopPrice is not null || safeRequest.TrailPrice is not null ||
            safeRequest.TrailPercent is not null || safeRequest.Legs is { Count: > 0 } || safeRequest.OptionContract is not null ||
            safeRequest.PositionIntent is not null || safeRequest.SessionIntent is not (null or OrderSessionIntent.RegularOnly))
            return null;
        if (safeRequest.Quantity <= 0m || safeRequest.Quantity != decimal.Truncate(safeRequest.Quantity) || usesFaceValue ||
            state.ContractMultiplier != 1m || state.RoutedNotional is not null)
            return null;
        return new IntentNettingMember(state.OrderId, root.RunId!, account, safeRequest with { ClientOrderId = state.OrderId },
            RecheckControls: _operatorControls is null ? null : () => RecheckNettingControls(prepared));
    }

    /// <summary>
    /// The order-connection check a direct dispatch runs last, taken when a held order's window
    /// closes; the refusal keeps the direct dispatch's exact reason text.
    /// </summary>
    private OrderConnectionRefusal? CheckNettingOrderConnection() =>
        _admissionPolicy.EvaluateOrderConnection() is { } refusal
            ? new OrderConnectionRefusal(refusal.ReasonCode ?? IntentNettingReasonCodes.ConnectionClosed,
                refusal.Reason ?? OrderConnectionRefusedReason)
            : null;

    /// <summary>
    /// The dispatch-time operator-control decision, taken again when a held order's window closes.
    /// The order is registered by then, so a close-only reduction is measured with its own quantity
    /// among the working reductions; the recheck can only refuse more, never admit more.
    /// </summary>
    private string? RecheckNettingControls(PreparedOrderAdmission prepared) =>
        _admissionPolicy.EvaluateDispatchControls(prepared) is { IsApproved: false } decision
            ? $"{decision.RejectReason ?? "The operator controls no longer admit the order."} ({decision.RejectCode ?? "OPERATOR_CONTROL_REJECTED"})"
            : null;

    /// <summary>
    /// The checks a combined order must pass as one order; null when it may route as one. Besides
    /// structure, gateway sizing and the brokerage notional limit, the per-order risk rules (notional
    /// ceiling and escalation band, fat-finger size and the rest) see the combined size through the
    /// validator's observation-only pass, which reserves nothing and never trips the breaker. The
    /// members' own working reservations are already in the book that pass measures, so exposure
    /// rules see them twice: the check is conservative, and any refusal (or escalation) routes the
    /// orders on their own, each already admitted. A validator that cannot evaluate without
    /// reserving capacity refuses the combination.
    /// </summary>
    private async Task<string?> CheckCombinedNettingOrderAsync(OrderRequest combined, CancellationToken ct)
    {
        if (!ValidatedOrder.TryCreate(combined, out var validated, out var errors))
            return string.Join(" ", errors.Select(error => error.Message));
        if (!GatewayResolvedOrder.TryResolve(validated, _gateway, out var resolved, out var rejection))
            return rejection ?? "The gateway cannot size the combined order.";
        if (resolved.Sizing is not OrderSizing.Quantity)
            return "The gateway would not route the combined order in units.";
        if (_admissionPolicy.EvaluateBrokerageNotionalLimit(resolved) is { } notionalRefusal)
            return notionalRefusal;
        if (_riskValidator is null)
            return null;
        if (_riskValidator is not IRiskPreviewValidator preview)
            return "The risk validator cannot evaluate the combined order without reserving capacity.";

        var risk = await preview.PreviewResolvedOrderAsync(resolved, ct).ConfigureAwait(false);
        if (risk.IsApproved)
            return null;
        var reason = risk.RejectReason ?? risk.BlockingViolation?.Message ?? "The risk rules refused the combined order.";
        return risk.RequiresApproval
            ? $"The combined order would need governed approval: {reason}"
            : $"The risk rules refused the combined order: {reason}";
    }

    /// <summary>
    /// Fans a combined-order report out to its originating orders. Returns null for any other report.
    /// A member whose client id was since registered again receives nothing, and a report for a
    /// combined order retired from the bounded index is dropped rather than adopted as untracked.
    /// </summary>
    private IReadOnlyCollection<ExecutionReport>? FanOutNettedReport(ExecutionReport report)
    {
        if (_intentNetting is not { } netting)
            return null;
        if (netting.FindGroupForReport(report) is not { } group)
        {
            if (!_orders.ContainsKey(report.ClientOrderId ?? report.OrderId) && netting.IsRetiredCombinedReport(report))
            {
                _logger.LogWarning("Dropped a late report for retired combined netting order {OrderId}; its fills were booked on its members",
                    LogSanitizer.Sanitize(report.ClientOrderId ?? report.OrderId));
                return [];
            }

            return null;
        }

        return [.. netting.Apply(group, report, includeUnchanged: false)
            .Where(member => netting.IsCurrentMember(group, member.Key))
            .Select(member => member.Value)];
    }

    /// <summary>
    /// The cancellation answer for a netted order, or null for an order that is not netted. A held
    /// order is withdrawn from its window and refused unsent, so the cancellation succeeds without
    /// any gateway call. A share of a combined order cannot be cancelled alone; only the kill-switch
    /// sweep cancels the combined order, for every run in it.
    /// </summary>
    private (Func<Task<ExecutionReport>>? Cancel, Func<Task<OrderResult>>? Answer)? ResolveNettedCancellation(
        string orderId, OrderState state, bool sweep, OrderSubmissionAuthority? authority, string? cancelAllIncidentId)
    {
        if (_intentNetting is not { } netting)
            return null;
        if (netting.TryWithdraw(orderId, IntentNettingReasonCodes.CancelledWhileHeld,
                "The order was cancelled while held in its netting window; it was not sent."))
            return (null, () => CancelledWhileHeldAsync(orderId, state, authority, cancelAllIncidentId));
        if (netting.FindGroupForMember(orderId) is not { } group)
            return null;
        if (!sweep)
        {
            var refusal = NettingActionRefused(orderId, state, IntentNettingReasonCodes.MemberActionUnsupported,
                $"The order is part of combined order {group.CombinedOrderId}; only the kill switch can cancel it.");
            return (null, () => Task.FromResult(refusal));
        }

        return (async () =>
        {
            var cancellation = await netting.CancelCombinedAsync(group).ConfigureAwait(false);
            var reports = netting.Apply(group, cancellation, includeUnchanged: true);
            // A fill that raced the cancellation is allocated once, by whichever member's call
            // applies the report first. The other members' shares (and fee shares) are booked here,
            // as the stream fan-out would book them; their own sweep calls then see no new fill.
            foreach (var (memberId, memberReport) in reports)
            {
                if (!string.Equals(memberId, orderId, StringComparison.Ordinal) && memberReport.LastFillQuantity is > 0m &&
                    netting.IsCurrentMember(group, memberId))
                    await ProcessGatewayReportAsync(memberReport, CancellationToken.None).ConfigureAwait(false);
            }

            var member = reports[orderId];
            _logger.LogInformation("Kill-switch sweep cancelled combined order {CombinedOrderId} for netted order {OrderId}",
                group.CombinedOrderId, LogSanitizer.Sanitize(orderId));
            return cancellation.ReportType is ExecutionReportType.CancelRejected
                ? member with { ReportType = ExecutionReportType.CancelRejected, RejectReason = cancellation.RejectReason }
                : member;
        }, null);
    }

    /// <summary>
    /// Completes the cancellation of a held order that was withdrawn unsent: waits (bounded) for
    /// its submission to record the refusal, then reports success, because nothing was routed.
    /// </summary>
    private async Task<OrderResult> CancelledWhileHeldAsync(string orderId, OrderState state,
        OrderSubmissionAuthority? authority, string? cancelAllIncidentId)
    {
        await _dispatchRegistry.WaitForSettledAsync(orderId).ConfigureAwait(false);
        var current = _orders.TryGetValue(orderId, out var latest) ? latest : state;
        _logger.LogInformation("Order {OrderId} was cancelled while held in its netting window; it was never sent",
            LogSanitizer.Sanitize(orderId));
        await _executionAudit.RecordLifecycleAsync(
            action: "OrderCancelled",
            outcome: current.Status.ToString(),
            orderId: orderId,
            state: current,
            report: null,
            message: $"Withdrawn from its netting window before dispatch ({IntentNettingReasonCodes.CancelledWhileHeld}).",
            ct: CancellationToken.None,
            authority: authority,
            cancelAllIncidentId: cancelAllIncidentId).ConfigureAwait(false);
        return new OrderResult { Success = true, OrderId = orderId, OrderState = current };
    }

    private OrderResult? RefuseNettedModification(string orderId) =>
        _intentNetting is { } netting && (netting.IsHeld(orderId) || netting.FindGroupForMember(orderId) is not null)
            ? NettingActionRefused(orderId, _orders.TryGetValue(orderId, out var state) ? state : null,
                IntentNettingReasonCodes.MemberActionUnsupported,
                "A netted order cannot be amended on its own.")
            : null;

    private static OrderResult NettingActionRefused(string orderId, OrderState? state, string code, string reason) => new()
    {
        Success = false,
        OrderId = orderId,
        OrderState = state,
        ErrorMessage = $"{reason} ({code})"
    };
}
