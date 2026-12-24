using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;

namespace Meridian.Strategies.Services;

/// <summary>What a <see cref="PromotionDisclosure"/> is about.</summary>
public static class PromotionDisclosureCodes
{
    public const string DataQuality = "DATA_QUALITY";
    public const string LedgerIntegrity = "LEDGER_INTEGRITY";
    public const string Selection = "SELECTION";
    public const string FillParity = "FILL_PARITY";
    public const string SimulationAssumptions = "SIMULATION_ASSUMPTIONS";
    public const string PaperFillPricing = "PAPER_FILL_PRICING";
}

public static class PromotionDisclosureSeverity
{
    public const string Info = "info";
    public const string Warning = "warning";
}

/// <summary>
/// Something a reviewer should know before deciding. It never changes eligibility: policy decides
/// that. A warning must be acknowledged by name when the approval carries acknowledgements.
/// </summary>
/// <param name="Id">
/// The code plus a digest of the text, so an acknowledgement names what was read. If the facts
/// change after the evaluation, the earlier acknowledgement no longer matches.
/// </param>
public sealed record PromotionDisclosure(
    string Id, string Code, string Severity, string Title, string Detail, bool RequiresAcknowledgement)
{
    internal static PromotionDisclosure Create(string code, bool warning, string title, string detail) => new(
        $"{code}:{Sha256Digest.ComputeUtf8($"{title}\n{detail}")[..12]}",
        code, warning ? PromotionDisclosureSeverity.Warning : PromotionDisclosureSeverity.Info, title, detail, warning);
}

/// <summary>Stable codes for facts that stop an approval of an otherwise eligible run.</summary>
public static class PromotionApprovalBlockerCodes
{
    public const string EvidenceReferenceMissing = "EVIDENCE_REFERENCE_MISSING";
    public const string SimulatedData = "SIMULATED_DATA";

    /// <summary>The run was retired through the lifecycle; a retired run is not promoted further.</summary>
    public const string RunRetired = "RUN_RETIRED";
}

/// <summary>A reason, known at evaluation, that no reviewer input can overcome for this run.</summary>
public sealed record PromotionApprovalBlocker(string Code, string Message);

/// <summary>
/// How many variants were tried before this run was chosen, and what is left of its Sharpe ratio
/// once that is allowed for.
/// </summary>
/// <param name="TrialCount">
/// Distinct recorded variants, this run included. A minimum: work outside the run store is not seen.
/// </param>
/// <param name="RawSharpeRatio">The annualized ratio the promotion policy judged.</param>
/// <param name="ExpectedMaximumSharpeRatio">
/// Annualized ratio the best of that many variants would be expected to show with no skill at all.
/// </param>
/// <param name="DeflatedSharpeProbability">
/// Deflated Sharpe ratio: the probability, from 0 to 1, that the true ratio is above that level.
/// </param>
/// <param name="ReturnsRetained">
/// False when this run's daily returns were not retained, so the probability assumes normal returns.
/// </param>
/// <param name="NotComputedReason">Why the two adjusted figures are absent; null when they are present.</param>
public sealed record PromotionSelectionAssessment(
    int TrialCount,
    double RawSharpeRatio,
    double? ExpectedMaximumSharpeRatio,
    double? DeflatedSharpeProbability,
    bool ReturnsRetained,
    string? NotComputedReason)
{
    /// <summary>
    /// Probability, from 0 to 1, that this run's true Sharpe ratio is above zero given how long it
    /// ran, before allowing for the other variants. Null when it cannot be calculated.
    /// </summary>
    public double? ProbabilisticSharpeRatio { get; init; }
}

/// <summary>What the reviewer confirmed for one checklist item, and what they read to do so.</summary>
/// <param name="EvidenceReference">The retained reference relied on for this item.</param>
/// <param name="Note">The reviewer's own words; optional.</param>
public sealed record PromotionChecklistReview(string Item, string? EvidenceReference = null, string? Note = null);

/// <summary>Result of evaluating a run for promotion eligibility.</summary>
public sealed record PromotionEvaluationResult(
    string RunId,
    string? StrategyId,
    string? StrategyName,
    RunType? SourceMode,
    RunType? TargetMode,
    bool IsEligible,
    double SharpeRatio,
    decimal MaxDrawdownPercent,
    decimal TotalReturn,
    string Reason,
    bool Found = true,
    bool Ready = true,
    bool RequiresHumanApproval = false,
    bool RequiresManualOverride = false,
    string? RequiredManualOverrideKind = null,
    IReadOnlyList<string>? BlockingReasons = null)
{
    public string? StrategyArtifactId { get; init; }

    /// <summary>
    /// True when the policy requires recorded walk-forward/out-of-sample evidence for this
    /// promotion (paper to live under the default criteria).
    /// </summary>
    public bool RequiresWalkForwardEvidence { get; init; }

    /// <summary>
    /// The walk-forward evidence currently recorded on the source run, so an operator can see
    /// which out-of-sample figures and retained report the policy judged; null when none is recorded.
    /// </summary>
    public StrategyRunWalkForwardEvidence? WalkForwardEvidence { get; init; }

    /// <summary>
    /// Facts to weigh before approving: market data quality for a backtest, fill parity for a paper
    /// run, and for both the ledger differences, simulation assumptions and variants tried behind
    /// the backtest. None
    /// changes <see cref="IsEligible"/>.
    /// </summary>
    public IReadOnlyList<PromotionDisclosure> Disclosures { get; init; } = [];

    /// <summary>
    /// The figures behind the selection disclosure. For a paper run they describe the backtest it was
    /// promoted from, and are null when that backtest cannot be read.
    /// </summary>
    public PromotionSelectionAssessment? Selection { get; init; }

    /// <summary>The items an approval must confirm, in review order.</summary>
    public IReadOnlyList<string> ChecklistItems { get; init; } = [];

    /// <summary>Evidence Vault references recorded with a backtest that its checklist items can cite.</summary>
    public IReadOnlyList<string> CitableEvidenceReferences { get; init; } = [];

    /// <summary>
    /// Reasons the reviewed approval cannot go ahead for this run whatever the reviewer enters, so
    /// they are known before the review starts. Empty does not mean the approval will be accepted.
    /// </summary>
    public IReadOnlyList<PromotionApprovalBlocker> ApprovalBlockers { get; init; } = [];

    /// <summary>
    /// The cooling-off reading for a live promotion; null for a paper promotion or when the host
    /// applies no wait. While it is active the approval is refused with
    /// <see cref="PromotionCoolingOff.BlockerCode"/>.
    /// </summary>
    public PromotionCoolingOffStatus? CoolingOff { get; init; }

    /// <summary>
    /// The investment theses the run was researched under, with how much was tried under each.
    /// Shown for the reviewer; no gate reads it. Empty when none is linked or theses are unavailable.
    /// </summary>
    public IReadOnlyList<PromotionThesisLink> Theses { get; init; } = [];

    public static PromotionEvaluationResult NotFound(string runId) => new(
        RunId: runId, StrategyId: null, StrategyName: null,
        SourceMode: null, TargetMode: null, IsEligible: false,
        SharpeRatio: 0, MaxDrawdownPercent: 0, TotalReturn: 0,
        Reason: "Run not found.", Found: false, Ready: false);

    public static PromotionEvaluationResult NotReady(string runId, string reason) => new(
        RunId: runId, StrategyId: null, StrategyName: null,
        SourceMode: null, TargetMode: null, IsEligible: false,
        SharpeRatio: 0, MaxDrawdownPercent: 0, TotalReturn: 0,
        Reason: reason, Found: true, Ready: false);
}

/// <summary>Request to approve a strategy promotion.</summary>
public sealed record PromotionApprovalRequest(
    string RunId,
    string? ReviewNotes = null,
    string? ApprovedBy = null,
    string? ApprovalReason = null,
    string[]? ApprovalChecklist = null,
    string[]? EvidenceReferences = null,
    string? ManualOverrideId = null)
{
    public StrategyLiveAuthorizationRequest? LiveAuthorization { get; init; }

    /// <summary>
    /// What was reviewed for each checklist item. When present it must cover every required item and
    /// agree with <see cref="EvidenceReferences"/>; null records that no item-level review was given.
    /// </summary>
    public PromotionChecklistReview[]? ChecklistReviews { get; init; }

    /// <summary>
    /// Ids of the disclosures the reviewer acknowledged. When present it must cover every one that
    /// requires it; null records that the caller asked for no acknowledgement.
    /// </summary>
    public string[]? AcknowledgedDisclosures { get; init; }
}

/// <summary>Request to reject a strategy promotion.</summary>
public sealed record PromotionRejectionRequest(
    string RunId,
    string Reason,
    string? ReviewNotes = null,
    string? RejectedBy = null,
    string? ManualOverrideId = null);

/// <summary>Request to attach a retained walk-forward report to the run it was derived for.</summary>
public sealed record RecordWalkForwardEvidenceRequest(string? ReportId);

/// <summary>Recorded evidence, or why the report was refused; neither when the run was not found.</summary>
public sealed record WalkForwardEvidenceResult(StrategyRunWalkForwardEvidence? Evidence, string? Refusal);

/// <summary>Result of a promotion approval or rejection.</summary>
public sealed record PromotionDecisionResult(
    bool Success,
    string? PromotionId,
    string? NewRunId,
    string Reason,
    string? AuditReference = null,
    string? ApprovedBy = null,
    string? BlockerCode = null);

/// <summary>
/// A thesis a run was researched under, as the promotion review shows it.
/// </summary>
/// <param name="Relation">How the run relates to the thesis; one of the thesis relation tokens.</param>
/// <param name="CandidateCount">Strategy versions put forward under the thesis and not withdrawn.</param>
/// <param name="WithdrawnCandidateCount">Versions put forward and later withdrawn: trials all the same.</param>
/// <param name="BacktestsOfCandidateVersions">Backtests retained for the versions put forward.</param>
/// <param name="OtherBacktestsOfCandidateStrategies">Backtests of other versions of the same strategies.</param>
/// <param name="TrialStatement">The thesis' own statement of how much was tried.</param>
public sealed record PromotionThesisLink(
    string ThesisId,
    string Title,
    string Relation,
    string Rationale,
    string? InvalidatedBy,
    string? ExpectedSign,
    string Status,
    string? LatestConclusion,
    int CandidateCount,
    int WithdrawnCandidateCount,
    int BacktestsOfCandidateVersions,
    int OtherBacktestsOfCandidateStrategies,
    string TrialStatement);
