using System.Collections.Concurrent;
using System.Threading.Channels;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Execution.Events;
using Meridian.Execution.Logging;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.FSharp.Trading;
using Microsoft.Extensions.Logging;

using static Meridian.Execution.OrderManagement.OrderAuditMetadata;
using static Meridian.Execution.OrderManagement.OrderRiskSizingPolicy;

namespace Meridian.Execution;

/// <summary>
/// Central Order Management System (OMS). Coordinates order lifecycle between
/// strategies, risk checks, and execution gateways. Uses bounded channels
/// for backpressure-aware execution event processing.
/// </summary>
[ImplementsAdr("ADR-013", "Uses bounded channels for execution event pipeline")]
public sealed partial class OrderManagementSystem : IOrderManager, IOrderIntentSubmitter, IOrderManagementLifecycle, IDisposable, IAsyncDisposable
{
    // A second quote can fill the balance before the first slice has been journaled.
    // Preserve per-order economics when the report pump outruns the submit acknowledgement.
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _paperSubmissions = new(StringComparer.Ordinal);
    private readonly OrderStateTable _orders = new();
    private readonly IExecutionGateway _gateway;
    private readonly OrderIntentJournal? _intentJournal;
    private readonly OrderFillProcessor _fillProcessor;
    private readonly OrderExecutionAudit _executionAudit;
    private readonly AccountingHandoffCoordinator _accountingHandoff;
    private readonly ExecutionReportHub _executionReportHub;
    private readonly ExecutionFailureState _executionFailureState;
    private readonly OrderManagementLifecycleCoordinator _lifecycle;
    private readonly OrderAdmissionPolicy _admissionPolicy;
    private readonly BrokerageOrderRecoveryJournal _recoveryJournal;
    private readonly OrderBrokerIdentityIndex _brokerIdentities = new();
    private readonly IRiskValidator? _riskValidator;
    private readonly ExecutionJournal? _journal;
    private readonly IOrderMarketReferenceSource? _marketReferences;
    private readonly IOrderInstrumentCoverageSource? _instrumentCoverage;
    private readonly ExecutionOperatorControlService? _operatorControls;
    private readonly ExecutionAuditTrailService? _auditTrail;
    private readonly OrderApprovalReservations _approvalReservations;
    private readonly OrderDispatchRegistry _dispatchRegistry;
    private readonly BrokerOrderSweep _brokerOrderSweep;
    private readonly Meridian.Execution.Models.IPortfolioState? _portfolioState;
    private readonly PaperSessionPersistenceService? _sessionPersistence;
    internal bool BindNativePaperSessions { get; init; }
    private readonly BrokerageConfiguration? _brokerageConfiguration;
    private readonly OrderManagementSystemOptions _options;
    private readonly ILogger<OrderManagementSystem> _logger;
    // Serializes pre-trade risk validation with the registration that reserves the order's
    // exposure. Without it, concurrent submissions each evaluate against the same
    // pre-order book and can collectively breach a ceiling none of them breaches alone.
    private readonly SemaphoreSlim _preTradeReservationGate = new(1, 1);
    private readonly RiskEscalationQueueService? _escalationQueue;
    // Canonical immediate fills reserve cash and units until the portfolio has actually applied
    // the gateway acknowledgement, rather than merely until the order becomes visible.
    private readonly SemaphoreSlim _canonicalSubmissionGate = new(1, 1);
    private static readonly TimeSpan InitialReportStreamRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxReportStreamRetryDelay = TimeSpan.FromSeconds(60);

    /// <summary>Retains the original CLR constructor for already-compiled execution hosts.</summary>
    public OrderManagementSystem(IExecutionGateway gateway, ILogger<OrderManagementSystem> logger,
        IRiskValidator? riskValidator, ISecurityMasterGate? securityMasterGate,
        ExecutionOperatorControlService? operatorControls, ExecutionAuditTrailService? auditTrail,
        Meridian.Execution.Models.IPortfolioState? portfolioState, PaperSessionPersistenceService? sessionPersistence,
        BrokerageConfiguration? brokerageConfiguration, ILiveOrderReadinessGate? liveOrderReadinessGate,
        OrderManagementSystemOptions? options, ITradeEventPublisher? tradeEventPublisher,
        ITradeFillHandoffFailureStore? tradeFillHandoffFailureStore, RiskEscalationQueueService? escalationQueue,
        FileBrokerageOrderRecoveryStore? recoveryStore)
        : this(gateway, logger, riskValidator, securityMasterGate, operatorControls, auditTrail, portfolioState,
            sessionPersistence, brokerageConfiguration, liveOrderReadinessGate, options, tradeEventPublisher,
            tradeFillHandoffFailureStore, escalationQueue, recoveryStore, null, null, null, null)
    { }

    public OrderManagementSystem(
        IExecutionGateway gateway,
        ILogger<OrderManagementSystem> logger,
        IRiskValidator? riskValidator = null,
        ISecurityMasterGate? securityMasterGate = null,
        ExecutionOperatorControlService? operatorControls = null,
        ExecutionAuditTrailService? auditTrail = null,
        Meridian.Execution.Models.IPortfolioState? portfolioState = null,
        PaperSessionPersistenceService? sessionPersistence = null,
        BrokerageConfiguration? brokerageConfiguration = null,
        ILiveOrderReadinessGate? liveOrderReadinessGate = null,
        OrderManagementSystemOptions? options = null,
        ITradeEventPublisher? tradeEventPublisher = null,
        ITradeFillHandoffFailureStore? tradeFillHandoffFailureStore = null,
        RiskEscalationQueueService? escalationQueue = null,
        FileBrokerageOrderRecoveryStore? recoveryStore = null,
        IOrderSessionPolicy? sessionPolicy = null,
        ExecutionJournal? journal = null,
        IOrderMarketReferenceSource? marketReferences = null,
        IOrderInstrumentCoverageSource? instrumentCoverage = null,
        IStrategyRunAuthoritySource? strategyRunAuthority = null,
        OrderAuthorityOptions? authorityOptions = null,
        IOperationalCaseHistoryStore? orderIntentHistory = null,
        ILiveStrategyOrderAuthorization? liveStrategyAuthorization = null,
        IOrderAccountPermissionSource? accountPermissions = null,
        IOrderConnectionAuthority? orderConnections = null)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _intentJournal = orderIntentHistory is null ? null : new OrderIntentJournal(orderIntentHistory);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _riskValidator = riskValidator;
        _journal = journal;
        _marketReferences = marketReferences;
        _instrumentCoverage = instrumentCoverage;
        _operatorControls = operatorControls;

        _auditTrail = auditTrail;
        _approvalReservations = new OrderApprovalReservations(escalationQueue, logger);
        _escalationQueue = escalationQueue;
        _portfolioState = portfolioState;
        _sessionPersistence = sessionPersistence;
        _recoveryJournal = new BrokerageOrderRecoveryJournal(recoveryStore);
        _brokerageConfiguration = brokerageConfiguration;
        _options = options ?? new OrderManagementSystemOptions();
        if (portfolioState is PaperTradingPortfolio { UsesCanonicalAccounting: true })
        {
            if (gateway is not PaperTradingGateway synthetic
                || tradeEventPublisher is not IScopedTradeEventPublisher { ScopeIdentity.AccountingProtocolVersion: 2 })
                throw new InvalidOperationException("Canonical paper execution requires its exact v2 accounting publisher and in-process synthetic gateway.");
            synthetic.EnableCanonicalSyntheticPricing();
        }
        _accountingHandoff = new AccountingHandoffCoordinator(
            ScopedPaperBook is null ? tradeEventPublisher : null, tradeFillHandoffFailureStore, logger);
        if (_options.RequireProductionSafetyDependencies)
        {
            if (_riskValidator is null)
                throw new InvalidOperationException("Production OMS requires a pre-trade risk validator.");
            if (_portfolioState is null)
                throw new InvalidOperationException("Production OMS requires authoritative portfolio position state.");
            if (_operatorControls is null)
                throw new InvalidOperationException("Production OMS requires durable operator controls.");
        }
        _admissionPolicy = new OrderAdmissionPolicy(
            gateway, logger, brokerageConfiguration, securityMasterGate,
            operatorControls, liveOrderReadinessGate, portfolioState, sessionPolicy, marketReferences, instrumentCoverage,
            runAuthority: strategyRunAuthority, authorityOptions: authorityOptions,
            liveStrategyAuthorization: liveStrategyAuthorization,
            requireLiveStrategyAuthorization: _options.RequireProductionSafetyDependencies, accountPermissions: accountPermissions,
            orderConnections: orderConnections);
        _executionFailureState = new ExecutionFailureState(logger);
        _executionReportHub = new ExecutionReportHub(_options, () => gateway.GatewayId, auditTrail, logger, _executionFailureState);
        _executionAudit = new OrderExecutionAudit(auditTrail, () => gateway.GatewayId, logger);
        _dispatchRegistry = new OrderDispatchRegistry(_options.ValidatedCancelAllInFlightSettleTimeout, logger);
        _brokerOrderSweep = new BrokerOrderSweep(gateway, _brokerIdentities, _executionAudit, logger);
        _amendmentBook = new OrderAmendmentBook(_orders);
        _fillProcessor = new OrderFillProcessor(
            new OrderFillContext(_orders,
                tradeEventPublisher is IScopedTradeEventPublisher scopedPublisher && scopedPublisher.ScopeIdentity.AccountingProtocolVersion == 2,
                gateway is PaperTradingGateway),
            portfolioState, sessionPersistence, _accountingHandoff, _executionReportHub, _executionAudit, logger, _intentJournal);
        _lifecycle = new OrderManagementLifecycleCoordinator(
            PumpGatewayExecutionReportsAsync, _accountingHandoff, _executionReportHub,
            _executionFailureState, operatorControls, ResolveWorkingReductionQuantity,
            prepareStart: gateway is PaperTradingGateway && journal is not null && !_recoveryJournal.HasStore
                ? ct => RecoverPaperInterruptionsAsync(journal, ct) : null);

        RestoreBrokerageOrders();
        RehydrateParkedOrderReservations();

        // Construction restores identity evidence but performs no background work.
        // The lifecycle owner starts report intake before admitting order operations.
    }

    /// <inheritdoc />
    /// <remarks>Legacy entry point: identity comes from request metadata (unattributed authority).</remarks>
    public Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken ct = default) =>
        SubmitWithoutIntentAsync(request, authority: null, ct);

    /// <inheritdoc />
    public Task<OrderResult> SubmitAsync(OrderSubmitCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return SubmitWithoutIntentAsync(OrderAuthorityMetadata.Bind(command.Order, command.Authority), command.Authority, ct);
    }

    /// <summary>
    /// The authority to retain with this order's journal, audit, and parked escalation. Only typed
    /// authority is retained; untyped orders keep their pre-existing records unchanged.
    /// </summary>
    private static OrderSubmissionAuthorityRecord? RetainedAuthority(PreparedOrderAdmission prepared) =>
        prepared.Authority.Origin == OrderCommandOrigin.Unattributed ? null : prepared.Authority.ToRecord();

    private async Task<OrderResult> PlaceOrderSerializedAsync(
        OrderRequest request,
        OrderSubmissionAuthority? authority,
        CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        OrderResult result;
        if (_portfolioState is not PaperTradingPortfolio { UsesCanonicalAccounting: true })
        {
            result = await PlaceOrderCoreAsync(request, authority, ct).ConfigureAwait(false);
        }
        else
        {
            await _canonicalSubmissionGate.WaitAsync(ct).ConfigureAwait(false);
            try
            { result = await PlaceOrderCoreAsync(request, authority, ct).ConfigureAwait(false); }
            finally { _canonicalSubmissionGate.Release(); }
        }

        Services.OrderSubmissionMetrics.Observe(result.Success, started);

        // A typed submission that routed passed authority at preflight and again at dispatch.
        return authority is not null && result.Success && result.AuthorityDecision is null
            ? result with
            {
                AuthorityDecision = new AuthorityDecisionSummary(authority.Origin, IsAuthorized: true, ReasonCode: null,
                    Reason: null, Checkpoint: "dispatch", ReadinessSnapshotVersion: null, PromotionAuditReference: null)
            }
            : result;
    }

    private async Task<OrderResult> PlaceOrderCoreAsync(
        OrderRequest request,
        OrderSubmissionAuthority? authority,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        OrderManagementLifecycleCoordinator.OperationLease operation;
        try
        {
            operation = EnterOperation();
        }
        catch (InvalidOperationException ex)
        {
            OrderSubmissionRefusal.MarkBeforeDispatch(ex);
            throw;
        }
        using var operationLease = operation;

        var orderId = request.ClientOrderId ?? GenerateOrderId();
        Guid? journalAttemptId = _journal is null ? null : Guid.NewGuid();
        var prepared = _admissionPolicy.Prepare(request, orderId, authority);
        request = prepared.Request;
        var safeRequest = prepared.SafeRequest;
        var brokerName = prepared.BrokerName;
        var actor = prepared.Actor;
        var correlationId = prepared.CorrelationId;
        var runId = prepared.RunId;
        var sessionId = BindNativePaperSessions ? null : prepared.SessionId;
        // Whatever this attempt still has waiting in the journal is on disk before the caller hears back.
        await using var journalAttempt = new JournalAttempt(this, orderId, journalAttemptId);
        var deferIntent = CanDeferIntent(prepared);
        var usePaperClaim = journalAttemptId.HasValue && _gateway is PaperTradingGateway;
        var claimedTicket = usePaperClaim && prepared.Authority.Origin == OrderCommandOrigin.OperatorTicket;
        if (claimedTicket && await ClaimPaperTicketAsync(safeRequest, journalAttemptId!.Value,
                prepared.Authority.ToRecord(), ct).ConfigureAwait(false) is { } receipt)
            return receipt;

        // A duplicate client order id must never reach the state table or the gateway: every
        // downstream write in this method (including gate rejections) keys on orderId, so a
        // replayed or colliding id would overwrite the tracked state (fills, status history)
        // of the order already working under that id.
        if (request.ClientOrderId is not null
            && (_recoveryJournal.IsDispatched(orderId)
                || (_orders.TryGetValue(orderId, out var existingOrder) && !OrderStatusFacts.IsTerminal(existingOrder.Status))
                || IsReservedByLiveEscalation(orderId, request)))
        {
            return await RejectDuplicateClientOrderIdAsync(
                orderId,
                safeRequest,
                actor,
                brokerName,
                runId,
                correlationId,
                ct,
                journalAttemptId).ConfigureAwait(false);
        }

        if (usePaperClaim && !claimedTicket)
        {
            if (await ClaimPaperIntentAsync(safeRequest, journalAttemptId!.Value, RetainedAuthority(prepared), deferIntent, ct).ConfigureAwait(false) is not null)
                return await RejectDuplicateClientOrderIdAsync(orderId, safeRequest, actor, brokerName, runId,
                    correlationId, ct, journalAttemptId).ConfigureAwait(false);
        }
        else if (!claimedTicket)
            await RecordJournalIntentAsync(safeRequest, "Intent", journalAttemptId, ct, RetainedAuthority(prepared), deferIntent).ConfigureAwait(false);
        var admission = await _admissionPolicy.EvaluatePreflightAsync(prepared, ct,
            allowPermissionEscalation: _escalationQueue is not null).ConfigureAwait(false);
        if (admission.Refusal is { } refusal)
        {
            return await RejectOrderAsync(
                orderId, safeRequest, actor, brokerName, runId, correlationId,
                refusal.Reason, sessionId, ct,
                rejectionSource: refusal.Source,
                reasonCode: refusal.ReasonCode,
                metadata: refusal.Metadata,
                journalAttemptId: journalAttemptId, authority: prepared.Authority).ConfigureAwait(false);
        }
        var usesFaceValuePercentageOfPar = admission.UsesFaceValuePercentageOfPar;
        var resolvedOrder = admission.ResolvedOrder
            ?? throw new InvalidOperationException("Approved admission must carry a gateway-resolved order.");
        safeRequest = resolvedOrder.Request;
        var liveOrderReadinessDecision = admission.LiveReadinessDecision;
        var operatorControlDecision = admission.OperatorControlDecision;

        IReadOnlyList<string>? riskWarnings = admission.PermissionWarning is { } warning ? [warning] : null;
        string? consumedApprovalId = null;
        RiskEscalationEntry? permissionRelease = null;

        // Capacity a stateful rule reserved to admit this order, owned by this method from the
        // moment the gate approves until exactly one settlement below. Null when no validator ran
        // or the order never passed the gate; a non-approved decision releases its own capacity
        // inside the validator, so only the approved path reaches here holding anything.
        RiskValidationResult? riskDecision = null;
        var dispatchAttempted = false;
        ExecutionJournalEntry? unconfirmedDispatch = null;
        OrderState orderState;

        // Held from the moment this order becomes visible in the tracked table until the
        // gateway has acknowledged (or refused) it, so a kill-switch sweep started in between
        // waits for the acknowledgement instead of racing it. Disposed on every exit path.
        using var dispatchLease = _dispatchRegistry.CreateLease();

        // Pre-trade risk check. Validation and the registration that reserves this order's
        // exposure happen under one gate so a concurrent order cannot slip through against
        // the same pre-order snapshot.
        await _preTradeReservationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another submission can finish parking this id while this one awaits preflight.
            // The durable approval must still reserve it before this request can enter risk.
            if (IsReservedByLiveEscalation(orderId, request))
                return await RejectDuplicateClientOrderIdAsync(orderId, safeRequest, actor, brokerName, runId,
                    correlationId, ct, journalAttemptId).ConfigureAwait(false);

            var brokerageLimitRefusal = await EvaluateBrokerageAdmissionLimitsAsync(resolvedOrder, ct).ConfigureAwait(false);
            if (brokerageLimitRefusal is not null)
            {
                return await RejectOrderAsync(
                    orderId, safeRequest, actor, brokerName, runId, correlationId,
                    brokerageLimitRefusal, sessionId, ct,
                    rejectionSource: "brokerage admission limits",
                    reasonCode: "BROKERAGE_LIMIT_REJECTED",
                    journalAttemptId: journalAttemptId, authority: prepared.Authority).ConfigureAwait(false);
            }

            var releaseClaim = _escalationQueue?.GetClaimedRelease(safeRequest, prepared.Authority);
            if (_riskValidator is not null)
            {
                // A rule that parks this order retains its typed authority in the same durable
                // write as the escalation entry (see RiskEscalationQueueService.StageAuthority).
                using var stagedAuthority = RetainedAuthority(prepared) is { } authorityToStage && _escalationQueue is not null
                    ? _escalationQueue.StageAuthority(orderId, authorityToStage)
                    : null;
                var riskResult = await ValidateRiskAsync(_riskValidator, resolvedOrder, journalAttemptId, ct).ConfigureAwait(false);
                riskDecision = riskResult;
                if (!riskResult.IsApproved)
                {
                    // Settled here rather than relying on CompositeRiskValidator releasing its own
                    // capacity before returning. The public contract says a normal return transfers
                    // ownership and the caller settles every path, so an alternate IRiskValidator
                    // may hand back a rejected result still holding slots. Rolling back is safe
                    // either way: settlement is idempotent, and the built-in validator returns an
                    // empty set on this path.
                    SettleRiskReservations(riskResult, commit: false, orderId);

                    // A parked escalation is not a rejection: the order awaits a governed
                    // approval decision, and the result says so in a typed way instead of
                    // hiding the queue entry inside a rejection string.
                    if (riskResult.RequiresApproval)
                    {
                        return await ParkOrderForApprovalAsync(
                            orderId,
                            safeRequest,
                            actor,
                            brokerName,
                            runId,
                            correlationId,
                            riskResult,
                            sessionId,
                            ct,
                            journalAttemptId,
                            prepared.Authority).ConfigureAwait(false);
                    }

                    return await RejectOrderAsync(
                        orderId,
                        safeRequest,
                        actor,
                        brokerName,
                        runId,
                        correlationId,
                        riskResult.RejectReason,
                        sessionId,
                        ct,
                        rejectionSource: "risk validator",
                        metadata: BuildRiskDecisionAuditMetadata(riskResult),
                        riskWarnings: riskResult.Warnings.Count > 0 ? riskResult.Warnings : null,
                        riskDecision: riskResult.ToSummary(),
                        journalAttemptId: journalAttemptId, authority: prepared.Authority)
                        .ConfigureAwait(false);
                }

                consumedApprovalId = riskResult.ConsumedApprovalId;

                // Non-blocking flags (warning-severity breaches, observe bands) must survive
                // an approved order: carry them on the result and retain them durably.
                if (riskResult.Warnings.Count > 0)
                {
                    riskWarnings = riskWarnings is null ? riskResult.Warnings : [.. riskWarnings, .. riskResult.Warnings];
                    await EnsureJournalDurableAsync(journalAttemptId, ct).ConfigureAwait(false);
                    await RecordRiskWarningsAsync(
                        orderId,
                        safeRequest,
                        actor,
                        brokerName,
                        runId,
                        correlationId,
                        riskWarnings,
                        ct).ConfigureAwait(false);
                }
            }

            // Typed authority is re-checked here, after risk validation and before the dispatch
            // lease: waiting for this gate and validating risk take time, in which a grant can
            // age out, a run can end, readiness can be withdrawn, or an instrument suspended.
            // Placed before the lease so authority lookups never extend the window a kill-switch
            // sweep waits on; the operator-control recheck below still runs after the lease.
            OrderAdmissionRefusal? authorityRefusal;
            try
            {
                var permission = _admissionPolicy.CheckAccountPermissions(prepared, observationOnly: false);
                if (permission.Warning is { } latestWarning && riskWarnings?.Contains(latestWarning) != true)
                    riskWarnings = riskWarnings is null ? [latestWarning] : [.. riskWarnings, latestWarning];
                authorityRefusal = await _admissionPolicy.EvaluateDispatchAuthorityAsync(prepared, ct, safeRequest.SecurityId)
                    .ConfigureAwait(false);
                authorityRefusal ??= permission.Refusal;
                if (_escalationQueue is { } queue && _admissionPolicy.GetPermissionScope(prepared) is { } scope &&
                    (authorityRefusal is null || authorityRefusal.ReasonCode == OrderAdmissionPolicy.PermissionUnknown))
                {
                    var released = queue.ConsumePermissionException(safeRequest, releaseClaim, consumedApprovalId, scope, authorityRefusal?.Reason);
                    if (released is not null)
                    {
                        consumedApprovalId = RiskEscalationQueueService.JoinTokens(
                            RiskEscalationQueueService.SplitTokens(consumedApprovalId).Append(released.EscalationId));
                        permissionRelease = released;
                        authorityRefusal = null;
                    }
                    else if (authorityRefusal is { Reason: { } reason } && !queue.CarriesPermissionApproval(safeRequest))
                    {
                        await EnsureJournalDurableAsync(journalAttemptId, ct).ConfigureAwait(false);
                        using var staged = queue.StageAuthority(orderId, prepared.Authority.ToRecord());
                        var parked = queue.ParkPermissionException(safeRequest, reason, prepared.Authority.Actor, runId, correlationId, scope);
                        SettleRiskReservations(riskDecision, commit: false, orderId);
                        RestoreConsumedApprovals(consumedApprovalId, "permission evidence requires operator approval", orderId);
                        return await ParkOrderForApprovalAsync(orderId, safeRequest, actor, brokerName, runId, correlationId,
                            RiskValidationResult.Escalated(reason, parked.EscalationId), sessionId, ct,
                            journalAttemptId, prepared.Authority).ConfigureAwait(false);
                    }
                }
                if (permissionRelease is null && _escalationQueue?.CarriesPermissionApproval(safeRequest) == true)
                    authorityRefusal ??= new("The permission approval does not match this order and broker session.",
                        "account permissions", "ACCOUNT_OVERRIDE_MISMATCH");
            }
            catch
            {
                // The recheck reads readiness and Security Master and honors cancellation, so it
                // can throw after risk validation consumed a release approval. Nothing has been
                // dispatched, so re-arm the approval as a refusal would; the catch below rolls
                // back the risk reservations.
                RestoreConsumedApprovals(consumedApprovalId, "the order authority recheck failed before dispatch", orderId);
                throw;
            }

            if (authorityRefusal is not null)
            {
                SettleRiskReservations(riskDecision, commit: false, orderId);
                RestoreConsumedApprovals(consumedApprovalId, "order authority withdrawn before dispatch", orderId);
                return await RejectOrderAsync(
                    orderId,
                    safeRequest,
                    actor,
                    brokerName,
                    runId,
                    correlationId,
                    authorityRefusal.Reason,
                    sessionId,
                    ct,
                    rejectionSource: authorityRefusal.Source,
                    reasonCode: authorityRefusal.ReasonCode,
                    metadata: authorityRefusal.Metadata,
                    riskWarnings: riskWarnings,
                    riskDecision: riskDecision?.ToSummary(),
                    journalAttemptId: journalAttemptId, authority: prepared.Authority)
                    .ConfigureAwait(false);
            }

            // A derivative's contract multiplier must reach both the working-order reserve
            // and the fill: every exposure rail measures the position it opens.
            var orderMultiplier = ResolveContractMultiplier(safeRequest);
            orderState = new OrderState
            {
                Origin = prepared.Authority.Origin,
                StrategyArtifactId = OrderAuthorityResolver.Root(prepared.Authority).StrategyArtifactId,
                OrderId = orderId,
                JournalAttemptId = journalAttemptId,
                AdmittedJournalScope = _journal is not null && admission.AccountingRunId is not null ? JournalScope : null,
                PaperSessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
                Symbol = safeRequest.Symbol,
                AccountingSecurityId = admission.AccountingSecurityId,
                AccountingRunId = admission.AccountingRunId,
                Side = safeRequest.Side,
                Type = safeRequest.Type,
                Quantity = safeRequest.Quantity,
                LimitPrice = safeRequest.LimitPrice,
                StopPrice = safeRequest.StopPrice,
                Status = OrderStatus.PendingNew,
                CreatedAt = DateTimeOffset.UtcNow,
                StrategyId = safeRequest.StrategyId,
                IntentId = safeRequest.IntentId,
                FundAccountId = safeRequest.FundAccountId,
                SessionIntent = safeRequest.SessionIntent,
                RunId = runId,
                // Broker-native notional orders route dollars and discard quantity; the
                // exposure reserve for this working order must value what actually routes.
                RoutedNotional = (resolvedOrder.Sizing as OrderSizing.BrokerNotional)?.Amount,
                UsesFaceValuePercentageOfPar = usesFaceValuePercentageOfPar,
                // A working option order reserves contract notional, not share notional:
                // 100 contracts at a $5 limit hold back $50k, not $500. The derivative
                // identity travels too, so the reserve and any amendment are valued exactly
                // as the pre-trade gate valued the order.
                ContractMultiplier = orderMultiplier,
                UseLegacyNewOrderMultiplierFloor = orderMultiplier < 1m,
                SecurityId = safeRequest.SecurityId,
                OptionContract = safeRequest.OptionContract,
                PositionIntent = PositionIntentMetadata.Resolve(safeRequest),
                // Snapshot the legs. An in-process caller can hand in a mutable list and
                // clear or edit it after submission returns, while the broker keeps working
                // the combination it received — the working-order reserve would then value
                // a different leg count than actually routed. The escalation queue already
                // copies legs for the same reason.
                Legs = safeRequest.Legs is { Count: > 0 } submittedLegs
                    ? [.. submittedLegs]
                    : safeRequest.Legs
            };

            // Taken after validation rather than before the gate: a critical rule can trip the
            // breaker from inside ValidateOrderAsync, and the sweep that trip runs waits on
            // these leases. A lease held by the order still being validated would make that
            // sweep wait on itself until the settle window lapsed.
            dispatchLease.Begin(orderId);

            // The operator controls are consulted again here, at the point the order is about to
            // become visible and be dispatched, not only at the gate above. Everything between
            // the two -- readiness, risk validation, reservation -- takes time, and a breaker
            // opened during that time has already run its cancel-all sweep against a book this
            // order was not yet in. Passing the gate a moment before the trip is not permission
            // to reach the broker a moment after it. Evaluated before registration so that the
            // close-only exception measures the desk's other working reductions and not this
            // order's own quantity twice.
            if (_operatorControls is not null)
            {
                var dispatchDecision = _admissionPolicy.EvaluateDispatchControls(prepared)!;
                // The submission audit describes the controls that actually authorized routing,
                // which are these, not the gate's: an override consumed at the gate can have
                // expired by now with the breaker since closed, and the evidence must not say
                // an override was applied to a dispatch that needed none.
                operatorControlDecision = dispatchDecision;
                if (!dispatchDecision.IsApproved)
                {
                    // Nothing reached the gateway, so the reserved capacity and any governed
                    // release this order consumed go back exactly as they do for a gate rejection.
                    SettleRiskReservations(riskDecision, commit: false, orderId);
                    RestoreConsumedApprovals(consumedApprovalId, "an operator control that closed before dispatch", orderId);
                    return await RejectOrderAsync(
                        orderId,
                        safeRequest,
                        actor,
                        brokerName,
                        runId,
                        correlationId,
                        dispatchDecision.RejectReason,
                        sessionId,
                        ct,
                        rejectionSource: "operator controls at dispatch",
                        reasonCode: dispatchDecision.RejectCode ?? "OPERATOR_CONTROL_REJECTED",
                        metadata: BuildOrderRejectedByControlAuditMetadata(dispatchDecision),
                        riskWarnings: riskWarnings,
                        riskDecision: riskDecision?.ToSummary(),
                        journalAttemptId: journalAttemptId, authority: prepared.Authority)
                        .ConfigureAwait(false);
                }
            }

            await RecordJournalIntentAsync(safeRequest, "OpeningCheckpoint", journalAttemptId, ct, RetainedAuthority(prepared), deferFlush: true).ConfigureAwait(false);
            if (!TryRegisterOrder(orderId, orderState, out var incarnation))
            {
                // Lost a race with a concurrent submission that claimed the same client order id
                // after the guard above ran; the winner's state must survive untouched.
                //
                // Nothing from this submission routed, so both the reserved capacity and any
                // governed release it consumed go back. Leaving the approval retired would
                // permanently discard an operator decision over a race the submitter did not cause.
                SettleRiskReservations(riskDecision, commit: false, orderId);
                RestoreConsumedApprovals(consumedApprovalId, "a duplicate client order id race", orderId);
                return await RejectDuplicateClientOrderIdAsync(
                    orderId,
                    safeRequest,
                    actor,
                    brokerName,
                    runId,
                    correlationId,
                    ct,
                    journalAttemptId).ConfigureAwait(false);
            }

            if (BindNativePaperSessions)
            {
                try
                {
                    sessionId = await _sessionPersistence!.ReserveNativeOrderAsync(safeRequest,
                        prepared.Authority, prepared.SessionId, orderId, ct).ConfigureAwait(false);
                    var boundOrder = _orders.TryBindPaperSession(orderId, incarnation, sessionId);
                    if (boundOrder is null)
                    {
                        await EnsureJournalDurableAsync(journalAttemptId, CancellationToken.None).ConfigureAwait(false);
                        await RecordSessionOrderUpdateAsync(sessionId, orderState with { Status = OrderStatus.Rejected },
                            CancellationToken.None).ConfigureAwait(false);
                        throw new InvalidOperationException("The tracked order changed before its paper session could be bound.");
                    }
                    orderState = boundOrder;
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or InvalidDataException or IOException)
                {
                    _orders.RemovePendingIncarnation(orderId, incarnation);
                    SettleRiskReservations(riskDecision, commit: false, orderId);
                    RestoreConsumedApprovals(consumedApprovalId, "paper journal scope was unavailable", orderId);
                    return await RejectOrderAsync(orderId, safeRequest, actor, brokerName, runId, correlationId,
                        "The paper order could not be bound to an active, verified session for this account.",
                        sessionId: null, ct, rejectionSource: "paper journal scope", reasonCode: "PAPER_JOURNAL_UNAVAILABLE",
                        journalAttemptId: journalAttemptId, authority: prepared.Authority).ConfigureAwait(false);
                }
                catch
                {
                    _orders.RemovePendingIncarnation(orderId, incarnation);
                    RestoreConsumedApprovals(consumedApprovalId, "paper journal binding was interrupted", orderId);
                    throw;
                }
            }

            TrimRetainedOrdersIfNeeded();

            // The order now holds its own id in the tracked table, so an escalation
            // reservation on it has nothing left to protect.
            ReleaseParkedOrderReservation(orderId);
        }
        catch
        {
            // Everything between the gate approving and the gateway call is bookkeeping that can
            // throw — warning retention, audit writes, a faulting logger provider. Without this,
            // such a failure unwound releasing only the semaphore and left the reserved rate slot
            // held for the process's lifetime, for an order that was never even registered.
            //
            // Rollback, not commit: nothing has reached the gateway at this point, so unlike the
            // ambiguous post-dispatch case there is nothing to over-count for.
            RestoreConsumedApprovals(consumedApprovalId, "an interruption before order registration", orderId);
            SettleRiskReservations(riskDecision, commit: false, orderId);
            throw;
        }
        finally
        {
            // The order is registered (or the submission has already returned), so its
            // exposure is now visible to the next validation.
            _preTradeReservationGate.Release();
        }

        using var retentionLease = TrackBrokerageSubmissionForRetention(orderId);
        TaskCompletionSource? paperSubmission = null;
        if (_gateway is PaperTradingGateway { SharesLiquidity: true })
        {
            paperSubmission = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _paperSubmissions[orderId] = paperSubmission;
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            // Retain the identity before the network boundary. A lost acknowledgement or
            // process exit must never make an already accepted client id available again.
            if (_gateway is IBrokerageGateway || _recoveryJournal.HasStore)
            {
                await EnsureJournalDurableAsync(journalAttemptId, ct).ConfigureAwait(false);
                RetainBrokerageDispatch(orderState);
            }
            // Flushes this attempt's intent and opening checkpoint with it; if that fails, nothing is routed.
            unconfirmedDispatch = await RecordJournalIntentAsync(safeRequest, "Dispatch", journalAttemptId, ct, RetainedAuthority(prepared)).ConfigureAwait(false);
            var recoveryVersion = _recoveryJournal.CaptureVersion(orderId);
            if (await _admissionPolicy.EvaluateDispatchMarketChecksAsync(safeRequest, ct).ConfigureAwait(false) is { } marketRefusal)
                throw new BrokerageRequestNotSentException(marketRefusal.Reason ?? "Current market conditions do not allow dispatch.");
            if (_admissionPolicy.UsesLiveStrategyAuthorization &&
                await _admissionPolicy.EvaluateDispatchAuthorityAsync(prepared, ct, safeRequest.SecurityId).ConfigureAwait(false)
                    is { } authorityRefusal)
                throw new BrokerageRequestNotSentException(authorityRefusal.Reason ?? "Live order authority was withdrawn.");

            Task<ExecutionReport> submission;
            await using (var authorization = await _admissionPolicy.AcquireLiveStrategyAuthorizationAsync(
                safeRequest, runId, orderState.StrategyArtifactId, resolvedOrder, ct).ConfigureAwait(false))
            {
                if (authorization.Refusal is { } reason)
                    throw new BrokerageRequestNotSentException(reason);
                if (permissionRelease is { } approved)
                {
                    var latest = _admissionPolicy.CheckAccountPermissions(prepared, observationOnly: false);
                    if (approved.PermissionOverride != _admissionPolicy.GetPermissionScope(prepared) ||
                        latest.Refusal is { } current && (current.ReasonCode != OrderAdmissionPolicy.PermissionUnknown ||
                            !string.Equals(current.Reason, approved.Reason, StringComparison.Ordinal)))
                        throw new BrokerageRequestNotSentException("Account permission evidence changed after operator approval.");
                }
                // Last, so a connection turned off at any earlier point still stops this order.
                if (_admissionPolicy.EvaluateOrderConnection() is { } connectionRefusal)
                    throw new BrokerageRequestNotSentException(connectionRefusal.Reason ?? "The broker connection does not allow new orders.");
                dispatchAttempted = true;
                submission = _gateway.SubmitOrderAsync(safeRequest with { ClientOrderId = orderId }, ct);
            }
            var report = await submission.ConfigureAwait(false);
            if (_orders.TryGetValue(orderId, out var accountState))
                ValidateBrokerEvidence(accountState, report);
            // A later failure processing a validated response still needs recovery, but the
            // submission itself received an answer. Do not raise a lost-response warning.
            unconfirmedDispatch = null;
            await RecordJournalReportAsync(report, orderState, CancellationToken.None, boundToTrackedAttempt: true).ConfigureAwait(false);
            RememberBrokerOrderId(orderId, report);

            // Merge against the latest tracked state: the async report pump may already
            // have applied a fill for this order before the submit ack is processed here.
            var acknowledgement = report;
            var isFillReport = BrokerOrderRules.ReportsFill(acknowledgement);
            if (isFillReport)
                _fillProcessor.ReservePending(acknowledgement);

            OrderState updatedState;
            try
            {
                var previousFilledQuantity = 0m;
                OrderState MergeAcknowledgement(OrderState existing)
                {
                    // AddOrUpdate can retry after a stream update. Always reprice from the
                    // original average against the currently accepted cumulative quantity.
                    previousFilledQuantity = existing.FilledQuantity;
                    report = ResolveIncrementPrice(existing, acknowledgement);
                    return ApplyReport(existing, report);
                }
                updatedState = _orders.AddOrUpdate(orderId,
                    _ => MergeAcknowledgement(orderState),
                    (_, existing) => MergeAcknowledgement(existing));

                // The gateway has answered and the answer is in the tracked table: the sweep has
                // what it waits for. Settled here rather than at method exit so the fill handoff,
                // session persistence, and audit writes below never hold a kill switch open.
                dispatchLease.Settle();

                _logger.LogInformation("Order {OrderId} submitted for {Symbol} {Side} {Quantity} — status {Status}",
                    LogSanitizer.Sanitize(orderId), LogSanitizer.Sanitize(safeRequest.Symbol), safeRequest.Side, safeRequest.Quantity, updatedState.Status);

                // A bracket/OCO submission spawns broker-side child legs with their own order ids.
                // Registering them here makes their execution reports land on tracked state instead
                // of being dropped as "not tracked", and puts them in the book a kill-switch sweep
                // enumerates.
                RegisterGatewayChildOrders(orderId, updatedState, report);

                // Once the broker has acknowledged a fill, its accounting handoff is authoritative.
                // Caller cancellation, paper-session persistence, or audit failures must never run
                // first and leave a broker fill without durable posting/fallback state.
                if (isFillReport)
                {
                    await _fillProcessor.ProcessAsync(
                            sessionId,
                            report,
                            previousFilledQuantity,
                            updatedState,
                            acknowledgement)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                if (isFillReport)
                    _fillProcessor.ReleasePending(acknowledgement);
            }

            await RecordJournalStateAsync(updatedState, CancellationToken.None).ConfigureAwait(false);
            RetainProcessedBrokerageOrder(orderId, report, recoveryVersion);

            try
            {
                await RecordSessionOrderUpdateAsync(sessionId, updatedState,
                    BindNativePaperSessions || updatedState.IntentId.HasValue ? CancellationToken.None : ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!updatedState.IntentId.HasValue)
            {
                _logger.LogError(
                    ex,
                    "Order {OrderId} was accepted by gateway {GatewayId}, but its paper-session order update could not be recorded",
                    LogSanitizer.Sanitize(orderId),
                    _gateway.GatewayId);
            }

            // The broker acknowledgement is an observed fact. A strategy stop can cancel the
            // caller while this append is pending, but cannot erase that submission evidence.
            if (_auditTrail is not null)
            {
                try
                {
                    await _auditTrail.RecordAsync(new ExecutionAuditEntry(
                        AuditId: Guid.NewGuid().ToString("N"),
                        Category: "Order",
                        Action: "OrderSubmitted",
                        Outcome: updatedState.Status.ToString(),
                        OccurredAt: DateTimeOffset.UtcNow,
                        Actor: actor,
                        BrokerName: brokerName,
                        OrderId: orderId,
                        RunId: runId,
                        Symbol: safeRequest.Symbol,
                        CorrelationId: correlationId,
                        Reason: operatorControlDecision?.AppliedManualOverrideId is null
                            ? null
                            : "ManualOverrideApplied",
                        Scope: BuildOrderAuditScope(safeRequest, runId),
                        Metadata: BuildOrderSubmittedAuditMetadata(
                            operatorControlDecision,
                            liveOrderReadinessDecision,
                            RetainedAuthority(prepared),
                            riskDecision)), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Order {OrderId} was accepted by gateway {GatewayId}, but its submission audit could not be recorded",
                        LogSanitizer.Sanitize(orderId),
                        _gateway.GatewayId);
                }
            }

            // Judged from the merged state rather than the raw acknowledgement. The report pump
            // can apply a fill before a later rejected ack is processed here, and ApplyReport
            // preserves that terminal Filled state. Reporting failure over a filled order would
            // invite the caller to retry a submission that already executed — and because
            // terminal client order ids are reusable, the retry would be accepted as a second
            // order rather than rejected as a duplicate.
            var routed = updatedState.Status is not OrderStatus.Rejected || updatedState.FilledQuantity > 0m;

            if (!routed)
            {
                // The broker refused it: nothing routed, so consumed approvals must be
                // retryable once the broker-side condition clears. This mirrors the
                // exception path below — a normal rejected report is just as final.
                RestoreConsumedApprovals(consumedApprovalId, "a gateway rejection", orderId);
            }

            SettleRiskReservations(riskDecision, commit: routed, orderId);

            return new OrderResult
            {
                Success = routed,
                OrderId = orderId,
                OrderState = updatedState,
                ErrorMessage = routed ? null : report.RejectReason,
                RiskWarnings = riskWarnings,
                RiskDecision = riskDecision?.ToSummary()
            };
        }
        catch (AccountingHandoffException ex)
        {
            var filledState = _orders.TryGetValue(orderId, out var retainedState)
                ? retainedState
                : orderState;
            SettleRiskReservations(riskDecision, commit: true, orderId);
            _logger.LogCritical(
                ex,
                "Order {OrderId} filled but accounting handoff failed; retained={HandoffRetained}",
                LogSanitizer.Sanitize(orderId),
                ex.WasRetained);
            try
            {
                await _executionAudit.RecordLifecycleAsync(
                        action: "AccountingHandoffFailed",
                        outcome: "AttentionRequired",
                        orderId: orderId,
                        state: filledState,
                        report: null,
                        message: ex.Message,
                        ct: CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception auditFailure)
            {
                _logger.LogCritical(
                    auditFailure,
                    "Accounting handoff failure for order {OrderId} could not be appended to the execution audit trail",
                    LogSanitizer.Sanitize(orderId));
            }

            return new OrderResult
            {
                Success = false,
                OrderId = orderId,
                ErrorMessage = ex.Message,
                OrderState = filledState,
                RequiresOrderReconciliation = true,
                RiskWarnings = riskWarnings,
                RiskDecision = riskDecision?.ToSummary()
            };
        }
        catch (Exception ex)
        {
            // A gateway can prove that it refused the order before sending anything. That is the same
            // outcome as a refusal before the gateway call. Every other failure after the call began
            // stays ambiguous, and so does a claimed non-send that broker evidence contradicts.
            var outcomeUncertain = dispatchAttempted
                && (ex is not BrokerageRequestNotSentException || HasBrokerEvidence(orderId));

            // Settled before anything fallible runs. A throwing logger provider on this line
            // would otherwise skip settlement entirely and hold the slot for the process's
            // lifetime, eventually blocking every later order.
            //
            // Committed when the outcome is uncertain: the submit is ambiguous and the order may
            // still execute, so a rate limiter has to over-count. Under-counting would let a
            // runaway algorithm bypass the ceiling by producing ambiguous submissions, which is
            // the behaviour the ceiling exists to stop. A failure proved to
            // precede the send releases the slot.
            SettleRiskReservations(riskDecision, commit: outcomeUncertain, orderId);
            if (outcomeUncertain)
                await RequireSubmissionRecoveryAsync(orderId, unconfirmedDispatch).ConfigureAwait(false);

            _logger.LogError(ex, "Failed to submit order {OrderId} for {Symbol}", LogSanitizer.Sanitize(orderId), LogSanitizer.Sanitize(safeRequest.Symbol));

            // Re-armed only when the failure provably predates dispatch. After dispatch the
            // submission is ambiguous and the order may still execute, so restoring the one-shot
            // release would let a retry route a second approved order against one decision — the
            // same ambiguity that makes the rate slot commit rather than roll back. An operator can
            // re-approve; a duplicate execution cannot be taken back.
            if (!outcomeUncertain)
            {
                RestoreConsumedApprovals(consumedApprovalId, "a submission failure before dispatch", orderId);
            }

            // Dispatch failure is an unknown outcome, not a broker rejection. In particular,
            // the report pump may already have confirmed fills before the response was lost.
            var rejectedState = _orders.AddOrUpdate(orderId,
                _ => orderState with { Status = outcomeUncertain ? OrderStatus.PendingNew : OrderStatus.Rejected },
                (_, current) => outcomeUncertain
                    ? current
                    : current with { Status = OrderStatus.Rejected, LastUpdatedAt = DateTimeOffset.UtcNow });
            await CompleteJournalAttemptAsync(orderId, journalAttemptId).ConfigureAwait(false);
            if (!outcomeUncertain && ex is BrokerageRequestNotSentException)
            {
                await RecordJournalOperationAsync(rejectedState, "Rejected", CancellationToken.None, detail: ex.Message).ConfigureAwait(false);
                await RecordJournalStateAsync(rejectedState, CancellationToken.None).ConfigureAwait(false);
                _recoveryJournal.RetainUnsentRejection(rejectedState);
            }
            TrimRetainedOrdersIfNeeded();
            await RecordSessionOrderUpdateAsync(sessionId, rejectedState, CancellationToken.None).ConfigureAwait(false);

            if (_auditTrail is not null)
            {
                await _auditTrail.RecordAsync(new ExecutionAuditEntry(
                    AuditId: Guid.NewGuid().ToString("N"),
                    Category: "Order",
                    Action: outcomeUncertain ? "OrderSubmissionUncertain" : "OrderRejected",
                    Outcome: outcomeUncertain ? "RecoveryRequired" : "Rejected",
                    OccurredAt: DateTimeOffset.UtcNow,
                    Actor: actor,
                    BrokerName: brokerName,
                    OrderId: orderId,
                    RunId: runId,
                    Symbol: safeRequest.Symbol,
                    CorrelationId: correlationId,
                    Message: ex.Message,
                    // Stamped only when the outcome is uncertain, because only then did the slot
                    // stay consumed. Marking a pre-dispatch failure would tell the status
                    // projection to count capacity the throttle had already released.
                    Reason: outcomeUncertain ? AmbiguousSubmissionReason : null,
                    Scope: BuildOrderAuditScope(safeRequest, runId)),
                    // CancellationToken.None: a cancelled caller must not erase the record of
                    // capacity the throttle is still holding on their behalf.
                    CancellationToken.None).ConfigureAwait(false);
            }

            return new OrderResult
            {
                Success = false,
                OrderId = orderId,
                ErrorMessage = ex.Message,
                OrderState = rejectedState,
                RequiresOrderReconciliation = outcomeUncertain,
                RiskWarnings = riskWarnings,
                RiskDecision = riskDecision?.ToSummary()
            };
        }
        finally
        {
            if (paperSubmission is not null)
            {
                paperSubmission.TrySetResult();
                _paperSubmissions.TryRemove(new KeyValuePair<string, TaskCompletionSource>(orderId, paperSubmission));
            }
        }
    }

    /// <summary>
    /// True when tracked state shows the broker holding or acting on an order. The report pump writes
    /// this independently of the submission, so it outranks a gateway's claim that nothing was sent.
    /// </summary>
    private bool HasBrokerEvidence(string orderId) =>
        _brokerIdentities.TryGetActiveId(orderId, out _)
        || (_orders.TryGetValue(orderId, out var state)
            && (state.FilledQuantity != 0m || state.Status != OrderStatus.PendingNew));

    /// <summary>
    /// Audit reason marking the one <c>OrderRejected</c> entry whose rate slot was <em>not</em>
    /// released: a gateway submission that threw after dispatch without proving nothing was sent. The order may still
    /// execute, so the throttle over-counts rather than under-counts, and the status projection has
    /// to count this entry when it falls back to reconstructing usage from audit history.
    /// </summary>
    public const string AmbiguousSubmissionReason = "AmbiguousSubmission";

    /// <inheritdoc />
    public IReadOnlyList<OrderState> GetOpenOrders()
    {
        return _orders.Values
            .Where(static o => OrderStatusFacts.IsWorking(o.Status))
            .ToList()
            .AsReadOnly();
    }

    /// <inheritdoc />
    public IReadOnlyList<OrderState> GetCompletedOrders(int take = 20)
    {
        return _orders.Values
            .Where(static o => o.Status is
                OrderStatus.Filled or
                OrderStatus.PartiallyFilled or
                OrderStatus.Cancelled or
                OrderStatus.Rejected or
                OrderStatus.Expired)
            .OrderByDescending(static o => o.LastUpdatedAt ?? o.CreatedAt)
            .Take(take)
            .ToList()
            .AsReadOnly();
    }

    /// <inheritdoc />
    public OrderState? GetOrder(string orderId)
    {
        _orders.TryGetValue(orderId, out var state);
        if (state is not null && !OrderStatusFacts.IsTerminal(state.Status))
            return state;

        return _approvalReservations.GetParkedOrder(orderId) is { } parked ? ProjectParkedOrder(parked) : state;
    }

    /// <inheritdoc />
    /// <summary>
    /// Compatibility bridge for callers that cannot yet use <c>await using</c>. Shutdown is
    /// executed on the thread pool so a single-threaded synchronization context cannot prevent
    /// asynchronous pump continuations from completing.
    /// </summary>
    public void Dispose()
        => Task.Run(
                async () => await DisposeAsync().ConfigureAwait(false),
                CancellationToken.None)
            .GetAwaiter()
            .GetResult();

    /// <summary>
    /// Stops report intake and awaits both the broker-report and retained-handoff pumps before
    /// returning. Dependency injection can therefore dispose the accounting publisher and
    /// failure store only after no OMS task can use them.
    /// </summary>
    public ValueTask DisposeAsync() => _lifecycle.DisposeAsync();

    /// <summary>
    /// Provides a read-only view of fill and partial-fill execution reports for consumption
    /// by diagnostics and compatibility observers. Reports are published as each order
    /// transitions to <see cref="OrderStatus.Filled"/> or <see cref="OrderStatus.PartiallyFilled"/>,
    /// with <see cref="ExecutionReport.FilledQuantity"/> normalised to the fill increment
    /// (gateways report cumulative quantities). This is a lossy observer stream: when a
    /// subscriber lags behind <see cref="OrderManagementSystemOptions.ExecutionChannelCapacity"/>,
    /// the oldest unread report is dropped (logged and counted via
    /// <see cref="DroppedExecutionReports"/>) rather than blocking the fill path. Order state,
    /// session fill history, and the durable accounting handoff remain authoritative and lossless.
    /// Consumers that drive strategy state must use
    /// <see cref="SubscribeLosslessExecutionReports()"/> instead of sharing this reader.
    /// </summary>
    public ChannelReader<ExecutionReport> ExecutionReports => _executionReportHub.Observer;

    /// <summary>
    /// Total execution reports dropped from the <see cref="ExecutionReports"/> observer channel
    /// because no subscriber drained it in time. Fills themselves are never lost — order state
    /// and the accounting handoff do not flow through this channel.
    /// </summary>
    public long DroppedExecutionReports => _executionReportHub.DroppedReports;

    /// <summary>
    /// Returns OMS-level accounting handoff failures that could not enter the primary publisher.
    /// These records survive process restart when a failure store is composed.
    /// </summary>
    public Task<IReadOnlyList<RetainedTradeFillHandoffFailure>> GetAccountingHandoffFailuresAsync(
        CancellationToken ct = default)
        => GetAccountingHandoffFailuresCoreAsync(ct);

    private async Task<IReadOnlyList<RetainedTradeFillHandoffFailure>> GetAccountingHandoffFailuresCoreAsync(
        CancellationToken ct)
    {
        using var operation = EnterOperation();
        return await _accountingHandoff.GetPendingAsync(ct).ConfigureAwait(false);
    }

    private OrderManagementLifecycleCoordinator.OperationLease EnterOperation() => _lifecycle.EnterOperation();

    private void MarkTerminalReportPumpFailure(Exception failure, string message)
        => _executionFailureState.Mark(failure, message);


    private bool TryRegisterOrder(string orderId, OrderState orderState)
        => TryRegisterOrder(orderId, orderState, out _);

    /// <summary>
    /// Atomically claims <paramref name="orderId"/> in the order table. A terminal entry may be
    /// reclaimed (retention trimming already makes terminal ids reusable once evicted, so
    /// reuse-after-terminal keeps the same semantics); an active entry may not.
    /// </summary>
    private bool TryRegisterOrder(string orderId, OrderState orderState, out long incarnation)
    {
        incarnation = 0;
        if (_recoveryJournal.IsDispatched(orderId))
            return false;
        while (!_orders.TryAdd(orderId, orderState, out incarnation))
        {
            if (!_orders.TryGetValue(orderId, out var existing))
            {
                continue; // Entry was trimmed between TryAdd and TryGetValue; retry.
            }

            if (!OrderStatusFacts.IsTerminal(existing.Status) || _recoveryJournal.IsDispatched(orderId))
            {
                return false;
            }

            if (_orders.TryUpdate(orderId, orderState, existing, out incarnation))
            {
                break;
            }
        }

        // A terminal client-order id may be reused. Any broker UUID retained for the
        // previous incarnation is no longer evidence for the newly registered order;
        // the submit acknowledgement (or a later broker report) will establish a fresh
        // mapping before the kill switch relies on it.
        _brokerIdentities.ForgetActiveId(orderId);
        _adoptedFillGaps.TryRemove(orderId, out _);
        _flaggedOverfills.TryRemove(orderId, out _);

        return true;
    }



    /// <summary>
    /// Long-running consumer of <see cref="IExecutionGateway.StreamExecutionReportsAsync"/>.
    /// Applies asynchronous reports (partial fills, rejects, cancels from a live broker) to
    /// tracked order state and routes fills through the same funnel as the synchronous
    /// submit path. Retries with capped backoff if the stream faults; stops when the stream
    /// completes normally or the OMS is disposed.
    /// </summary>
    private async Task PumpGatewayExecutionReportsAsync(CancellationToken ct)
    {
        var retryDelay = InitialReportStreamRetryDelay;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var report in _gateway.StreamExecutionReportsAsync(ct).ConfigureAwait(false))
                {
                    retryDelay = InitialReportStreamRetryDelay;
                    // Once dequeued, retention/accounting owns this report. Optional
                    // session bookkeeping may still stop after that durable boundary.
                    try
                    { await ProcessGatewayReportAsync(report, ct, completeAcceptedReport: true).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (ExecutionReportDeliveryException) { throw; }
                    catch (Exception ex)
                    {
                        throw new ExecutionReportDeliveryException(report, $"Accepted report retention/accounting failed: {ex.Message}");
                    }
                }

                // Stream completed normally: the gateway has no more asynchronous reports
                // (synchronous-only gateways complete immediately; live gateways complete
                // on their own disposal).
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (ExecutionReportDeliveryException ex)
            {
                if (!ex.IsJournalFailure)
                {
                    MarkTerminalReportPumpFailure(
                        ex,
                        $"Execution report delivery from gateway '{_gateway.GatewayId}' failed without durable accounting; the OMS report pump is stopping.");
                }
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Execution report stream from gateway {GatewayId} faulted; retrying in {RetryDelay}",
                    _gateway.GatewayId, retryDelay);

                try
                {
                    await Task.Delay(retryDelay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                retryDelay = retryDelay >= MaxReportStreamRetryDelay
                    ? MaxReportStreamRetryDelay
                    : TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxReportStreamRetryDelay.Ticks));
            }
        }
    }

    private async Task ProcessGatewayReportCoreAsync(ExecutionReport report, CancellationToken ct,
        decimal? authorizedQuantity = null, bool cancellationAcknowledgement = false)
    {
        report = NormalizeBrokerOrderIdentity(report);
        var orderId = report.ClientOrderId ?? report.OrderId;
        // The journal first discards exact replays of a previous attempt using this
        // client ID. ApplyReport validates the surviving execution against its order.
        if (_orders.TryGetValue(orderId, out var accountState))
            ValidateBrokerAccountEvidence(accountState, report);
        if (cancellationAcknowledgement)
        {
            await RecordCancellationEvidenceAsync(orderId,
                () => RecordJournalReportAsync(report, accountState, CancellationToken.None, boundToTrackedAttempt: true)).ConfigureAwait(false);
        }
        else if (!await RecordJournalReportAsync(report, accountState, CancellationToken.None).ConfigureAwait(false))
        {
            return;
        }
        if (IsCompactedBrokerageReport(report))
            return;
        if (report.ReportType is ExecutionReportType.ModificationPending && !_amendmentBook.Contains(orderId))
            return;
        var resolvedAmendment = PrepareAmendmentReport(orderId, ref report, authorizedQuantity);
        var recoveryVersion = string.IsNullOrWhiteSpace(orderId) ? 0L : _recoveryJournal.CaptureVersion(orderId);
        if (!string.IsNullOrWhiteSpace(orderId))
        {
            RememberBrokerOrderId(orderId, report);
        }

        // An operation refusal without a matching broker snapshot has no authority to
        // change lifecycle state. It can still be returned to the initiating caller.
        if (report.ReportType is ExecutionReportType.CancelRejected or ExecutionReportType.ModificationRejected
            && (!_orders.TryGetValue(orderId, out var refusedState)
                || !string.Equals(refusedState.Symbol, report.Symbol, StringComparison.OrdinalIgnoreCase)
                || refusedState.Side != report.Side))
            return;

        var originalReport = report;
        var isFillReport = BrokerOrderRules.ReportsFill(report);

        // Publish the fill's exposure reservation BEFORE the tracked order can go terminal.
        // A filled order leaves the open book the instant ApplyReport lands, while the
        // portfolio only receives the fill inside ProcessFillReportAsync; in between, a
        // concurrent validation would find the exposure in neither book and could admit an
        // order that breaches the rails. The placeholder reserves the whole reported fill
        // and is retired as soon as the precise increment is tracked.
        if (isFillReport)
        {
            _fillProcessor.ReservePending(report);
        }

        try
        {
            OrderState? updatedState = null;
            var previousFilledQuantity = 0m;
            while (!string.IsNullOrWhiteSpace(orderId) && _orders.TryGetValue(orderId, out var existing))
            {
                var executionLimit = GetPendingAmendmentForRecovery(orderId) is { } pendingAmendment
                    ? Math.Max(pendingAmendment.Original.Quantity, pendingAmendment.Proposed.Quantity) : (decimal?)null;
                // A submit acknowledgement may have advanced the order since the
                // last attempt. Reprice against the state this update will replace.
                report = ResolveIncrementPrice(existing, originalReport);
                var merged = ApplyReport(existing, report, authorizedQuantity, executionLimit);
                if (_orders.TryUpdate(orderId, merged, existing))
                {
                    previousFilledQuantity = existing.FilledQuantity;
                    updatedState = merged;
                    break;
                }
            }

            var adoptedUntrackedFill = false;
            var lateAdoptedIncrement = false;
            if (updatedState is null)
            {
                report = originalReport;
                // A report for an order this process never registered: a fill is adopted and
                // booked as the broker's own executed increment, anything else is logged and
                // audited. See OrderManagementSystem.UntrackedFills.cs for the policy.
                (updatedState, previousFilledQuantity) = await ResolveUntrackedReportAsync(
                    orderId,
                    report,
                    isFillReport,
                    ct).ConfigureAwait(false);
                adoptedUntrackedFill = updatedState is not null;
            }
            else
            {
                // Gateways that acknowledge asynchronously deliver bracket child legs on the
                // report stream rather than on the submit return; register them from here too so
                // both delivery shapes end with the children tracked. TryRegisterOrder makes a
                // second sighting of the same child a no-op.
                RegisterGatewayChildOrders(orderId!, updatedState, report);

                if (isFillReport)
                    await FlagBrokerOverfillAsync(orderId!, updatedState, originalReport).ConfigureAwait(false);

                if (isFillReport && updatedState.FilledQuantity <= previousFilledQuantity)
                {
                    // The cumulative books nothing, which for an adopted order may mean an
                    // earlier event of it delivered after the one that adopted it. Its own
                    // quantity is then claimed against the adoption gap rather than dropped.
                    var claimedFrom = await TryClaimLateAdoptedIncrementAsync(orderId!, updatedState, report, ct)
                        .ConfigureAwait(false);
                    if (claimedFrom is { } bookFrom)
                    {
                        previousFilledQuantity = bookFrom;
                        adoptedUntrackedFill = true;
                        lateAdoptedIncrement = true;
                    }
                }
            }

            // A refused untracked fill still enters the funnel, which for an order this OMS does
            // not track publishes the report to observers and lossless subscribers only: the
            // paper book, the accounting handoff, and session persistence are each gated on the
            // order being tracked, so nothing is booked, exactly as external fills have always
            // been surfaced without being booked.
            if (isFillReport)
            {
                try
                {
                    await _fillProcessor.ProcessAsync(
                            updatedState?.PaperSessionId,
                            report,
                            previousFilledQuantity,
                            updatedState,
                            originalReport)
                        .ConfigureAwait(false);
                }
                catch (Exception handoffFailure) when (adoptedUntrackedFill)
                {
                    // The adoption audit must describe what happened, not what was attempted:
                    // an entry saying the fill was booked, written before the handoff ran,
                    // would stand as evidence over a ledger that never accepted it.
                    await RecordUntrackedFillOutcomeAsync(orderId!, updatedState!, report, handoffFailure, ct, lateAdoptedIncrement)
                        .ConfigureAwait(false);
                    throw;
                }

                if (adoptedUntrackedFill)
                {
                    await RecordUntrackedFillOutcomeAsync(orderId!, updatedState!, report, null, ct, lateAdoptedIncrement)
                        .ConfigureAwait(false);
                }
            }

            if (updatedState is not null)
            {
                if (resolvedAmendment is not null)
                    _amendmentBook.RemoveExpected(orderId!, resolvedAmendment);
                if (cancellationAcknowledgement)
                {
                    await RecordCancellationEvidenceAsync(updatedState.OrderId,
                        () => RecordJournalStateAsync(updatedState, CancellationToken.None)).ConfigureAwait(false);
                }
                else
                {
                    try
                    {
                        await RecordJournalStateAsync(updatedState, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        var failure = new ExecutionReportDeliveryException(report, $"Journal state retention failed: {ex.Message}")
                        {
                            IsJournalFailure = true
                        };
                        _executionFailureState.MarkJournalFailure(failure, "Execution journal state retention failed.");
                        throw failure;
                    }
                }
                RetainProcessedBrokerageOrder(orderId!, report, recoveryVersion);
                await RecordSessionOrderUpdateAsync(updatedState.PaperSessionId, updatedState, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // Whatever happened, the placeholder must not outlive this report: either
            // the fill processor now carries the precise increment, or the fill was a
            // duplicate that reserves nothing.
            if (isFillReport)
            {
                _fillProcessor.ReleasePending(originalReport);
            }
        }
    }

    /// <summary>
    /// A broker that reports more executed than the order authorised has over-filled it. The order
    /// state and the booked fills stop at the authorised quantity, because nothing granted the
    /// excess, but the excess is real at the broker: the position there is larger than the book,
    /// and exposure is understated until it is reconciled. Recovery and reconciliation already refuse
    /// this shape; on the live stream it is logged and audited as needing attention so the break is
    /// visible the moment it happens rather than at the next position reconciliation.
    /// </summary>
    private async Task FlagBrokerOverfillAsync(string orderId, OrderState state, ExecutionReport report)
    {
        if (report.FilledQuantity <= state.Quantity
            || state.Side != report.Side
            || !string.Equals(state.Symbol, report.Symbol, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // A broker resending the same cumulative must not flood the audit trail; a further advance
        // past the last flagged quantity is new evidence and is flagged again.
        var flagged = false;
        _flaggedOverfills.AddOrUpdate(
            orderId,
            _ => { flagged = true; return report.FilledQuantity; },
            (_, previous) =>
            {
                flagged = report.FilledQuantity > previous;
                return flagged ? report.FilledQuantity : previous;
            });
        if (!flagged)
            return;

        var excess = report.FilledQuantity - state.Quantity;
        _logger.LogError(
            "Broker reported {ReportedFilled} executed on order {OrderId} ({Symbol}), which authorised {Authorised}; {Excess} executed beyond the order is not booked and the broker position must be reconciled",
            report.FilledQuantity,
            LogSanitizer.Sanitize(orderId),
            LogSanitizer.Sanitize(state.Symbol),
            state.Quantity,
            excess);

        try
        {
            await _executionAudit.RecordLifecycleAsync(
                action: BrokerOverfillAuditAction,
                outcome: "AttentionRequired",
                orderId: orderId,
                state: state,
                report: report,
                message: $"The broker reported {report.FilledQuantity:G29} executed against an order for {state.Quantity:G29}. "
                    + $"The {excess:G29} beyond the order is not booked; reconcile the {state.Symbol} position at the broker.",
                ct: CancellationToken.None,
                metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["reportedFilledQuantity"] = report.FilledQuantity.ToString("G29", System.Globalization.CultureInfo.InvariantCulture),
                    ["authorisedQuantity"] = state.Quantity.ToString("G29", System.Globalization.CultureInfo.InvariantCulture),
                    ["excessQuantity"] = excess.ToString("G29", System.Globalization.CultureInfo.InvariantCulture),
                    ["symbol"] = state.Symbol,
                    ["side"] = state.Side.ToString()
                }).ConfigureAwait(false);
        }
        catch (Exception auditException)
        {
            // A later report of the same cumulative quantity can retry the alert.
            // Preserve a newer alert if a higher cumulative arrived in the meantime.
            _flaggedOverfills.TryRemove(new KeyValuePair<string, decimal>(orderId, report.FilledQuantity));
            _logger.LogError(
                auditException,
                "Could not audit the broker over-fill on order {OrderId}",
                LogSanitizer.Sanitize(orderId));
        }
    }

    private readonly ConcurrentDictionary<string, decimal> _flaggedOverfills = new(StringComparer.Ordinal);

    /// <summary>Audit action recorded when a broker reports more executed than an order authorised.</summary>
    public const string BrokerOverfillAuditAction = "BrokerOverfillNotBooked";

    private async Task RecordSessionOrderUpdateAsync(
        string? sessionId,
        OrderState orderState,
        CancellationToken ct)
    {
        if (_sessionPersistence is null || string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        await _sessionPersistence.RecordOrderUpdateAsync(sessionId, orderState, ct).ConfigureAwait(false);
    }

    private async Task<OrderResult> RejectOrderAsync(
        string orderId,
        OrderRequest request,
        string? actor,
        string brokerName,
        string? runId,
        string? correlationId,
        string? message,
        string? sessionId,
        CancellationToken ct,
        string rejectionSource,
        string? reasonCode = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        IReadOnlyList<string>? riskWarnings = null,
        RiskDecisionSummary? riskDecision = null,
        Guid? journalAttemptId = null,
        OrderSubmissionAuthority? authority = null)
    {
        var rejectedState = CreateRejectedState(orderId, request, message, authority?.Origin) with { JournalAttemptId = journalAttemptId };
        // TryAdd, not the indexer: gate rejections run before the order id is registered, so an
        // existing entry under this id belongs to a different order (e.g. a terminal order whose
        // id a rejected submission tried to reuse) and must survive. The rejection is still
        // audit-trailed and returned to the caller.
        if (_orders.TryAdd(orderId, rejectedState))
        {
            TrimRetainedOrdersIfNeeded();
        }

        if (_sessionPersistence is not null && !string.IsNullOrWhiteSpace(sessionId))
            await EnsureJournalDurableAsync(journalAttemptId, ct).ConfigureAwait(false);
        await RecordSessionOrderUpdateAsync(sessionId, rejectedState, ct).ConfigureAwait(false);
        await RecordOrderRejectionAsync(
            orderId,
            request,
            actor,
            brokerName,
            runId,
            correlationId,
            message,
            ct,
            rejectionSource,
            reasonCode,
            metadata,
            journalAttemptId).ConfigureAwait(false);

        return new OrderResult
        {
            Success = false,
            OrderId = orderId,
            ErrorMessage = message,
            OrderState = rejectedState,
            RiskWarnings = riskWarnings,
            RiskDecision = riskDecision,
            AuthorityDecision = authority is null ? null : RefusedAuthorityDecision(authority, rejectionSource, reasonCode, message)
        };
    }

    /// <summary>
    /// The ticket-facing authority outcome for a refusal, when the refusing gate was order authority
    /// (including the live readiness check it performs). Other gates' refusals carry none.
    /// </summary>
    private static AuthorityDecisionSummary? RefusedAuthorityDecision(
        OrderSubmissionAuthority authority,
        string rejectionSource,
        string? reasonCode,
        string? reason)
    {
        var checkpoint = rejectionSource switch
        {
            "order authority" or "live order readiness gate" => "preflight",
            "order authority at dispatch" => "dispatch",
            _ => null
        };
        return checkpoint is null
            ? null
            : new AuthorityDecisionSummary(authority.Origin, IsAuthorized: false, reasonCode, reason, checkpoint,
                ReadinessSnapshotVersion: null, PromotionAuditReference: null);
    }

    private async Task RecordOrderRejectionAsync(
        string orderId,
        OrderRequest request,
        string? actor,
        string brokerName,
        string? runId,
        string? correlationId,
        string? message,
        CancellationToken ct,
        string rejectionSource,
        string? reasonCode = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        Guid? journalAttemptId = null)
    {
        if (_journal is not null)
            await _journal.AppendAsync(new ExecutionJournalEntry(1,
                JournalEventId($"rejection:{orderId}:{reasonCode}:{message}", journalAttemptId),
                JournalScope, request.FundAccountId, orderId,
                reasonCode == "DUPLICATE_CLIENT_ORDER_ID" ? "DuplicateSubmission" : "Rejected", DateTimeOffset.UtcNow,
                Request: request, Detail: message, AttemptId: journalAttemptId), ct).ConfigureAwait(false);
        _logger.LogWarning(
            "Order {OrderId} for {Symbol} rejected by {RejectionSource}; retained reason {ReasonHash}",
            LogSanitizer.Sanitize(orderId),
            LogSanitizer.Sanitize(request.Symbol),
            LogSanitizer.Sanitize(rejectionSource),
            Sha256Digest.ComputeUtf8(message ?? string.Empty));

        if (_auditTrail is null)
        {
            return;
        }

        await _auditTrail.RecordAsync(new ExecutionAuditEntry(
            AuditId: Guid.NewGuid().ToString("N"),
            Category: "Order",
            Action: "OrderRejected",
            Outcome: "Rejected",
            OccurredAt: DateTimeOffset.UtcNow,
            Actor: actor,
            BrokerName: brokerName,
            OrderId: orderId,
            RunId: runId,
            Symbol: request.Symbol,
            CorrelationId: correlationId,
            Message: message,
            Reason: reasonCode,
            Scope: BuildOrderAuditScope(request, runId),
            Metadata: metadata), ct).ConfigureAwait(false);
    }
}
