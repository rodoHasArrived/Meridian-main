using System.Text.Json.Serialization;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;

namespace Meridian.Strategies.Services;

/// <summary>
/// Answers "what would an approval of this run be refused for?" without deciding anything.
/// </summary>
/// <remarks>
/// <see cref="ApproveAsync(PromotionApprovalRequest, CancellationToken)"/> stops at the first
/// refusal and, for a live target, retains a blocked-promotion audit entry for it. A reviewer
/// working through fifteen live items therefore learns them one refused attempt at a time. This
/// read runs the same checks, with the same validators, over a draft approval and reports every
/// one of them. It reserves no decision, writes no audit entry, creates no run and grants nothing:
/// a ready answer is not an approval, and the approval re-checks everything when it is made.
/// </remarks>
public sealed partial class PromotionService
{
    /// <summary>
    /// Reports, gate by gate and checklist item by checklist item, whether the draft approval in
    /// <paramref name="request"/> would be accepted for a run in <paramref name="scope"/>.
    /// </summary>
    public Task<PromotionApprovalReadiness> PreviewApprovalAsync(
        PromotionApprovalRequest request,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        return PreviewApprovalCoreAsync(request, scope, ct);
    }

    /// <summary>Unscoped form for hosts and tests that hold one book.</summary>
    public Task<PromotionApprovalReadiness> PreviewApprovalAsync(
        PromotionApprovalRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PreviewApprovalCoreAsync(request, scope: null, ct);
    }

    private async Task<PromotionApprovalReadiness> PreviewApprovalCoreAsync(
        PromotionApprovalRequest request,
        StrategyRunReadScope? scope,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RunId);

        var run = await FindRunAsync(request.RunId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return PromotionApprovalReadiness.NotFound(request.RunId);

        // The order below is the order the approval checks in, so the first blocked entry is the
        // refusal an approval made now would return. One exception errs toward caution: a run
        // that already has an approved decision is reported as blocked, because a new approval
        // cannot be made, although approving again returns the retained decision.
        var gates = new List<PromotionReadinessGate>();
        var reviewerBlocker = string.IsNullOrWhiteSpace(request.ApprovedBy)
            ? "Promotion approval requires an approver."
            : string.IsNullOrWhiteSpace(request.ApprovalReason)
                ? "Promotion approval requires an approval reason."
                : null;
        gates.Add(Gate(PromotionReadinessGateCodes.ReviewerAndReason, "Reviewer and reason", reviewerBlocker));
        var sourceBlocker = run.Metrics is null || !run.EndedAt.HasValue
            ? "Run not found, incomplete, or has no metrics."
            : !HasSuccessfulRetainedCompletion(run)
                ? "Run did not complete successfully. Resolve failed cleanup or reconcile terminal evidence before promotion."
                : await CheckRevisionProvenanceAsync(run, ct).ConfigureAwait(false) is { } revisionBlocker
                    ? revisionBlocker
                    : run.RunType == RunType.Live
                        ? "Live runs cannot be promoted further."
                        : null;
        gates.Add(Gate(PromotionReadinessGateCodes.SourceRun, "Source run", sourceBlocker));
        if (sourceBlocker is not null)
        {
            return new PromotionApprovalReadiness(
                run.RunId, Found: true, run.RunType, TargetMode: null, CanApprove: false,
                FirstBlocker: reviewerBlocker ?? sourceBlocker, gates, Items: [], UnusedEvidenceReferences: [],
                CheckedAt: DateTimeOffset.UtcNow);
        }

        if (_retirements is not null)
        {
            gates.Add(Gate(
                PromotionReadinessGateCodes.RunRetired, "Retirement",
                await ReadRetirementBlockerAsync(run, ct).ConfigureAwait(false)));
        }

        var targetRunType = run.RunType == RunType.Backtest ? RunType.Paper : RunType.Live;
        var approvalChecklist = PromotionApprovalChecklist.Normalize(request.ApprovalChecklist);
        var evidenceReferences = NormalizeEvidenceReferences(request.EvidenceReferences);

        if (targetRunType == RunType.Paper && request.LiveAuthorization is not null)
        {
            gates.Add(Gate(
                PromotionReadinessGateCodes.LiveAuthorization, "Live authorization",
                "Live authorization applies only to a reviewed Paper run."));
        }

        var existingDecision = await FindExistingDecisionAsync(run, targetRunType, ct).ConfigureAwait(false);
        gates.Add(Gate(
            PromotionReadinessGateCodes.PriorDecision, "Earlier decision",
            existingDecision is null ? null : CreateApprovalRetryResult(existingDecision).Reason));

        if (targetRunType == RunType.Live && _liveAuthorizations is not null)
        {
            var grant = await _liveAuthorizations.PrepareGrantAsync(run, request.LiveAuthorization, ct).ConfigureAwait(false);
            gates.Add(Gate(
                PromotionReadinessGateCodes.LiveAuthorization, "Live authorization",
                grant.Grant is null ? grant.Failure ?? "Live authorization could not be established." : null));
        }

        if (await ReadCoolingOffAsync(run, targetRunType, ct).ConfigureAwait(false) is { } coolingOff)
        {
            gates.Add(Gate(
                PromotionReadinessGateCodes.CoolingOff, "Cooling-off",
                coolingOff.IsActive ? coolingOff.Describe() : null));
        }

        var evaluation = await EvaluateCoreAsync(run.RunId, criteria: null, scope, ct).ConfigureAwait(false);
        var policyReasons = evaluation.IsEligible
            ? []
            : evaluation.BlockingReasons is { Count: > 0 } blocking
                ? blocking.ToArray()
                : [evaluation.Reason ?? "Promotion gate is blocked."];
        gates.Add(new PromotionReadinessGate(
            PromotionReadinessGateCodes.PromotionPolicy, "Promotion policy",
            policyReasons.Length == 0 ? PromotionReadinessStatus.Passed : PromotionReadinessStatus.Blocked,
            policyReasons));

        gates.Add(Gate(PromotionReadinessGateCodes.DataProvenance, "Data provenance", DescribeSimulatedProvenance(run)));

        var required = PromotionApprovalChecklist.CreateRequiredFor(targetRunType);
        var missingChecklist = PromotionApprovalChecklist.GetMissingRequiredItems(targetRunType, approvalChecklist);
        var missingEvidence = GetMissingEvidenceRequirements(targetRunType, evidenceReferences);
        var invalidEvidence = GetInvalidEvidenceReferences(targetRunType, evidenceReferences, request.ManualOverrideId)
            .Concat(GetInvalidSourceRunEvidenceReferences(run, targetRunType, evidenceReferences))
            .Concat(await GetInvalidPaperReviewReferencesAsync(run, targetRunType, evidenceReferences, scope, ct).ConfigureAwait(false))
            .Concat(await GetInvalidDeploymentDraftReferencesAsync(run, targetRunType, evidenceReferences, scope, ct).ConfigureAwait(false))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var items = required
            .Select(item => BuildReadinessItem(item, missingChecklist, missingEvidence, invalidEvidence, evidenceReferences))
            .ToArray();
        var requiredSet = required.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A deployment draft is optional and is verified above, so it is not reported as uncounted.
        var unused = evidenceReferences
            .Where(reference => PromotionEvidenceReference.GetRequirementKey(reference) is var key && !requiredSet.Contains(key) &&
                !string.Equals(key, Meridian.Contracts.Workstation.StrategyDeploymentDraftTokens.EvidenceRequirementKey, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // A draft that carries neither is one from a caller that does not show them, as in the approval.
        var reviewBlockers = new[]
            {
                ValidateChecklistReviews(targetRunType, NormalizeChecklistReviews(request.ChecklistReviews), evidenceReferences),
                ValidateAcknowledgements(request.AcknowledgedDisclosures, evaluation)
            }
            .OfType<string>().ToArray();
        if (request.ChecklistReviews is not null || request.AcknowledgedDisclosures is not null)
        {
            gates.Add(new PromotionReadinessGate(
                PromotionReadinessGateCodes.ReviewDetail, "Review detail",
                reviewBlockers.Length == 0 ? PromotionReadinessStatus.Passed : PromotionReadinessStatus.Blocked,
                reviewBlockers));
        }

        if (targetRunType == RunType.Live && _operatorControls is null)
        {
            // The approval refuses a live target it cannot check against execution controls.
            gates.Add(Gate(
                PromotionReadinessGateCodes.ExecutionControls, "Execution controls",
                "Execution controls are not available in this host, so a live promotion cannot be checked against them."));
        }
        else if (targetRunType == RunType.Live && _operatorControls is not null)
        {
            var controlDecision = _operatorControls.EvaluateLivePromotion(run.RunId, run.StrategyId, request.ManualOverrideId);
            gates.Add(Gate(
                PromotionReadinessGateCodes.ExecutionControls, "Execution controls",
                controlDecision.IsAllowed
                    ? null
                    : controlDecision.RejectReason ?? "Promotion blocked by execution controls."));
        }

        var firstBlocker = FirstApprovalBlocker(gates, targetRunType, missingChecklist, missingEvidence, invalidEvidence);
        return new PromotionApprovalReadiness(
            run.RunId, Found: true, run.RunType, targetRunType,
            CanApprove: firstBlocker is null,
            firstBlocker, gates, items, unused, DateTimeOffset.UtcNow);
    }

    private static PromotionReadinessGate Gate(string code, string label, string? blocker) => new(
        code, label,
        blocker is null ? PromotionReadinessStatus.Passed : PromotionReadinessStatus.Blocked,
        blocker is null ? [] : [blocker]);

    private static PromotionReadinessItem BuildReadinessItem(
        string item,
        string[] missingChecklist,
        string[] missingEvidence,
        string[] invalidEvidence,
        string[] evidenceReferences)
    {
        var reference = evidenceReferences.FirstOrDefault(candidate => string.Equals(
            PromotionEvidenceReference.GetRequirementKey(candidate), item, StringComparison.OrdinalIgnoreCase));
        // Every validator names the item first, then a space, then what is wrong with it.
        var prefix = item + " ";
        var problems = invalidEvidence
            .Where(problem => problem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(problem => problem[prefix.Length..])
            .ToArray();
        var evidence = missingEvidence.Contains(item, StringComparer.OrdinalIgnoreCase)
            ? PromotionReadinessEvidenceState.Missing
            : problems.Length > 0
                ? PromotionReadinessEvidenceState.Invalid
                : PromotionReadinessEvidenceState.Accepted;
        return new PromotionReadinessItem(
            item,
            Acknowledged: !missingChecklist.Contains(item, StringComparer.OrdinalIgnoreCase),
            evidence,
            reference,
            problems);
    }

    /// <summary>
    /// The refusal an approval made now would return, or null when none of the checks refuses.
    /// </summary>
    private static string? FirstApprovalBlocker(
        IReadOnlyList<PromotionReadinessGate> gates,
        RunType targetRunType,
        string[] missingChecklist,
        string[] missingEvidence,
        string[] invalidEvidence)
    {
        string? Blocked(string code) => gates
            .Where(gate => gate.Code == code && gate.Status == PromotionReadinessStatus.Blocked)
            .Select(gate => gate.Reasons[0])
            .FirstOrDefault();

        return FirstNonNull(
            Blocked(PromotionReadinessGateCodes.ReviewerAndReason),
            BlockedPaperLiveAuthorization(gates, targetRunType),
            Blocked(PromotionReadinessGateCodes.RunRetired),
            Blocked(PromotionReadinessGateCodes.PriorDecision),
            Blocked(PromotionReadinessGateCodes.LiveAuthorization),
            Blocked(PromotionReadinessGateCodes.CoolingOff),
            Blocked(PromotionReadinessGateCodes.PromotionPolicy),
            Blocked(PromotionReadinessGateCodes.DataProvenance),
            missingChecklist.Length > 0
                ? $"Promotion approval checklist is incomplete: {string.Join(", ", missingChecklist)}."
                : null,
            missingEvidence.Length > 0
                ? $"{GetPromotionPath(targetRunType)} promotion evidence is incomplete: {string.Join(", ", missingEvidence)}."
                : null,
            invalidEvidence.Length > 0
                ? $"{GetPromotionPath(targetRunType)} promotion evidence references are invalid: {string.Join(", ", invalidEvidence)}."
                : null,
            Blocked(PromotionReadinessGateCodes.ReviewDetail),
            Blocked(PromotionReadinessGateCodes.ExecutionControls));
    }

    private static string? BlockedPaperLiveAuthorization(IReadOnlyList<PromotionReadinessGate> gates, RunType targetRunType) =>
        targetRunType == RunType.Paper
            ? gates.FirstOrDefault(gate => gate.Code == PromotionReadinessGateCodes.LiveAuthorization)?.Reasons.FirstOrDefault()
            : null;

    private static string? FirstNonNull(params string?[] candidates) =>
        candidates.FirstOrDefault(static candidate => candidate is not null);
}

/// <summary>Stable codes for the gates a promotion approval passes before its checklist.</summary>
public static class PromotionReadinessGateCodes
{
    public const string ReviewerAndReason = "REVIEWER_AND_REASON";
    public const string SourceRun = "SOURCE_RUN";
    public const string PriorDecision = "PRIOR_DECISION";
    public const string LiveAuthorization = "LIVE_AUTHORIZATION";
    public const string PromotionPolicy = "PROMOTION_POLICY";
    public const string DataProvenance = "DATA_PROVENANCE";
    public const string ExecutionControls = "EXECUTION_CONTROLS";
    public const string ReviewDetail = "REVIEW_DETAIL";

    /// <summary>A live approval waits until the strategy revision has stood unchanged for the configured period.</summary>
    public const string CoolingOff = Promotions.PromotionCoolingOff.BlockerCode;

    /// <summary>A run retired through the lifecycle is not promoted further.</summary>
    public const string RunRetired = PromotionApprovalBlockerCodes.RunRetired;
}

/// <summary>Serialized by name so the readiness route answers "Passed" or "Blocked".</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PromotionReadinessStatus>))]
public enum PromotionReadinessStatus
{
    Passed,
    Blocked
}

/// <summary>Serialized by name so the readiness route answers "Missing", "Invalid" or "Accepted".</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PromotionReadinessEvidenceState>))]
public enum PromotionReadinessEvidenceState
{
    /// <summary>No reference is filed under the item.</summary>
    Missing,

    /// <summary>A reference is filed under the item and a check refuses it.</summary>
    Invalid,

    /// <summary>A reference is filed under the item and no check refuses it.</summary>
    Accepted
}

/// <summary>One approval gate and, when it blocks, every reason it gave.</summary>
public sealed record PromotionReadinessGate(
    string Code,
    string Label,
    PromotionReadinessStatus Status,
    IReadOnlyList<string> Reasons);

/// <summary>
/// One required checklist item: whether the draft acknowledges it, and whether the evidence
/// reference filed under it would be accepted.
/// </summary>
public sealed record PromotionReadinessItem(
    string Item,
    bool Acknowledged,
    PromotionReadinessEvidenceState Evidence,
    string? EvidenceReference,
    IReadOnlyList<string> Problems)
{
    public bool Ready => Acknowledged && Evidence == PromotionReadinessEvidenceState.Accepted;
}

/// <summary>
/// What an approval of a run would be refused for, as of the moment it was asked. Not a decision
/// and not an authorization.
/// </summary>
public sealed record PromotionApprovalReadiness(
    string RunId,
    bool Found,
    [property: JsonConverter(typeof(JsonStringEnumConverter<RunType>))] RunType? SourceMode,
    [property: JsonConverter(typeof(JsonStringEnumConverter<RunType>))] RunType? TargetMode,
    bool CanApprove,
    string? FirstBlocker,
    IReadOnlyList<PromotionReadinessGate> Gates,
    IReadOnlyList<PromotionReadinessItem> Items,
    IReadOnlyList<string> UnusedEvidenceReferences,
    DateTimeOffset CheckedAt)
{
    public static PromotionApprovalReadiness NotFound(string runId) => new(
        runId, Found: false, SourceMode: null, TargetMode: null, CanApprove: false,
        FirstBlocker: "Run not found.", Gates: [], Items: [], UnusedEvidenceReferences: [],
        CheckedAt: DateTimeOffset.UtcNow);
}
