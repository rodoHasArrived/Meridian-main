namespace Meridian.Contracts.Workstation;

/// <summary>Tokens shared by clients that read or record a deployment draft.</summary>
public static class StrategyDeploymentDraftTokens
{
    /// <summary>Prefix of the value a promotion evidence reference uses to name a draft revision.</summary>
    public const string EvidenceReferencePrefix = "deployment-draft/";

    /// <summary>The key a promotion evidence reference files a draft citation under.</summary>
    public const string EvidenceRequirementKey = "DEPLOYMENT_DRAFT";

    public const string TargetPaper = "paper";
    public const string TargetLive = "live";

    public const string StatusOpen = "open";
    public const string StatusWithdrawn = "withdrawn";

    /// <summary>No finding blocks the draft and the promotion gate does not refuse its source run.</summary>
    public const string ReadinessCitable = "citable";

    /// <summary>A finding of the draft itself blocks it. A promotion that cites it is refused.</summary>
    public const string ReadinessBlocked = "blocked";

    /// <summary>The draft has no blocking finding, and the promotion gate refuses its source run.</summary>
    public const string ReadinessGateBlocked = "gate-blocked";

    /// <summary>A promotion decision that cites this draft is retained.</summary>
    public const string ReadinessApproved = "approved";

    public const string ReadinessWithdrawn = "withdrawn";

    /// <summary>A promotion that cites the draft is refused while this finding stands.</summary>
    public const string SeverityBlocking = "blocking";

    /// <summary>Something the approver should read. It refuses nothing.</summary>
    public const string SeverityReview = "review";

    public const string SeverityInformation = "information";

    public const string FindingSourceUnavailable = "source-unavailable";
    public const string FindingSourceChanged = "source-changed";
    public const string FindingNoStrategyVersion = "no-strategy-version";
    public const string FindingParameterNotResearched = "parameter-not-researched";
    public const string FindingParameterUnknown = "parameter-unknown";
    public const string FindingAccountDiffers = "account-differs";
    public const string FindingAccountCarried = "account-carried";
    public const string FindingCapitalAboveSource = "capital-above-source";
    public const string FindingCapitalSourceUnavailable = "capital-source-unavailable";
    public const string FindingDrawdownExceedsTolerance = "drawdown-exceeds-tolerance";
    public const string FindingDrawdownUnavailable = "drawdown-unavailable";
    public const string FindingNoLossTolerance = "no-loss-tolerance";
    public const string FindingCompetingDrafts = "competing-drafts";
    public const string FindingStoreDamaged = "store-damaged";
    public const string FindingGateRefuses = "gate-refuses";
    public const string FindingRevisedAfterApproval = "revised-after-approval";
    public const string FindingNotEnforced = "not-enforced";

    /// <summary>The draft asks for a pause and the promoted run's own fall could not be measured.</summary>
    public const string FindingPauseCannotAct = "pause-cannot-act";

    /// <summary>A passed loss tolerance is reported and the run goes on. Applies when nothing was chosen.</summary>
    public const string LossToleranceActionWarn = "warn";

    /// <summary>A passed loss tolerance is reported and the trading engine's host pauses the run.</summary>
    public const string LossToleranceActionPause = "pause";

    public const string ResultRefused = "refused";
}

/// <summary>
/// One retained wording of a draft: the configuration proposed for the deployment, and what the
/// source run retained when this wording was written.
/// </summary>
/// <param name="PlannedCapital">Capital the operator proposes to put behind the strategy.</param>
/// <param name="LossTolerance">
/// The largest loss, in the draft's currency, the operator states as acceptable. Null when none
/// was stated; it is never read as zero.
/// </param>
/// <param name="ParameterOverrides">
/// Parameter values the operator wants that differ from the source run. A promotion copies the
/// source run's parameters, so each of these is reported as not covered by the source run.
/// </param>
/// <param name="SourceStrategyArtifactId">The strategy version the source run retained when this wording was written.</param>
/// <param name="SourceInputHashSha256">The source run's input hash when this wording was written.</param>
/// <param name="SourceParameterDigest">Digest of the source run's parameters when this wording was written.</param>
/// <param name="LossToleranceAction">
/// What happens when the deployed run passes the tolerance: <see cref="StrategyDeploymentDraftTokens.LossToleranceActionWarn"/>
/// or <see cref="StrategyDeploymentDraftTokens.LossToleranceActionPause"/>. Null when nothing was chosen, which warns.
/// </param>
public sealed record StrategyDeploymentDraftRevisionDto(
    int Revision,
    string Name,
    decimal PlannedCapital,
    string? Currency,
    decimal? LossTolerance,
    Guid? FundAccountId,
    string? FeedReference,
    string? EvaluationSchedule,
    IReadOnlyDictionary<string, string> ParameterOverrides,
    string? Notes,
    string? Reason,
    string? SourceStrategyArtifactId,
    string? SourceInputHashSha256,
    string SourceParameterDigest,
    string RevisedBy,
    DateTimeOffset RevisedAt,
    string? LossToleranceAction = null);

/// <summary>One thing the draft's reading found. <c>Severity</c> says whether it refuses a citation.</summary>
public sealed record StrategyDeploymentDraftFindingDto(string Code, string Severity, string Summary, string? Detail = null);

/// <summary>A parameter the draft asks for, beside the value the source run was run with.</summary>
public sealed record StrategyDeploymentDraftParameterDto(string Key, string? SourceValue, string RequestedValue, bool CoveredBySource);

/// <summary>
/// The draft's capital beside the source run's. Every figure is arithmetic on retained values and
/// none is a forecast. A null figure is not retained; it is not zero.
/// </summary>
/// <param name="SourceCapital">Starting capital of the source run.</param>
/// <param name="CapitalRatio">Planned capital divided by the source run's capital.</param>
/// <param name="SourceMaxDrawdownFraction">The source run's largest fall from a peak, as a fraction of the peak.</param>
/// <param name="DrawdownAtPlannedCapital">The source run's drawdown fraction applied to the planned capital.</param>
/// <param name="OtherOpenDraftsCapital">Planned capital of other open drafts for the same fund account and target.</param>
public sealed record StrategyDeploymentDraftCapitalDto(
    decimal PlannedCapital,
    decimal? SourceCapital,
    decimal? CapitalRatio,
    decimal? SourceMaxDrawdownFraction,
    decimal? DrawdownAtPlannedCapital,
    decimal? LossTolerance,
    int OtherOpenDrafts,
    decimal OtherOpenDraftsCapital);

/// <summary>What the promotion gate says of the source run now. The gate, not the draft, decides.</summary>
/// <param name="Read">False when this host cannot read the gate; nothing is then known of it.</param>
public sealed record StrategyDeploymentDraftGateDto(bool Read, bool? Eligible, string? Reason, IReadOnlyList<string> BlockingReasons);

/// <summary>The retained promotion decision that cites this draft.</summary>
public sealed record StrategyDeploymentDraftApprovalDto(
    string PromotionId,
    string? TargetRunId,
    int CitedRevision,
    string? ApprovedBy,
    DateTimeOffset ApprovedAt,
    bool RevisedSinceApproval);

/// <summary>A deployment draft as it reads now.</summary>
/// <param name="EvidenceReference">The reference a promotion approval cites, present only while the draft is citable.</param>
public sealed record StrategyDeploymentDraftDto(
    string DraftId,
    string Status,
    string Readiness,
    string ReadinessDetail,
    string SourceRunId,
    string SourceRunMode,
    string TargetMode,
    string StrategyId,
    string StrategyName,
    StrategyDeploymentDraftRevisionDto Current,
    IReadOnlyList<StrategyDeploymentDraftRevisionDto> Revisions,
    IReadOnlyList<StrategyDeploymentDraftFindingDto> Findings,
    StrategyDeploymentDraftCapitalDto Capital,
    IReadOnlyList<StrategyDeploymentDraftParameterDto> Parameters,
    StrategyDeploymentDraftGateDto Gate,
    StrategyDeploymentDraftApprovalDto? Approval,
    string? EvidenceReference,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string? WithdrawnBy,
    DateTimeOffset? WithdrawnAt,
    string? WithdrawalReason,
    int UnreadableRecords,
    string Authority);

/// <summary>A draft in a list. Its findings are established only by reading the draft.</summary>
public sealed record StrategyDeploymentDraftSummaryDto(
    string DraftId,
    string Name,
    string Status,
    string SourceRunId,
    string TargetMode,
    string StrategyId,
    string StrategyName,
    int Revision,
    decimal PlannedCapital,
    string? Currency,
    Guid? FundAccountId,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastChangedAt);

/// <summary>Drafts retained in the caller's scope, and how many stored records could not be read.</summary>
public sealed record StrategyDeploymentDraftListDto(
    IReadOnlyList<StrategyDeploymentDraftSummaryDto> Drafts,
    int UnreadableRecords);

/// <summary>The draft revision a run's promotion decision cited.</summary>
/// <param name="Revision">The cited wording, or null when it can no longer be read.</param>
public sealed record StrategyRunApprovedDeploymentDto(
    string DraftId,
    string PromotionId,
    int CitedRevision,
    int? LatestRevision,
    bool RevisedSinceApproval,
    StrategyDeploymentDraftRevisionDto? Revision);

/// <summary>
/// The deployment drafts that concern a run: the wording its own promotion cited, and the drafts
/// that name it as their source.
/// </summary>
/// <param name="ApprovalUnreadable">
/// True when a promotion created the run and its decision, or the wording it cited, can no longer be
/// read. What the run was approved under is then unknown, which is not the same as nothing.
/// </param>
public sealed record StrategyRunDeploymentDraftsDto(
    string RunId,
    string RunMode,
    StrategyRunApprovedDeploymentDto? ApprovedUnder,
    IReadOnlyList<StrategyDeploymentDraftSummaryDto> DraftsFromThisRun,
    IReadOnlyList<string> Notes,
    bool ApprovalUnreadable = false);

public sealed record CreateStrategyDeploymentDraftRequest(
    string? SourceRunId,
    string? Name,
    decimal? PlannedCapital,
    string? Currency = null,
    decimal? LossTolerance = null,
    Guid? FundAccountId = null,
    string? FeedReference = null,
    string? EvaluationSchedule = null,
    IReadOnlyDictionary<string, string>? ParameterOverrides = null,
    string? Notes = null,
    string? LossToleranceAction = null);

/// <summary>
/// <paramref name="ExpectedRevision"/> is the revision the caller read. A revision is refused when
/// another was retained since.
/// </summary>
public sealed record ReviseStrategyDeploymentDraftRequest(
    int ExpectedRevision,
    string? Reason,
    string? Name,
    decimal? PlannedCapital,
    string? Currency = null,
    decimal? LossTolerance = null,
    Guid? FundAccountId = null,
    string? FeedReference = null,
    string? EvaluationSchedule = null,
    IReadOnlyDictionary<string, string>? ParameterOverrides = null,
    string? Notes = null,
    string? LossToleranceAction = null);

public sealed record WithdrawStrategyDeploymentDraftRequest(string? Reason);
