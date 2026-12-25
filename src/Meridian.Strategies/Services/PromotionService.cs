using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging;
using Interop = Meridian.FSharp.Interop;

namespace Meridian.Strategies.Services;

/// <summary>
/// Orchestrates the strategy promotion workflow: evaluates eligibility,
/// records promotion decisions, and creates new run entries for the target mode.
/// Bridges the gap between promotion evaluation (F# policy) and operational execution.
/// </summary>
public sealed partial class PromotionService
{
    private readonly IStrategyRepository _repository;
    private readonly BacktestToLivePromoter _promoter;
    private readonly IPromotionRecordStore _promotionRecordStore;
    private readonly ILogger<PromotionService> _logger;
    private readonly ExecutionOperatorControlService? _operatorControls;
    private readonly ExecutionAuditTrailService? _auditTrail;
    private readonly BrokerageConfiguration? _brokerageConfiguration;
    private readonly IPromotedRunLauncher? _runLauncher;
    private readonly IPromotionTrustEvidenceProvider? _trustEvidenceProvider;
    private readonly ScopedStrategyDesignStore? _scopedDesigns;
    private readonly StrategyLiveAuthorizationService? _liveAuthorizations;
    private readonly IPaperReviewPromotionEvidence? _paperReviews;
    private readonly IDeploymentDraftPromotionEvidence? _deploymentDrafts;
    private readonly IWalkForwardReportStore? _walkForwardReports;
    private readonly PromotionCoolingOffOptions? _coolingOff;
    private readonly InvestmentThesisService? _theses;
    private readonly IStrategyRetirementStore? _retirements;
    private readonly ICrossEngineReproductionStore? _crossEngineReproductions;

    /// <param name="coolingOff">
    /// The wait between the last change of a strategy and a live approval of it. Hosts register it
    /// (one day by default); null, as in a direct construction, applies no wait.
    /// </param>
    /// <param name="theses">Shows the theses a run was researched under on its evaluation. Never a gate.</param>
    /// <param name="retirements">
    /// Retained retirement post-mortems. A run with one is retired and is not promoted further;
    /// null, as in a direct construction, reads no retirements.
    /// </param>
    /// <param name="crossEngineReproductions">
    /// Retained cross-engine reconciliations of runs, shown on the evaluation. Never a gate; null,
    /// as in a direct construction, reads none and shows the run as not checked.
    /// </param>
    public PromotionService(
        IStrategyRepository repository,
        BacktestToLivePromoter promoter,
        IPromotionRecordStore promotionRecordStore,
        ILogger<PromotionService> logger,
        ExecutionOperatorControlService? operatorControls = null,
        ExecutionAuditTrailService? auditTrail = null,
        BrokerageConfiguration? brokerageConfiguration = null,
        IPromotedRunLauncher? runLauncher = null,
        IPromotionTrustEvidenceProvider? trustEvidenceProvider = null,
        StrategyLiveAuthorizationService? liveAuthorizations = null,
        ScopedStrategyDesignStore? scopedDesigns = null,
        IPaperReviewPromotionEvidence? paperReviews = null,
        IDeploymentDraftPromotionEvidence? deploymentDrafts = null,
        IWalkForwardReportStore? walkForwardReports = null,
        PromotionCoolingOffOptions? coolingOff = null,
        InvestmentThesisService? theses = null,
        IStrategyRetirementStore? retirements = null,
        ICrossEngineReproductionStore? crossEngineReproductions = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _promoter = promoter ?? throw new ArgumentNullException(nameof(promoter));
        _promotionRecordStore = promotionRecordStore ?? throw new ArgumentNullException(nameof(promotionRecordStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _operatorControls = operatorControls;
        _auditTrail = auditTrail;
        _brokerageConfiguration = brokerageConfiguration;
        _runLauncher = runLauncher;
        _trustEvidenceProvider = trustEvidenceProvider;
        _scopedDesigns = scopedDesigns;
        _liveAuthorizations = liveAuthorizations;
        _paperReviews = paperReviews;
        _deploymentDrafts = deploymentDrafts;
        _walkForwardReports = walkForwardReports;
        _coolingOff = coolingOff?.EnsureValid();
        _theses = theses;
        _retirements = retirements;
        _crossEngineReproductions = crossEngineReproductions;
    }

    /// <summary>
    /// Evaluates whether a completed run is eligible for promotion to the next mode.
    /// </summary>
    public Task<PromotionEvaluationResult> EvaluateAsync(
        string runId,
        PromotionCriteria? criteria = null,
        CancellationToken ct = default) =>
        EvaluateCoreAsync(runId, criteria, scope: null, ct);

    /// <summary>
    /// Evaluates a run only when its retained tenant and company exactly match the trusted
    /// workstation scope.
    /// </summary>
    public Task<PromotionEvaluationResult> EvaluateAsync(
        string runId,
        StrategyRunReadScope scope,
        PromotionCriteria? criteria = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return EvaluateCoreAsync(runId, criteria, scope, ct);
    }

    private async Task<PromotionEvaluationResult> EvaluateCoreAsync(
        string runId,
        PromotionCriteria? criteria,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        var run = await FindRunAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
        {
            return PromotionEvaluationResult.NotFound(runId);
        }

        if (!run.EndedAt.HasValue)
        {
            return PromotionEvaluationResult.NotReady(runId, "Run has not completed yet.");
        }

        if (!HasSuccessfulRetainedCompletion(run))
        {
            return PromotionEvaluationResult.NotReady(runId,
                "Run did not complete successfully. Resolve failed cleanup or reconcile terminal evidence before promotion.");
        }

        if (await CheckRevisionProvenanceAsync(run, ct).ConfigureAwait(false) is { } revisionBlocker)
            return PromotionEvaluationResult.NotReady(runId, revisionBlocker);

        if (run.RunType == RunType.Live)
        {
            return PromotionEvaluationResult.NotReady(runId, "Live runs cannot be promoted further.");
        }

        if (run.Metrics is null)
        {
            return PromotionEvaluationResult.NotReady(runId, "Run has no metrics available for evaluation.");
        }

        if (run.RunType == RunType.Backtest && StrategyRunRepositoryVisibility.IsCoveredCall(run.StrategyId) &&
            !HasCoveredCallPerformance(run.Metrics))
        {
            return PromotionEvaluationResult.NotReady(runId,
                "Covered Call promotion requires retained option-inclusive performance with a modeled option outcome. Rerun the backtest with sufficient option data.");
        }

        var effectiveCriteria = criteria ?? PromotionCriteria.Default;
        var metrics = run.Metrics.Metrics;
        var targetMode = run.RunType == RunType.Backtest ? RunType.Paper : RunType.Live;
        var trustEvidence = targetMode == RunType.Live && _trustEvidenceProvider is not null
            ? await _trustEvidenceProvider.GetEvidenceAsync(run, ct).ConfigureAwait(false)
            : null;
        var hasBoundTrustEvidence = trustEvidence is not null &&
            string.Equals(trustEvidence.RunId, run.RunId, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(run.InputHashSha256) &&
            string.Equals(trustEvidence.InputHashSha256, run.InputHashSha256, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(trustEvidence.SourceReference);
        var evaluatedAt = DateTimeOffset.UtcNow;
        var hasFreshTrustEvidence = hasBoundTrustEvidence &&
            trustEvidence!.ObservedAt != default &&
            trustEvidence.ObservedAt <= evaluatedAt &&
            trustEvidence.ValidUntil > trustEvidence.ObservedAt &&
            trustEvidence.ValidUntil > evaluatedAt;
        var controlsSnapshot = _operatorControls?.GetSnapshot();
        var brokerageValidation = targetMode == RunType.Live
            ? BrokerageValidationEvaluator.Evaluate(_brokerageConfiguration)
            : null;
        var hasConflictingOverride = false;
        var hasLivePromotionOverride = false;
        if (targetMode == RunType.Live && controlsSnapshot is not null)
        {
            foreach (var overrideEntry in controlsSnapshot.ManualOverrides)
            {
                var matchesStrategy = string.IsNullOrWhiteSpace(overrideEntry.StrategyId) ||
                                      string.Equals(overrideEntry.StrategyId, run.StrategyId, StringComparison.OrdinalIgnoreCase);
                var matchesRun = string.IsNullOrWhiteSpace(overrideEntry.RunId) ||
                                 string.Equals(overrideEntry.RunId, run.RunId, StringComparison.OrdinalIgnoreCase);
                if (!matchesStrategy || !matchesRun)
                {
                    continue;
                }

                if (string.Equals(overrideEntry.Kind, ExecutionManualOverrideKinds.ForceBlockOrders, StringComparison.OrdinalIgnoreCase))
                {
                    hasConflictingOverride = true;
                }

                if (string.Equals(overrideEntry.Kind, ExecutionManualOverrideKinds.AllowLivePromotion, StringComparison.OrdinalIgnoreCase))
                {
                    hasLivePromotionOverride = true;
                }
            }
        }

        // Only live promotion depends on this evidence, so only there must it resolve to a retained report.
        var walkForwardEvidence = run.WalkForwardEvidence;
        string? walkForwardRefusal = null;
        if (targetMode == RunType.Live && run.WalkForwardEvidence is { } recorded)
        {
            (walkForwardEvidence, walkForwardRefusal) = await ResolveWalkForwardReportAsync(
                run, recorded.ReportId, ct).ConfigureAwait(false);
        }

        var policyInput = new Meridian.FSharp.Promotion.PromotionPolicy.PromotionPolicyInput(
            run.EndedAt.HasValue,
            run.Metrics is not null,
            metrics.SharpeRatio,
            metrics.MaxDrawdownPercent,
            metrics.TotalReturn,
            effectiveCriteria.MinSharpeRatio,
            effectiveCriteria.MaxAllowedDrawdownPercent,
            effectiveCriteria.MinTotalReturn,
            targetMode == RunType.Live,
            targetMode != RunType.Live || (hasBoundTrustEvidence && trustEvidence!.IsComplete),
            targetMode != RunType.Live || hasFreshTrustEvidence,
            _brokerageConfiguration?.LiveExecutionEnabled ?? false,
            controlsSnapshot?.CircuitBreaker.IsOpen ?? false,
            hasConflictingOverride,
            targetMode != RunType.Live || hasLivePromotionOverride,
            ExecutionManualOverrideKinds.AllowLivePromotion,
            requireWalkForwardEvidence: effectiveCriteria.RequireWalkForwardEvidenceForLive && targetMode == RunType.Live,
            hasWalkForwardEvidence: walkForwardEvidence is not null,
            outOfSampleSharpeRatio: walkForwardEvidence?.OutOfSampleSharpeRatio ?? 0.0,
            walkForwardDegradationRatio: walkForwardEvidence?.DegradationRatio ?? 0.0,
            minOutOfSampleSharpe: effectiveCriteria.MinOutOfSampleSharpe,
            minWalkForwardDegradationRatio: effectiveCriteria.MinWalkForwardDegradationRatio,
            outOfSampleMaxDrawdownPercent: walkForwardEvidence?.OutOfSampleMaxDrawdownPercent ?? 0m,
            maxOutOfSampleDrawdownPercent: effectiveCriteria.MaxOutOfSampleDrawdownPercent);
        var policyDecision = Interop.PromotionInterop.EvaluatePromotionPolicy(policyInput);
        var hasBrokerageGap = brokerageValidation?.HasBlockingGap == true;
        var eligible = policyDecision.Eligible && !hasBrokerageGap;
        var requiresManualOverride =
            string.Equals(policyDecision.Outcome, "requires_manual_override", StringComparison.OrdinalIgnoreCase) ||
            (targetMode == RunType.Live && hasBrokerageGap);
        var requiresHumanApproval =
            requiresManualOverride ||
            string.Equals(policyDecision.Outcome, "requires_human_review", StringComparison.OrdinalIgnoreCase);
        var blockingReasons = new List<string>();
        if (policyDecision.Reasons.Length > 0)
        {
            blockingReasons.AddRange(policyDecision.Reasons);
        }

        if (walkForwardRefusal is not null)
            blockingReasons.Add(walkForwardRefusal);

        if (targetMode == RunType.Live && brokerageValidation is not null && brokerageValidation.Findings.Count > 0)
        {
            blockingReasons.AddRange(brokerageValidation.Findings);
        }

        // A latest retained review that concludes against this paper run is conflicting evidence.
        // It holds the live promotion back whatever the policy decided; a later supporting review lifts it.
        var paperReviewHold = targetMode == RunType.Live && _paperReviews is not null
            ? await _paperReviews.GetLivePromotionHoldAsync(run, scope, ct).ConfigureAwait(false)
            : null;
        if (paperReviewHold is not null)
        {
            eligible = false;
            blockingReasons.Add(paperReviewHold);
        }

        // Selection from many variants is a policy rule, not only a disclosure (backtesting-008):
        // the best of N variants has to beat what N no-skill variants would show by chance.
        var (disclosures, selection) = await BuildDisclosuresAsync(run, scope, ct).ConfigureAwait(false);
        var selectionHold = SelectionHold(selection, effectiveCriteria.MinDeflatedSharpeProbability);
        if (selectionHold is not null)
        {
            eligible = false;
            blockingReasons.Add(selectionHold);
        }

        var requiredManualOverrideKind = string.IsNullOrWhiteSpace(policyDecision.RequiredManualOverrideKind)
            ? requiresManualOverride && targetMode == RunType.Live
                ? ExecutionManualOverrideKinds.AllowLivePromotion
                : null
            : policyDecision.RequiredManualOverrideKind;
        var blockingReasonSet = blockingReasons.Count > 0
            ? blockingReasons
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : null;
        var reason = policyDecision.Outcome switch
        {
            "approved" when hasBrokerageGap && brokerageValidation is not null => brokerageValidation.Summary,
            "approved" when paperReviewHold is not null => "Promotion is held by the latest retained review of the paper run.",
            "approved" when selectionHold is not null => "Promotion is held because the run was selected from variants and may be luck.",
            "approved" => "Meets all promotion policy gates.",
            "requires_human_review" => "Promotion requires operator promotion review.",
            "requires_manual_override" => "Promotion requires a manual override.",
            "blocked" => "Promotion is blocked by policy.",
            _ when hasBrokerageGap && brokerageValidation is not null => brokerageValidation.Summary,
            _ => "Promotion policy decision unavailable."
        };

        var citableEvidence = ReadCitableEvidence(run, targetMode);
        var coolingOff = await ReadCoolingOffAsync(run, targetMode, ct).ConfigureAwait(false);
        var approvalBlockers = ReadApprovalBlockers(run, targetMode, citableEvidence);
        if (coolingOff is { IsActive: true })
            approvalBlockers = [.. approvalBlockers, new PromotionApprovalBlocker(PromotionCoolingOff.BlockerCode, coolingOff.Describe())];
        if (await ReadRetirementBlockerAsync(run, ct).ConfigureAwait(false) is { } retired)
            approvalBlockers = [.. approvalBlockers, new PromotionApprovalBlocker(PromotionApprovalBlockerCodes.RunRetired, retired)];
        var theses = await ReadThesesAsync(run, scope, ct).ConfigureAwait(false);
        var crossEngine = await ReadCrossEngineReproductionAsync(run, ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Promotion evaluation for run {RunId}: eligible={Eligible}, target={Target}, sharpe={Sharpe:F3}",
            runId, eligible, targetMode, metrics.SharpeRatio);

        return new PromotionEvaluationResult(
            RunId: runId,
            StrategyId: run.StrategyId,
            StrategyName: run.StrategyName,
            SourceMode: run.RunType,
            TargetMode: targetMode,
            IsEligible: eligible,
            SharpeRatio: metrics.SharpeRatio,
            MaxDrawdownPercent: metrics.MaxDrawdownPercent,
            TotalReturn: metrics.TotalReturn,
            Reason: reason,
            Found: true,
            Ready: true,
            RequiresHumanApproval: requiresHumanApproval,
            RequiresManualOverride: requiresManualOverride,
            RequiredManualOverrideKind: requiredManualOverrideKind,
            BlockingReasons: blockingReasonSet)
        {
            StrategyArtifactId = run.StrategyArtifactId,
            RequiresWalkForwardEvidence = effectiveCriteria.RequireWalkForwardEvidenceForLive && targetMode == RunType.Live,
            WalkForwardEvidence = walkForwardEvidence,
            Disclosures = disclosures,
            Selection = selection,
            ChecklistItems = PromotionApprovalChecklist.CreateRequiredFor(targetMode),
            CitableEvidenceReferences = citableEvidence,
            ApprovalBlockers = approvalBlockers,
            CoolingOff = coolingOff,
            Theses = theses,
            CrossEngineReproduction = crossEngine
        };
    }

    /// <summary>
    /// Approves a promotion: creates a new run entry for the target mode and records the audit trail.
    /// </summary>
    public Task<PromotionDecisionResult> ApproveAsync(
        PromotionApprovalRequest request,
        CancellationToken ct = default) =>
        ApproveCoreAsync(request, scope: null, ct);

    /// <summary>
    /// Approves a promotion only when the source run exactly matches the trusted tenant and
    /// company scope.
    /// </summary>
    public Task<PromotionDecisionResult> ApproveAsync(
        PromotionApprovalRequest request,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ApproveCoreAsync(request, scope, ct);
    }

    private async Task<PromotionDecisionResult> ApproveCoreAsync(
        PromotionApprovalRequest request,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.ApprovedBy))
        {
            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: "Promotion approval requires an approver.");
        }

        if (string.IsNullOrWhiteSpace(request.ApprovalReason))
        {
            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: "Promotion approval requires an approval reason.");
        }

        return await ApproveSingleDecisionAsync(request, scope, ct).ConfigureAwait(false);
    }

    private async Task<PromotionDecisionResult> ApproveSingleDecisionAsync(
        PromotionApprovalRequest request,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {

        var run = await FindRunAsync(request.RunId, scope, ct).ConfigureAwait(false);
        if (run?.Metrics is null || !run.EndedAt.HasValue)
        {
            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: "Run not found, incomplete, or has no metrics.");
        }

        if (!HasSuccessfulRetainedCompletion(run))
        {
            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: "Run did not complete successfully. Resolve failed cleanup or reconcile terminal evidence before promotion.");
        }

        if (await CheckRevisionProvenanceAsync(run, ct).ConfigureAwait(false) is { } revisionBlocker)
            return new PromotionDecisionResult(false, null, null, revisionBlocker);

        if (run.RunType == RunType.Live)
        {
            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: "Live runs cannot be promoted further.");
        }

        var targetRunType = run.RunType == RunType.Backtest ? RunType.Paper : RunType.Live;
        if (targetRunType == RunType.Paper && request.LiveAuthorization is not null)
            return new(false, null, null, "Live authorization applies only to a reviewed Paper run.");

        // A retired run stays retired: its post-mortem is the record of the decision to stop
        // trading it, so neither a new approval nor a retry of an earlier one promotes it.
        if (await ReadRetirementBlockerAsync(run, ct).ConfigureAwait(false) is { } retiredReason)
            return new PromotionDecisionResult(false, null, null, retiredReason, BlockerCode: PromotionApprovalBlockerCodes.RunRetired);

        var existingDecision = await FindExistingDecisionAsync(run, targetRunType, ct).ConfigureAwait(false);
        if (existingDecision is not null)
        {
            if (!string.Equals(
                    existingDecision.Decision,
                    PromotionDecisionKinds.Approved,
                    StringComparison.OrdinalIgnoreCase))
            {
                return CreateApprovalRetryResult(existingDecision);
            }

            return await ReserveAndMaterializeApprovedDecisionAsync(
                    run,
                    existingDecision,
                    ct)
                .ConfigureAwait(false);
        }

        StrategyLiveAuthorization? liveAuthorization = null;
        if (targetRunType == RunType.Live && _liveAuthorizations is not null)
        {
            var grant = await _liveAuthorizations.PrepareGrantAsync(run, request.LiveAuthorization, ct).ConfigureAwait(false);
            if (grant.Grant is null)
                return new(false, null, null, grant.Failure ?? "Live authorization could not be established.");
            liveAuthorization = grant.Grant;
        }

        var approvalChecklist = PromotionApprovalChecklist.Normalize(request.ApprovalChecklist);
        var evidenceReferences = NormalizeEvidenceReferences(request.EvidenceReferences);
        var auditReference = Guid.NewGuid().ToString("N");

        // Solo-operator cooling-off: a live approval waits until the revision has stood unchanged
        // for the configured period. No reviewer input or override shortens it.
        if (await ReadCoolingOffAsync(run, targetRunType, ct).ConfigureAwait(false) is { IsActive: true } coolingOff)
        {
            var reason = coolingOff.Describe();
            await RecordPromotionAuditAsync(
                action: "PromotionBlocked",
                outcome: "Blocked",
                actor: request.ApprovedBy,
                runId: run.RunId,
                promotionId: null,
                message: reason,
                reason: "PromotionCoolingOff",
                scope: BuildPromotionAuditScope(run, targetRunType),
                metadata: BuildPromotionControlMetadata(
                    run,
                    targetRunType,
                    request.ManualOverrideId,
                    approvalChecklist,
                    evidenceReferences,
                    auditReference,
                    reason),
                ct).ConfigureAwait(false);
            return new PromotionDecisionResult(false, null, null, reason, BlockerCode: PromotionCoolingOff.BlockerCode);
        }

        var evaluation = await EvaluateCoreAsync(
                run.RunId,
                criteria: null,
                scope: scope,
                ct: ct)
            .ConfigureAwait(false);
        if (!evaluation.IsEligible)
        {
            if (targetRunType == RunType.Live)
            {
                var reason = evaluation.BlockingReasons?.FirstOrDefault()
                    ?? evaluation.Reason
                    ?? "Promotion gate is blocked.";
                await RecordPromotionAuditAsync(
                    action: "PromotionBlocked",
                    outcome: "Blocked",
                    actor: request.ApprovedBy,
                    runId: run.RunId,
                    promotionId: null,
                    message: reason,
                    reason: "LivePromotionPolicyBlocked",
                    scope: BuildPromotionAuditScope(run, targetRunType),
                    metadata: BuildPromotionControlMetadata(
                        run,
                        targetRunType,
                        request.ManualOverrideId,
                        approvalChecklist,
                        evidenceReferences,
                        auditReference,
                        reason),
                    ct).ConfigureAwait(false);
            }

            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: evaluation.BlockingReasons?.FirstOrDefault()
                    ?? evaluation.Reason
                    ?? "Promotion gate is blocked.");
        }

        // W9-TRUTH-001: a run whose figures derive from simulated, seeded, or sample data
        // carries a blocking simulation provenance mark and can never be approved into
        // promotion evidence — fail closed before any checklist or evidence evaluation.
        if (DescribeSimulatedProvenance(run) is { } provenanceReason)
        {
            await RecordPromotionAuditAsync(
                action: "PromotionBlocked",
                outcome: "Blocked",
                actor: request.ApprovedBy,
                runId: run.RunId,
                promotionId: null,
                message: provenanceReason,
                reason: "PromotionSimulatedProvenanceBlocked",
                scope: BuildPromotionAuditScope(run, targetRunType),
                metadata: BuildPromotionControlMetadata(
                    run,
                    targetRunType,
                    request.ManualOverrideId,
                    approvalChecklist,
                    evidenceReferences,
                    auditReference,
                    provenanceReason),
                ct).ConfigureAwait(false);

            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: provenanceReason);
        }

        var missingChecklistItems = PromotionApprovalChecklist.GetMissingRequiredItems(targetRunType, approvalChecklist);
        if (missingChecklistItems.Length > 0)
        {
            var reason = $"Promotion approval checklist is incomplete: {string.Join(", ", missingChecklistItems)}.";
            if (targetRunType == RunType.Live)
            {
                await RecordPromotionAuditAsync(
                    action: "PromotionBlocked",
                    outcome: "Blocked",
                    actor: request.ApprovedBy,
                    runId: run.RunId,
                    promotionId: null,
                    message: reason,
                    reason: "PromotionChecklistIncomplete",
                    scope: BuildPromotionAuditScope(run, targetRunType),
                    metadata: BuildPromotionControlMetadata(
                        run,
                        targetRunType,
                        request.ManualOverrideId,
                        approvalChecklist,
                        evidenceReferences,
                        auditReference,
                        reason),
                    ct).ConfigureAwait(false);
            }

            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: reason);
        }

        var missingEvidenceRequirements = GetMissingEvidenceRequirements(targetRunType, evidenceReferences);
        if (missingEvidenceRequirements.Length > 0)
        {
            var reason = $"{GetPromotionPath(targetRunType)} promotion evidence is incomplete: {string.Join(", ", missingEvidenceRequirements)}.";
            await RecordPromotionAuditAsync(
                action: "PromotionBlocked",
                outcome: "Blocked",
                actor: request.ApprovedBy,
                runId: run.RunId,
                promotionId: null,
                message: reason,
                reason: "PromotionEvidenceIncomplete",
                scope: BuildPromotionAuditScope(run, targetRunType),
                metadata: BuildPromotionControlMetadata(
                    run,
                    targetRunType,
                    request.ManualOverrideId,
                    approvalChecklist,
                    evidenceReferences,
                    auditReference,
                    reason),
                ct).ConfigureAwait(false);

            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: reason);
        }

        var invalidEvidenceReferences = GetInvalidEvidenceReferences(
                targetRunType,
                evidenceReferences,
                request.ManualOverrideId)
            .Concat(GetInvalidSourceRunEvidenceReferences(run, targetRunType, evidenceReferences))
            .Concat(await GetInvalidPaperReviewReferencesAsync(run, targetRunType, evidenceReferences, scope, ct).ConfigureAwait(false))
            .Concat(await GetInvalidDeploymentDraftReferencesAsync(run, targetRunType, evidenceReferences, scope, ct).ConfigureAwait(false))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (invalidEvidenceReferences.Length > 0)
        {
            var reason = $"{GetPromotionPath(targetRunType)} promotion evidence references are invalid: {string.Join(", ", invalidEvidenceReferences)}.";
            await RecordPromotionAuditAsync(
                action: "PromotionBlocked",
                outcome: "Blocked",
                actor: request.ApprovedBy,
                runId: run.RunId,
                promotionId: null,
                message: reason,
                reason: "PromotionEvidenceInvalid",
                scope: BuildPromotionAuditScope(run, targetRunType),
                metadata: BuildPromotionControlMetadata(
                    run,
                    targetRunType,
                    request.ManualOverrideId,
                    approvalChecklist,
                    evidenceReferences,
                    auditReference,
                    reason),
                ct).ConfigureAwait(false);

            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: reason);
        }

        var checklistReviews = NormalizeChecklistReviews(request.ChecklistReviews);
        if ((ValidateChecklistReviews(targetRunType, checklistReviews, evidenceReferences)
            ?? ValidateAcknowledgements(request.AcknowledgedDisclosures, evaluation)) is { } reviewBlocker)
        {
            await RecordPromotionAuditAsync(
                action: "PromotionBlocked",
                outcome: "Blocked",
                actor: request.ApprovedBy,
                runId: run.RunId,
                promotionId: null,
                message: reviewBlocker,
                reason: "PromotionReviewIncomplete",
                scope: BuildPromotionAuditScope(run, targetRunType),
                metadata: BuildPromotionControlMetadata(
                    run,
                    targetRunType,
                    request.ManualOverrideId,
                    approvalChecklist,
                    evidenceReferences,
                    auditReference,
                    reviewBlocker),
                ct).ConfigureAwait(false);
            return new PromotionDecisionResult(false, null, null, reviewBlocker);
        }

        var newRunId = Guid.NewGuid().ToString("N");

        if (targetRunType == RunType.Live && _operatorControls is not null)
        {
            var controlDecision = _operatorControls.EvaluateLivePromotion(run.RunId, run.StrategyId, request.ManualOverrideId);
            if (!controlDecision.IsAllowed)
            {
                await RecordPromotionAuditAsync(
                    action: "PromotionBlocked",
                    outcome: "Blocked",
                    actor: request.ApprovedBy,
                    runId: run.RunId,
                    promotionId: null,
                    message: controlDecision.RejectReason ?? "Promotion blocked by execution controls.",
                    reason: "ExecutionControlsBlocked",
                    scope: BuildPromotionAuditScope(run, targetRunType),
                    metadata: BuildPromotionControlMetadata(
                        run,
                        targetRunType,
                        request.ManualOverrideId,
                        approvalChecklist,
                        evidenceReferences,
                        auditReference,
                        controlDecision.RejectReason),
                    ct).ConfigureAwait(false);

                return new PromotionDecisionResult(
                    Success: false,
                    PromotionId: null,
                    NewRunId: null,
                    Reason: controlDecision.RejectReason ?? "Promotion blocked by execution controls.");
            }
        }

        var promotionRecord = _promoter.CreatePromotionRecord(
            run.Metrics,
            run.StrategyId,
            run.StrategyName,
            run.RunType,
            targetRunType,
            run.RunId,
            newRunId,
            PromotionDecisionKinds.Approved,
            approvedBy: request.ApprovedBy,
            approvalReason: request.ApprovalReason,
            reviewNotes: request.ReviewNotes,
            approvalChecklist: approvalChecklist,
            evidenceReferences: evidenceReferences,
            manualOverrideId: request.ManualOverrideId,
            auditReference: auditReference) with
        {
            StrategyArtifactId = run.StrategyArtifactId,
            LiveAuthorization = liveAuthorization,
            ChecklistReviews = checklistReviews,
            Disclosures = [.. evaluation.Disclosures],
            ExpectedBehaviour = await BuildExpectedBehaviourAsync(run, ct).ConfigureAwait(false),
            AcknowledgedDisclosures = request.AcknowledgedDisclosures is null ? null
                : [.. evaluation.Disclosures.Select(static disclosure => disclosure.Id)
                    .Where(id => request.AcknowledgedDisclosures.Contains(id, StringComparer.Ordinal))]
        };
        if (DesignerStrategyVersion.Read(run) is { } strategyVersion)
            promotionRecord = promotionRecord with
            {
                StrategyVersionSha256 = strategyVersion,
                SourceInputHashSha256 = run.InputHashSha256
            };
        if (!TryValidatePromotionRecord(promotionRecord, out var validationError))
        {
            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: validationError ?? "Promotion approval record is invalid.");
        }

        return await ReserveAndMaterializeApprovedDecisionAsync(run, promotionRecord, ct)
            .ConfigureAwait(false);
    }

    private async Task<PromotionDecisionResult> ReserveAndMaterializeApprovedDecisionAsync(
        StrategyRunEntry sourceRun,
        StrategyPromotionRecord candidate,
        CancellationToken ct)
    {
        PromotionDecisionReservation reservation;
        try
        {
            reservation = await _promotionRecordStore
                .ReserveFirstDecisionAsync(candidate, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Promotion decision for source run {RunId} could not be durably reserved; no target run was created.",
                sourceRun.RunId);
            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: "Promotion decision could not be durably recorded; no target run was created or launched.");
        }

        StrategyRunEntry launchTarget;
        PromotionDecisionResult decision;
        await using (reservation)
        {
            var promotionRecord = reservation.Record;
            if (!string.Equals(
                    promotionRecord.Decision,
                    PromotionDecisionKinds.Approved,
                    StringComparison.OrdinalIgnoreCase))
            {
                return CreateApprovalRetryResult(promotionRecord);
            }

            if (string.IsNullOrWhiteSpace(promotionRecord.TargetRunId))
            {
                return CreateDurableApprovalCompletionFailure(
                    promotionRecord,
                    "The retained approval has no target run id; no runnable target was created.");
            }

            if (!string.Equals(sourceRun.StrategyArtifactId, promotionRecord.StrategyArtifactId, StringComparison.Ordinal) ||
                (promotionRecord.TargetRunType == RunType.Live && _liveAuthorizations is not null &&
                 promotionRecord.LiveAuthorization is null))
                return CreateDurableApprovalCompletionFailure(promotionRecord,
                    "This decision lacks authority for the retained artifact. Review a fresh Paper run.");

            if (_liveAuthorizations is not null &&
                await _liveAuthorizations.GetWithdrawalAsync(promotionRecord, CancellationToken.None).ConfigureAwait(false) is { } withdrawal)
                return CreateDurableApprovalCompletionFailure(promotionRecord, $"{withdrawal.Reason} Review a fresh Paper run.");

            StrategyRunEntry? retainedTarget;
            try
            {
                retainedTarget = await _repository
                    .GetRunByIdAsync(promotionRecord.TargetRunId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Promotion {PromotionId} is durable, but target run {TargetRunId} could not be inspected.",
                    promotionRecord.PromotionId,
                    promotionRecord.TargetRunId);
                return CreateDurableApprovalCompletionFailure(
                    promotionRecord,
                    "The promotion decision is durable, but target-run state could not be inspected; no launch was attempted.");
            }

            if (retainedTarget is not null)
            {
                var retainedTargetError = GetRetainedTargetValidationError(
                    sourceRun,
                    promotionRecord,
                    retainedTarget);
                return retainedTargetError is null
                    ? CreateApprovalRetryResult(promotionRecord)
                    : CreateDurableApprovalCompletionFailure(promotionRecord, retainedTargetError);
            }

            if (promotionRecord.TargetRunType == RunType.Live)
            {
                var sourceScope = StrategyRunRepositoryVisibility.TryGetRetainedScope(sourceRun, out var retainedScope)
                    ? new StrategyRunReadScope(retainedScope.TenantId, retainedScope.CompanyId)
                    : null;
                var currentEvaluation = await EvaluateCoreAsync(
                    sourceRun.RunId, criteria: null, scope: sourceScope, ct: CancellationToken.None).ConfigureAwait(false);
                if (!currentEvaluation.IsEligible)
                {
                    return CreateDurableApprovalCompletionFailure(
                        promotionRecord,
                        "The retained approval cannot create a live target until current policy gates pass: " +
                        (currentEvaluation.BlockingReasons?.FirstOrDefault() ?? currentEvaluation.Reason));
                }

                // The review an approval cited must still stand when a retained approval is completed later.
                var retainedCitations = await GetInvalidPaperReviewReferencesAsync(
                        sourceRun, RunType.Live, NormalizeEvidenceReferences(promotionRecord.EvidenceReferences),
                        sourceScope, CancellationToken.None)
                    .ConfigureAwait(false);
                if (retainedCitations.Length > 0)
                {
                    return CreateDurableApprovalCompletionFailure(
                        promotionRecord,
                        "The retained approval cannot create a live target because its paper review citation no longer stands: " +
                        string.Join(", ", retainedCitations));
                }

                var retainedApprovalControl = _operatorControls?.EvaluateLivePromotion(
                    sourceRun.RunId, sourceRun.StrategyId, promotionRecord.ManualOverrideId);
                if (retainedApprovalControl?.IsAllowed != true)
                {
                    return CreateDurableApprovalCompletionFailure(
                        promotionRecord,
                        retainedApprovalControl?.RejectReason ?? "Execution operator controls are unavailable for the retained approval.");
                }
            }

            // Once the decision is durable, complete its governance and target materialization
            // non-cancellably. Cancellation cannot be allowed to strand an approved decision after
            // commit while exposing an unaudited or request-owned target id.
            try
            {
                await EnsurePromotionApprovalAuditAsync(
                        sourceRun,
                        promotionRecord,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Promotion {PromotionId} is durable, but its approval audit could not be retained; target run {TargetRunId} was not created.",
                    promotionRecord.PromotionId,
                    promotionRecord.TargetRunId);
                return CreateDurableApprovalCompletionFailure(
                    promotionRecord,
                    "The promotion decision is durable, but approval audit retention failed; no target run was created or launched.");
            }

            var promotedRun = CreatePromotedRun(sourceRun, promotionRecord);
            try
            {
                await _repository
                    .RecordRunAsync(promotedRun, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Promotion {PromotionId} is durable and audited, but target run {TargetRunId} could not be recorded.",
                    promotionRecord.PromotionId,
                    promotionRecord.TargetRunId);
                return CreateDurableApprovalCompletionFailure(
                    promotionRecord,
                    "The promotion decision is durable and audited, but its target run could not be recorded; no launch was attempted.");
            }

            _logger.LogInformation(
                "Promoted strategy {StrategyId} from {Source} to {Target}: promotionId={PromotionId}, newRunId={NewRunId}",
                sourceRun.StrategyId,
                sourceRun.RunType,
                promotionRecord.TargetRunType,
                promotionRecord.PromotionId,
                promotedRun.RunId);

            launchTarget = promotedRun;
            decision = new PromotionDecisionResult(
                Success: true,
                PromotionId: promotionRecord.PromotionId,
                NewRunId: promotedRun.RunId,
                Reason: reservation.WasAppended
                    ? $"Strategy promoted from {sourceRun.RunType} to {promotionRecord.TargetRunType}."
                    : $"Durable promotion from {sourceRun.RunType} to {promotionRecord.TargetRunType} was repaired with its retained target run.",
                AuditReference: promotionRecord.AuditReference,
                ApprovedBy: promotionRecord.ApprovedBy);
        }

        await ActivatePromotedRunAsync(launchTarget, CancellationToken.None).ConfigureAwait(false);
        return decision;
    }

    private async Task EnsurePromotionApprovalAuditAsync(
        StrategyRunEntry sourceRun,
        StrategyPromotionRecord promotionRecord,
        CancellationToken ct)
    {
        if (_auditTrail is null)
        {
            return;
        }

        var retainedAudit = await _auditTrail.GetAllAsync(ct).ConfigureAwait(false);
        if (retainedAudit.Any(entry =>
                string.Equals(entry.Category, "Promotion", StringComparison.Ordinal) &&
                string.Equals(entry.Action, "PromotionApproved", StringComparison.Ordinal) &&
                string.Equals(entry.CorrelationId, promotionRecord.PromotionId, StringComparison.Ordinal)))
        {
            return;
        }

        await RecordPromotionAuditAsync(
            action: "PromotionApproved",
            outcome: "Approved",
            actor: promotionRecord.ApprovedBy,
            runId: promotionRecord.SourceRunId,
            promotionId: promotionRecord.PromotionId,
            message: promotionRecord.ApprovalReason,
            reason: promotionRecord.TargetRunType == RunType.Live
                ? "HumanApprovedLivePromotion"
                : "HumanApprovedPromotion",
            scope: BuildPromotionAuditScope(sourceRun, promotionRecord.TargetRunType),
            metadata: BuildPromotionRecordMetadata(promotionRecord),
            ct).ConfigureAwait(false);
    }

    internal static StrategyRunEntry CreatePromotedRun(
        StrategyRunEntry sourceRun,
        StrategyPromotionRecord promotionRecord)
    {
        var target = new StrategyRunEntry(
            RunId: promotionRecord.TargetRunId!,
            StrategyId: sourceRun.StrategyId,
            StrategyName: sourceRun.StrategyName,
            RunType: promotionRecord.TargetRunType,
            StartedAt: promotionRecord.PromotedAt,
            EndedAt: null,
            Metrics: null,
            PortfolioId: $"{sourceRun.StrategyId}-{promotionRecord.TargetRunType.ToString().ToLowerInvariant()}-portfolio",
            LedgerReference: $"{sourceRun.StrategyId}-{promotionRecord.TargetRunType.ToString().ToLowerInvariant()}-ledger",
            AuditReference: promotionRecord.AuditReference,
            Engine: promotionRecord.TargetRunType == RunType.Paper ? "BrokerPaper" : "BrokerLive",
            ParameterSet: sourceRun.ParameterSet,
            RetainedEvidenceReferences: sourceRun.RetainedEvidenceReferences,
            ParentRunId: sourceRun.RunId,
            FundProfileId: sourceRun.FundProfileId,
            FundDisplayName: sourceRun.FundDisplayName,
            FundAccountId: sourceRun.FundAccountId,
            DatasetReference: promotionRecord.StrategyVersionSha256 is null ? null : sourceRun.DatasetReference,
            FeedReference: promotionRecord.StrategyVersionSha256 is null ? null : sourceRun.FeedReference,
            DataProvenanceToken: promotionRecord.StrategyVersionSha256 is null ? null : sourceRun.DataProvenanceToken,
            ExecutionRealism: promotionRecord.StrategyVersionSha256 is not null || promotionRecord.StrategyArtifactId is not null
                ? sourceRun.ExecutionRealism : null);
        return promotionRecord.StrategyArtifactId is { } artifactId ? target.WithStrategyArtifact(artifactId) : target;
    }

    private static string? GetRetainedTargetValidationError(
        StrategyRunEntry sourceRun,
        StrategyPromotionRecord promotionRecord,
        StrategyRunEntry retainedTarget)
    {
        if (!string.Equals(retainedTarget.RunId, promotionRecord.TargetRunId, StringComparison.Ordinal) ||
            !string.Equals(retainedTarget.ParentRunId, sourceRun.RunId, StringComparison.Ordinal) ||
            !string.Equals(retainedTarget.StrategyId, sourceRun.StrategyId, StringComparison.Ordinal) ||
            retainedTarget.FundAccountId != sourceRun.FundAccountId ||
            !string.Equals(retainedTarget.StrategyArtifactId, promotionRecord.StrategyArtifactId, StringComparison.Ordinal) ||
            !string.Equals(sourceRun.StrategyArtifactId, promotionRecord.StrategyArtifactId, StringComparison.Ordinal) ||
            retainedTarget.RunType != promotionRecord.TargetRunType ||
            !string.Equals(retainedTarget.AuditReference, promotionRecord.AuditReference, StringComparison.Ordinal) ||
            !string.Equals(DesignerStrategyVersion.Read(retainedTarget), promotionRecord.StrategyVersionSha256, StringComparison.Ordinal))
        {
            return "The retained target run conflicts with the durable promotion decision; no launch was attempted.";
        }

        return null;
    }

    private async Task<string?> CheckRevisionProvenanceAsync(StrategyRunEntry run, CancellationToken ct)
    {
        if (run.StrategyId.StartsWith(StrategyArtifact.ComposedResearchPrefix, StringComparison.Ordinal))
            return "Composed economic research artifacts cannot be promoted without an approved execution adapter.";
        if (DesignerStrategyVersion.Read(run) is null)
        {
            // Without an artifact the promoted run cannot be tied to the revision that was tested.
            return StrategyArtifact.IsValidId(run.StrategyArtifactId)
                ? null
                : "The run has no retained strategy artifact. Run the strategy again so the tested revision is retained before promoting it.";
        }
        if (!DesignerStrategyVersion.HasRetainedProvenance(run) ||
            !string.Equals(run.DataProvenanceToken, "real", StringComparison.OrdinalIgnoreCase))
            return "Simulated Designer data cannot enter ordinary promotion evidence.";
        if (run.RunType != RunType.Backtest)
            return "Versioned Designer strategies support paper execution only.";
        if (_scopedDesigns is null || run.FundAccountId is null ||
            !StrategyRunRepositoryVisibility.TryGetRetainedScope(run, out var retainedScope) ||
            run.ParameterSet is not { } parameters ||
            !parameters.TryGetValue(DesignerDocumentLiveSource.DesignerDocumentParameterKey, out var documentId))
            return "The Designer run is missing scoped strategy authority.";

        var scope = new StrategyRunReadScope(retainedScope.TenantId, retainedScope.CompanyId);
        var draft = await _scopedDesigns.GetAsync(scope, documentId, revision: null, ct).ConfigureAwait(false);
        return draft is not null &&
            string.Equals(draft.Revision, parameters.GetValueOrDefault(DesignerStrategyVersion.DraftRevisionKey), StringComparison.Ordinal) &&
            DesignerStrategyVersion.Matches(draft, parameters)
            ? null : "The saved design changed. Backtest the current revision before reviewing it.";
    }

    public async Task<StrategyPromotionRecord?> FindLiveAuthorizationAsync(
        string authorizationId, StrategyRunReadScope scope, CancellationToken ct)
    {
        var records = await _promotionRecordStore.LoadAllAsync(ct).ConfigureAwait(false);
        var promotion = records.FirstOrDefault(record => record.PromotionId == authorizationId &&
            record.TargetRunType == RunType.Live && record.LiveAuthorization is not null);
        return promotion is not null && await FindRunAsync(promotion.SourceRunId, scope, ct).ConfigureAwait(false) is not null
            ? promotion : null;
    }

    public Task<StrategyLiveAuthorizationRevocation> RevokeLiveAuthorizationAsync(
        StrategyPromotionRecord promotion, string actor, string reason, CancellationToken ct) =>
        (_liveAuthorizations ?? throw new InvalidOperationException("Live authorization is unavailable."))
        .RevokeAsync(promotion, actor, reason, ct);

    public async Task<(bool TargetsLive, Guid? FundAccountId)> GetPromotionAuthorityScopeAsync(
        string runId, StrategyRunReadScope scope, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(runId))
            return (false, null);
        var run = await FindRunAsync(runId, scope, ct).ConfigureAwait(false);
        return (run?.RunType == RunType.Paper, run?.FundAccountId);
    }

    private static PromotionDecisionResult CreateDurableApprovalCompletionFailure(
        StrategyPromotionRecord promotionRecord,
        string reason) =>
        new(
            Success: false,
            PromotionId: promotionRecord.PromotionId,
            NewRunId: promotionRecord.TargetRunId,
            Reason: reason,
            AuditReference: promotionRecord.AuditReference,
            ApprovedBy: promotionRecord.ApprovedBy);

    /// <summary>
    /// Hands the newly recorded target run to the live trading engine. Activation failures are
    /// deliberately non-fatal: the promotion decision is already durable, the run entry stays
    /// retained, and the engine's startup resume sweep (or a manual restart) can activate it later.
    /// </summary>
    private async Task ActivatePromotedRunAsync(StrategyRunEntry newRun, CancellationToken ct)
    {
        if (_runLauncher is null)
        {
            _logger.LogWarning(
                "Promoted run {RunId} ({RunType}) was recorded but no run launcher is configured; the run will not execute until an engine activates it.",
                newRun.RunId, newRun.RunType);
            return;
        }

        try
        {
            var launch = await _runLauncher.TryLaunchAsync(newRun, ct).ConfigureAwait(false);
            if (!launch.Launched)
            {
                _logger.LogWarning(
                    "Promoted run {RunId} ({RunType}) was recorded but not activated: {Reason}",
                    newRun.RunId, newRun.RunType, launch.Reason);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex,
                "Promoted run {RunId} ({RunType}) was recorded but its activation failed.",
                newRun.RunId, newRun.RunType);
        }
    }

    private async Task RecordPromotionAuditAsync(
        string action,
        string outcome,
        string? actor,
        string runId,
        string? promotionId,
        string? message,
        string reason,
        string scope,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken ct)
    {
        if (_auditTrail is null)
        {
            return;
        }

        await _auditTrail.RecordAsync(new ExecutionAuditEntry(
            AuditId: Guid.NewGuid().ToString("N"),
            Category: "Promotion",
            Action: action,
            Outcome: outcome,
            OccurredAt: DateTimeOffset.UtcNow,
            Actor: actor,
            RunId: runId,
            CorrelationId: promotionId,
            Message: message,
            Reason: reason,
            Scope: scope,
            Metadata: metadata), ct).ConfigureAwait(false);
    }

    private static string BuildPromotionAuditScope(StrategyRunEntry run, RunType targetRunType)
        => $"source:{run.RunId}/strategy:{run.StrategyId}/target:{targetRunType}";

    private static Dictionary<string, string> BuildPromotionRecordMetadata(StrategyPromotionRecord promotionRecord)
    {
        var checklist = promotionRecord.ApprovalChecklist ?? [];
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["decision"] = promotionRecord.Decision,
            ["sourceRunId"] = promotionRecord.SourceRunId,
            ["sourceRunType"] = promotionRecord.SourceRunType.ToString(),
            ["targetRunId"] = promotionRecord.TargetRunId ?? string.Empty,
            ["targetRunType"] = promotionRecord.TargetRunType.ToString(),
            ["manualOverrideId"] = promotionRecord.ManualOverrideId ?? string.Empty,
            ["requiredManualOverrideKind"] = promotionRecord.TargetRunType == RunType.Live
                ? ExecutionManualOverrideKinds.AllowLivePromotion
                : string.Empty,
            ["reviewNotes"] = promotionRecord.ReviewNotes ?? string.Empty,
            ["approvalChecklist"] = string.Join(",", checklist),
            ["approvalChecklistCount"] = checklist.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["evidenceReferences"] = string.Join(",", promotionRecord.EvidenceReferences ?? []),
            ["evidenceReferenceCount"] = (promotionRecord.EvidenceReferences?.Length ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["reviewedChecklistItemCount"] = (promotionRecord.ChecklistReviews?.Length ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["disclosures"] = string.Join(",", promotionRecord.Disclosures?.Select(static disclosure => disclosure.Id) ?? []),
            ["acknowledgedDisclosures"] = string.Join(",", promotionRecord.AcknowledgedDisclosures ?? []),
            ["auditReference"] = promotionRecord.AuditReference ?? string.Empty
        };
    }

    private static Dictionary<string, string> BuildPromotionControlMetadata(
        StrategyRunEntry run,
        RunType targetRunType,
        string? manualOverrideId,
        string[] approvalChecklist,
        string[] evidenceReferences,
        string auditReference,
        string? rejectReason)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            ["decision"] = PromotionDecisionKinds.Rejected,
            ["sourceRunId"] = run.RunId,
            ["sourceRunType"] = run.RunType.ToString(),
            ["targetRunType"] = targetRunType.ToString(),
            ["manualOverrideId"] = manualOverrideId ?? string.Empty,
            ["requiredManualOverrideKind"] = targetRunType == RunType.Live
                ? ExecutionManualOverrideKinds.AllowLivePromotion
                : string.Empty,
            ["approvalChecklist"] = string.Join(",", approvalChecklist),
            ["approvalChecklistCount"] = approvalChecklist.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["evidenceReferences"] = string.Join(",", evidenceReferences),
            ["evidenceReferenceCount"] = evidenceReferences.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["auditReference"] = auditReference,
            ["controlRejectReason"] = rejectReason ?? string.Empty
        };

    private static string[] NormalizeEvidenceReferences(string[]? evidenceReferences)
        => evidenceReferences?
            .Select(static item => item.Trim())
            .Where(static item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];

    private static string[] GetMissingEvidenceRequirements(
        RunType targetRunType,
        string[] evidenceReferences)
    {
        if (targetRunType is not (RunType.Paper or RunType.Live))
        {
            return [];
        }

        var evidenceSet = evidenceReferences
            .Select(PromotionEvidenceReference.GetRequirementKey)
            .Where(static item => item.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return PromotionApprovalChecklist
            .CreateRequiredFor(targetRunType)
            .Where(item => !evidenceSet.Contains(item))
            .ToArray();
    }

    private static string[] GetInvalidEvidenceReferences(
        RunType targetRunType,
        string[] evidenceReferences,
        string? manualOverrideId)
    {
        if (targetRunType is not (RunType.Paper or RunType.Live))
        {
            return [];
        }

        var invalid = new List<string>();
        foreach (var requiredItem in PromotionApprovalChecklist.CreateRequiredFor(targetRunType))
        {
            var reference = evidenceReferences.FirstOrDefault(item =>
                string.Equals(PromotionEvidenceReference.GetRequirementKey(item), requiredItem, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(reference))
            {
                continue;
            }

            var value = PromotionEvidenceReference.GetValue(reference);
            if (value.Length == 0)
            {
                invalid.Add($"{requiredItem} must include retained evidence after ':'");
                continue;
            }

            if (string.Equals(requiredItem, PromotionApprovalChecklist.LiveOverrideReviewed, StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(manualOverrideId))
            {
                invalid.Add($"{requiredItem} requires an active manual override id");
                continue;
            }

            if (string.Equals(requiredItem, PromotionApprovalChecklist.LiveOverrideReviewed, StringComparison.OrdinalIgnoreCase) &&
                !PromotionEvidenceReference.ContainsToken(value, manualOverrideId!))
            {
                invalid.Add($"{requiredItem} must reference active manual override {manualOverrideId}");
            }

            // Paper-to-live promotions must record which paper matching and cost model
            // versions produced the cited paper session (e.g. paper-match/1+paper-cost/1),
            // so promotion evidence names the execution realism policy behind it.
            if (string.Equals(requiredItem, PromotionApprovalChecklist.PaperExecutionModelReviewed, StringComparison.OrdinalIgnoreCase) &&
                (!value.Contains("paper-match/", StringComparison.OrdinalIgnoreCase)
                    || !value.Contains("paper-cost/", StringComparison.OrdinalIgnoreCase)))
            {
                invalid.Add($"{requiredItem} must record the paper matching and cost model versions (paper-match/<n>+paper-cost/<n>)");
            }
        }

        return invalid.ToArray();
    }

    /// <summary>
    /// Checks a paper-validation reference that names a retained review (<c>paper-review/{id}</c>)
    /// against that review: it must be the latest review of this paper run, support the next
    /// stage, and describe the figures the run retains now. A reference in any other form is left
    /// to the reviewer, as before. A named review that cannot be checked is never accepted.
    /// </summary>
    private async Task<string[]> GetInvalidPaperReviewReferencesAsync(
        StrategyRunEntry sourceRun,
        RunType targetRunType,
        string[] evidenceReferences,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        if (targetRunType != RunType.Live)
            return [];

        const string Item = PromotionApprovalChecklist.PaperValidationReviewed;
        var prefix = Meridian.Contracts.Workstation.StrategyRunReviewTokens.EvidenceReferencePrefix;
        var invalid = new List<string>();
        foreach (var reference in evidenceReferences)
        {
            if (!string.Equals(PromotionEvidenceReference.GetRequirementKey(reference), Item, StringComparison.OrdinalIgnoreCase))
                continue;

            var value = PromotionEvidenceReference.GetValue(reference);
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                // Text that mentions a review without naming it in the verified form would read
                // in the promotion record like a checked citation.
                if (value.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                    invalid.Add($"{Item} must start with {prefix} to name a retained review");
                continue;
            }

            if (_paperReviews is null)
            {
                invalid.Add($"{Item} names a retained review, and retained reviews cannot be read in this host");
                continue;
            }

            var failure = await _paperReviews
                .VerifyCitationAsync(sourceRun, scope, value[prefix.Length..], ct)
                .ConfigureAwait(false);
            if (failure is not null)
                invalid.Add($"{Item} {failure}");
        }

        return [.. invalid];
    }

    /// <summary>
    /// Checks every evidence reference that names a deployment draft
    /// (<c>DEPLOYMENT_DRAFT:deployment-draft/{id}@{revision}</c>) against that draft: it must be
    /// open, written for this source run and target, cited at its latest revision, and carry no
    /// blocking finding. Citing a draft is optional. A named draft that cannot be checked is never
    /// accepted, and a reference that mentions a draft in any other form is refused so it cannot
    /// read in the promotion record like a checked citation.
    /// </summary>
    private async Task<string[]> GetInvalidDeploymentDraftReferencesAsync(
        StrategyRunEntry sourceRun,
        RunType targetRunType,
        string[] evidenceReferences,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        const string Item = Meridian.Contracts.Workstation.StrategyDeploymentDraftTokens.EvidenceRequirementKey;
        var prefix = Meridian.Contracts.Workstation.StrategyDeploymentDraftTokens.EvidenceReferencePrefix;
        var invalid = new List<string>();
        var cited = 0;
        foreach (var reference in evidenceReferences)
        {
            var isDraftItem = string.Equals(
                PromotionEvidenceReference.GetRequirementKey(reference), Item, StringComparison.OrdinalIgnoreCase);
            var value = PromotionEvidenceReference.GetValue(reference);
            if (!isDraftItem)
            {
                if (reference.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                    invalid.Add($"a deployment draft must be cited as {Item}:{prefix}{{draftId}}@{{revision}}");
                continue;
            }

            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                invalid.Add($"{Item} must start with {prefix} to name a retained draft");
                continue;
            }

            if (++cited > 1)
            {
                invalid.Add($"{Item} can name one deployment draft");
                continue;
            }

            if (_deploymentDrafts is null)
            {
                invalid.Add($"{Item} names a retained draft, and retained drafts cannot be read in this host");
                continue;
            }

            var failure = await _deploymentDrafts
                .VerifyCitationAsync(sourceRun, targetRunType, scope, value[prefix.Length..], ct)
                .ConfigureAwait(false);
            if (failure is not null)
                invalid.Add($"{Item} {failure}");
        }

        return [.. invalid];
    }

    private static string GetPromotionPath(RunType targetRunType) =>
        targetRunType == RunType.Live ? "Paper -> Live" : "Backtest -> Paper";

    private static string[] GetInvalidSourceRunEvidenceReferences(
        StrategyRunEntry sourceRun,
        RunType targetRunType,
        string[] evidenceReferences)
    {
        if (targetRunType != RunType.Paper)
        {
            return [];
        }

        var retainedEvidence = sourceRun.RetainedEvidenceReferences
            .Select(static reference => reference.Trim())
            .Where(static reference => reference.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var requiresEvidenceVaultAuthority = StrategyRunRepositoryVisibility.IsCoveredCall(sourceRun.StrategyId) &&
            StrategyRunRepositoryVisibility.TryGetRetainedScope(sourceRun, out _);
        var invalid = new List<string>();

        foreach (var requiredItem in PromotionApprovalChecklist.CreateRequiredFor(targetRunType))
        {
            var reference = evidenceReferences.FirstOrDefault(item =>
                string.Equals(PromotionEvidenceReference.GetRequirementKey(item), requiredItem, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(reference))
            {
                continue;
            }

            var value = PromotionEvidenceReference.GetValue(reference);
            if (value.Length == 0)
            {
                continue;
            }

            if (!retainedEvidence.Contains(value))
            {
                invalid.Add($"{requiredItem} must match evidence retained on source run {sourceRun.RunId}");
                continue;
            }

            if (requiresEvidenceVaultAuthority && !EvidenceVaultReference.TryParseCanonical(value, out _))
            {
                invalid.Add($"{requiredItem} must reference evidence://evidence-vault/{{vaultId}}");
            }
        }

        return invalid.ToArray();
    }

    private static bool HasCoveredCallPerformance(BacktestResult result)
    {
        if (result.CoveredCallPerformance is not
            { CompletedOptionTrades: > 0, EquityCurve.Count: >= 2, HasAnnualizedRisk: true } performance)
        {
            return false;
        }

        var curve = performance.EquityCurve;
        var metrics = result.Metrics;
        var initial = metrics.InitialCapital;
        return initial > 0m && initial == result.Request.InitialCash && metrics.FinalEquity == curve[^1].Equity &&
            metrics.TotalReturn == (curve[^1].Equity - initial) / initial &&
            double.IsFinite(metrics.SharpeRatio) && metrics.MaxDrawdownPercent >= 0m &&
            curve.Zip(curve.Skip(1)).All(static pair => pair.First.Date < pair.Second.Date);
    }

    /// <summary>
    /// Rejects a promotion with a recorded reason.
    /// </summary>
    public Task<PromotionDecisionResult> RejectAsync(
        PromotionRejectionRequest request,
        CancellationToken ct = default) =>
        RejectCoreAsync(request, scope: null, ct);

    /// <summary>
    /// Rejects a promotion only when the source run exactly matches the trusted tenant and
    /// company scope.
    /// </summary>
    public Task<PromotionDecisionResult> RejectAsync(
        PromotionRejectionRequest request,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return RejectCoreAsync(request, scope, ct);
    }

    private async Task<PromotionDecisionResult> RejectCoreAsync(
        PromotionRejectionRequest request,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.RejectedBy))
        {
            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: "Promotion rejection requires an operator.");
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: "Promotion rejection requires a rationale.");
        }

        return await RejectSingleDecisionAsync(request, scope, ct).ConfigureAwait(false);
    }

    internal static bool HasSuccessfulRetainedCompletion(StrategyRunEntry run) =>
        run.EndedAt.HasValue &&
        run.LastLifecycleEvent == StrategyRunLifecycleEventType.Completed &&
        run.TerminalStatus is null or StrategyRunStatus.Completed or StrategyRunStatus.Stopped;

    private async Task<PromotionDecisionResult> RejectSingleDecisionAsync(
        PromotionRejectionRequest request,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {

        var run = await FindRunAsync(request.RunId, scope, ct).ConfigureAwait(false);
        if (run?.Metrics is null)
        {
            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: "Run not found or has no metrics available for rejection trace.");
        }

        var targetRunType = run.RunType == RunType.Backtest ? RunType.Paper : RunType.Live;
        var existingDecision = await FindExistingDecisionAsync(run, targetRunType, ct).ConfigureAwait(false);
        if (existingDecision is not null)
        {
            return await ReserveAndCompleteRejectionAsync(run, existingDecision, ct)
                .ConfigureAwait(false);
        }

        var auditReference = Guid.NewGuid().ToString("N");
        var promotionRecord = _promoter.CreatePromotionRecord(
            run.Metrics,
            run.StrategyId,
            run.StrategyName,
            run.RunType,
            targetRunType,
            run.RunId,
            targetRunId: null,
            decision: PromotionDecisionKinds.Rejected,
            approvedBy: request.RejectedBy,
            approvalReason: request.Reason,
            reviewNotes: request.ReviewNotes,
            manualOverrideId: request.ManualOverrideId,
            auditReference: auditReference);
        if (!TryValidatePromotionRecord(promotionRecord, out var validationError))
        {
            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: validationError ?? "Promotion rejection record is invalid.");
        }

        return await ReserveAndCompleteRejectionAsync(run, promotionRecord, ct)
            .ConfigureAwait(false);
    }

    private async Task<PromotionDecisionResult> ReserveAndCompleteRejectionAsync(
        StrategyRunEntry sourceRun,
        StrategyPromotionRecord candidate,
        CancellationToken ct)
    {
        PromotionDecisionReservation reservation;
        try
        {
            reservation = await _promotionRecordStore
                .ReserveFirstDecisionAsync(candidate, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Promotion rejection for source run {RunId} could not be durably reserved.",
                sourceRun.RunId);
            return new PromotionDecisionResult(
                Success: false,
                PromotionId: null,
                NewRunId: null,
                Reason: "Promotion rejection could not be durably recorded.");
        }

        await using (reservation)
        {
            var promotionRecord = reservation.Record;
            if (!string.Equals(
                    promotionRecord.Decision,
                    PromotionDecisionKinds.Rejected,
                    StringComparison.OrdinalIgnoreCase))
            {
                return CreateRejectionRetryResult(promotionRecord);
            }

            try
            {
                await EnsurePromotionRejectionAuditAsync(promotionRecord, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Promotion rejection {PromotionId} is durable, but its audit could not be retained.",
                    promotionRecord.PromotionId);
                return new PromotionDecisionResult(
                    Success: false,
                    PromotionId: promotionRecord.PromotionId,
                    NewRunId: null,
                    Reason: "Promotion rejection is durable, but its audit could not be retained.",
                    AuditReference: promotionRecord.AuditReference,
                    ApprovedBy: promotionRecord.ApprovedBy);
            }

            _logger.LogInformation(
                "Promotion rejected for run {RunId}: {Reason}",
                promotionRecord.SourceRunId,
                promotionRecord.ApprovalReason);

            return reservation.WasAppended
                ? new PromotionDecisionResult(
                    Success: true,
                    PromotionId: promotionRecord.PromotionId,
                    NewRunId: null,
                    Reason: $"Promotion rejected: {promotionRecord.ApprovalReason}",
                    AuditReference: promotionRecord.AuditReference,
                    ApprovedBy: promotionRecord.ApprovedBy)
                : CreateRejectionRetryResult(promotionRecord);
        }
    }

    private async Task EnsurePromotionRejectionAuditAsync(
        StrategyPromotionRecord promotionRecord,
        CancellationToken ct)
    {
        if (_auditTrail is null)
        {
            return;
        }

        var retainedAudit = await _auditTrail.GetAllAsync(ct).ConfigureAwait(false);
        if (retainedAudit.Any(entry =>
                string.Equals(entry.Category, "Promotion", StringComparison.Ordinal) &&
                string.Equals(entry.Action, "PromotionRejected", StringComparison.Ordinal) &&
                string.Equals(entry.CorrelationId, promotionRecord.PromotionId, StringComparison.Ordinal)))
        {
            return;
        }

        await _auditTrail.RecordAsync(new ExecutionAuditEntry(
            AuditId: Guid.NewGuid().ToString("N"),
            Category: "Promotion",
            Action: "PromotionRejected",
            Outcome: "Rejected",
            OccurredAt: promotionRecord.PromotedAt,
            Actor: promotionRecord.ApprovedBy,
            RunId: promotionRecord.SourceRunId,
            CorrelationId: promotionRecord.PromotionId,
            Message: promotionRecord.ApprovalReason,
            Metadata: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["decision"] = promotionRecord.Decision,
                ["sourceRunId"] = promotionRecord.SourceRunId,
                ["targetRunType"] = promotionRecord.TargetRunType.ToString(),
                ["manualOverrideId"] = promotionRecord.ManualOverrideId ?? string.Empty,
                ["reviewNotes"] = promotionRecord.ReviewNotes ?? string.Empty,
                ["auditReference"] = promotionRecord.AuditReference ?? string.Empty
            }), ct).ConfigureAwait(false);
    }

    private async Task<StrategyPromotionRecord?> FindExistingDecisionAsync(
        StrategyRunEntry sourceRun,
        RunType targetRunType,
        CancellationToken ct)
    {
        var records = await _promotionRecordStore.LoadAllAsync(ct).ConfigureAwait(false);
        return records.FirstOrDefault(record =>
            string.Equals(record.SourceRunId, sourceRun.RunId, StringComparison.Ordinal) &&
            record.SourceRunType == sourceRun.RunType &&
            record.TargetRunType == targetRunType);
    }

    private static PromotionDecisionResult CreateApprovalRetryResult(StrategyPromotionRecord existingDecision)
    {
        if (string.Equals(
                existingDecision.Decision,
                PromotionDecisionKinds.Approved,
                StringComparison.OrdinalIgnoreCase))
        {
            return new PromotionDecisionResult(
                Success: true,
                PromotionId: existingDecision.PromotionId,
                NewRunId: existingDecision.TargetRunId,
                Reason: $"Promotion from {existingDecision.SourceRunType} to {existingDecision.TargetRunType} was already approved.",
                AuditReference: existingDecision.AuditReference,
                ApprovedBy: existingDecision.ApprovedBy);
        }

        return new PromotionDecisionResult(
            Success: false,
            PromotionId: existingDecision.PromotionId,
            NewRunId: null,
            Reason: $"Promotion was already rejected: {existingDecision.ApprovalReason}",
            AuditReference: existingDecision.AuditReference,
            ApprovedBy: existingDecision.ApprovedBy);
    }

    private static PromotionDecisionResult CreateRejectionRetryResult(StrategyPromotionRecord existingDecision)
    {
        if (string.Equals(
                existingDecision.Decision,
                PromotionDecisionKinds.Rejected,
                StringComparison.OrdinalIgnoreCase))
        {
            return new PromotionDecisionResult(
                Success: true,
                PromotionId: existingDecision.PromotionId,
                NewRunId: null,
                Reason: $"Promotion was already rejected: {existingDecision.ApprovalReason}",
                AuditReference: existingDecision.AuditReference,
                ApprovedBy: existingDecision.ApprovedBy);
        }

        return new PromotionDecisionResult(
            Success: false,
            PromotionId: existingDecision.PromotionId,
            NewRunId: existingDecision.TargetRunId,
            Reason: $"Promotion from {existingDecision.SourceRunType} to {existingDecision.TargetRunType} was already approved and cannot be rejected.",
            AuditReference: existingDecision.AuditReference,
            ApprovedBy: existingDecision.ApprovedBy);
    }

    /// <summary>Returns the full promotion audit trail.</summary>
    public Task<IReadOnlyList<StrategyPromotionRecord>> GetPromotionHistoryAsync(CancellationToken ct = default) =>
        GetPromotionHistoryCoreAsync(scope: null, ct);

    /// <summary>
    /// Returns promotion records whose source runs exactly match the trusted tenant and company
    /// scope.
    /// </summary>
    public Task<IReadOnlyList<StrategyPromotionRecord>> GetPromotionHistoryAsync(
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetPromotionHistoryCoreAsync(scope, ct);
    }

    private async Task<IReadOnlyList<StrategyPromotionRecord>> GetPromotionHistoryCoreAsync(
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        var records = await _promotionRecordStore.LoadAllAsync(ct).ConfigureAwait(false);
        if (records.Count == 0)
        {
            return [];
        }

        var sourceRunIds = records
            .Select(static record => record.SourceRunId)
            .Where(static runId => !string.IsNullOrWhiteSpace(runId))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var sourceRuns = await _repository.GetRunsByIdsAsync(sourceRunIds, ct).ConfigureAwait(false);
        var sourceRunsById = sourceRuns.ToDictionary(static run => run.RunId, StringComparer.Ordinal);

        var visible = records
            .Where(record => IsPromotionRecordVisible(
                record,
                scope,
                sourceRunsById.GetValueOrDefault(record.SourceRunId)))
            .OrderByDescending(static record => record.PromotedAt)
            .ToArray();
        if (_liveAuthorizations is null)
            return visible;

        for (var index = 0; index < visible.Length; index++)
        {
            var record = visible[index];
            if (record.TargetRunType != RunType.Live || record.Decision != PromotionDecisionKinds.Approved)
                continue;
            StrategyLiveAuthorizationStatus status;
            try
            {
                status = await _liveAuthorizations.DescribeAsync(record, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Live authorization {PromotionId} could not be verified.", record.PromotionId);
                status = new("Blocked", "The retained live authorization could not be verified.");
            }
            visible[index] = record with { LiveAuthorizationStatus = status };
        }
        return visible;
    }

    private static bool IsPromotionRecordVisible(
        StrategyPromotionRecord record,
        StrategyRunReadScope? scope,
        StrategyRunEntry? sourceRun)
    {
        if (sourceRun is not null)
        {
            return IsVisibleToPromotionScope(sourceRun, scope);
        }

        // Durable legacy promotion history outlives an in-memory compatibility run store. Keep
        // that unscoped audit trail readable after restart, while scoped reads continue to fail
        // closed without the exact retained source-run scope. Scoped Covered Call identities are
        // never admitted through this compatibility fallback.
        return scope is null && !StrategyRunRepositoryVisibility.IsCoveredCall(record.StrategyId);
    }

    private async Task<StrategyRunEntry?> FindRunAsync(
        string runId,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        var run = await _repository.GetRunByIdAsync(runId, ct).ConfigureAwait(false);
        return run is not null && IsVisibleToPromotionScope(run, scope) ? run : null;
    }

    internal static bool IsVisibleToPromotionScope(StrategyRunEntry run, StrategyRunReadScope? scope)
    {
        if (scope is null)
        {
            return StrategyRunRepositoryVisibility.IsVisible(run, scope: null);
        }

        return StrategyRunRepositoryVisibility.TryGetRetainedScope(run, out var retainedScope) &&
            StrategyRunRepositoryVisibility.TryCreateScopeKey(scope, out var requestedScope) &&
            retainedScope == requestedScope;
    }

    internal static bool TryValidatePromotionRecord(StrategyPromotionRecord record, out string? validationError)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (string.IsNullOrWhiteSpace(record.ApprovedBy))
        {
            validationError = "Promotion decision record requires operator identity.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(record.Decision))
        {
            validationError = "Promotion decision record requires a decision.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(record.ApprovalReason))
        {
            validationError = "Promotion decision record requires rationale.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(record.AuditReference))
        {
            validationError = "Promotion decision record requires durable audit reference.";
            return false;
        }

        var isApproved = string.Equals(record.Decision, PromotionDecisionKinds.Approved, StringComparison.OrdinalIgnoreCase);
        if (record.LiveAuthorization is { } grant &&
            (!isApproved || record.SourceRunType != RunType.Paper || record.TargetRunType != RunType.Live ||
             !StrategyArtifact.IsValidId(record.StrategyArtifactId) ||
             grant.FundAccountId == Guid.Empty || string.IsNullOrWhiteSpace(grant.GatewayId) ||
             grant.BrokerScope is not { Length: 64 } || grant.BrokerScope.AsSpan().IndexOfAnyExcept("0123456789abcdef") >= 0 ||
             grant.Currency != "USD" || grant.MaxOrderNotional <= 0m || grant.MaxGrossExposure is <= 0m || grant.MaxRunLoss is <= 0m ||
             grant.ExpiresAt <= record.PromotedAt ||
             grant.AllowedSymbols is not { Count: > 0 } ||
             !grant.AllowedSymbols.SequenceEqual(grant.AllowedSymbols
                 .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
                 .Select(symbol => symbol.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))))
        {
            validationError = "The live authorization does not bind a valid reviewed Paper-to-Live mandate.";
            return false;
        }
        var isRejected = string.Equals(record.Decision, PromotionDecisionKinds.Rejected, StringComparison.OrdinalIgnoreCase);
        if (!isApproved && !isRejected)
        {
            validationError = $"Promotion decision '{record.Decision}' is unsupported.";
            return false;
        }

        if (isApproved && string.IsNullOrWhiteSpace(record.TargetRunId))
        {
            validationError = "Approved promotion records must include target run lineage.";
            return false;
        }

        if (isApproved && record.TargetRunType is RunType.Paper or RunType.Live)
        {
            var missingEvidence = GetMissingEvidenceRequirements(
                record.TargetRunType,
                NormalizeEvidenceReferences(record.EvidenceReferences));
            if (missingEvidence.Length > 0)
            {
                validationError = $"Approved live promotion records must include evidence references for: {string.Join(", ", missingEvidence)}.";
                return false;
            }

            var invalidEvidence = GetInvalidEvidenceReferences(
                record.TargetRunType,
                NormalizeEvidenceReferences(record.EvidenceReferences),
                record.ManualOverrideId);
            if (invalidEvidence.Length > 0)
            {
                validationError = $"Approved live promotion records must include valid retained evidence references: {string.Join(", ", invalidEvidence)}.";
                return false;
            }
        }

        if (isRejected && !string.IsNullOrWhiteSpace(record.TargetRunId))
        {
            validationError = "Rejected promotion records must not include target run lineage.";
            return false;
        }

        validationError = null;
        return true;
    }
}
