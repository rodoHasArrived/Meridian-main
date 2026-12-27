namespace Meridian.Contracts.Workstation;

/// <summary>Tokens shared by clients that record or read a review of a paper or live run.</summary>
public static class StrategyRunReviewTokens
{
    /// <summary>The reviewer found the run's behaviour consistent enough with its research to be cited in the next promotion review.</summary>
    public const string ConclusionSupportsNextStage = "supports-next-stage";

    /// <summary>Too little was observed to conclude; the reviewer wants more of the run before deciding.</summary>
    public const string ConclusionContinueObserving = "continue-observing";

    /// <summary>The run differs from its research in a way the reviewer wants researched again.</summary>
    public const string ConclusionReassessResearch = "reassess-research";

    /// <summary>The reviewer concluded the run should not be put forward.</summary>
    public const string ConclusionDoNotProceed = "do-not-proceed";

    /// <summary>No review is retained for the run.</summary>
    public const string StandingNone = "none";

    /// <summary>The latest review was made on the figures the run retains now.</summary>
    public const string StandingCurrent = "current";

    /// <summary>The run, its research or a measured figure differs from what the latest review read.</summary>
    public const string StandingSuperseded = "superseded";

    /// <summary>The latest review is older than the age limit the caller asked for.</summary>
    public const string StandingStale = "stale";

    public const string ResultRecorded = "recorded";
    public const string ResultRefused = "refused";

    /// <summary>The figures changed between the reviewer's reading and the request.</summary>
    public const string ResultConflict = "conflict";

    /// <summary>
    /// Start of the value a live promotion cites under <c>PAPER_VALIDATION_REVIEWED</c> to name a
    /// retained review. A reference in this form is verified against the retained record.
    /// </summary>
    public const string EvidenceReferencePrefix = "paper-review/";

    public static bool IsConclusion(string? value) => value is
        ConclusionSupportsNextStage or ConclusionContinueObserving or ConclusionReassessResearch or ConclusionDoNotProceed;

    /// <summary>Whether a latest review with this conclusion holds a live promotion back.</summary>
    public static bool IsAdverse(string? conclusion) => conclusion is ConclusionReassessResearch or ConclusionDoNotProceed;
}

/// <summary>A reviewer's conclusion on a paper or live run.</summary>
/// <param name="Conclusion">One of the <see cref="StrategyRunReviewTokens"/> conclusions.</param>
/// <param name="Rationale">Why, in the reviewer's words. Required.</param>
/// <param name="ResearchRunId">The backtest to read the run against; null follows the run's parents.</param>
/// <param name="AcknowledgedMeasures">
/// Codes of the measures the reviewer has read and accepts although they are outside range, unread
/// for a small sample, or unavailable. A supporting conclusion must name every such measure.
/// </param>
/// <param name="ExpectedFingerprint">
/// The fingerprint the reviewer read. When given and the figures have changed, nothing is recorded.
/// </param>
public sealed record RecordStrategyRunReviewRequest(
    string? Conclusion,
    string? Rationale,
    string? ResearchRunId = null,
    IReadOnlyList<string>? AcknowledgedMeasures = null,
    string? ExpectedFingerprint = null);

/// <summary>One measure as the comparison with research read it when a review was recorded.</summary>
public sealed record StrategyRunReviewMeasureDto(
    string Code,
    string Label,
    string Unit,
    decimal? Research,
    decimal? Observed,
    string Reading);

/// <summary>
/// A retained review of a paper or live run: who concluded what, on which strategy version, and
/// the figures the comparison with research gave at that moment. A review is never edited; a
/// later review of the same run is a new record.
/// </summary>
/// <param name="Sequence">1 for the run's first review, increasing by one.</param>
/// <param name="Fingerprint">Hash of the run, its research run, both versions and every measured figure the review read.</param>
/// <param name="ResultRecordedAt">When the reviewed run ended; null when it had not.</param>
public sealed record StrategyRunReviewDto(
    string ReviewId,
    int Sequence,
    string RunId,
    string RunMode,
    string StrategyId,
    string? StrategyArtifactId,
    string? ResearchRunId,
    string? ResearchStrategyArtifactId,
    bool? SameStrategyVersion,
    string Conclusion,
    string Rationale,
    string ReviewedBy,
    DateTimeOffset ReviewedAt,
    DateTimeOffset? ResultRecordedAt,
    string ComparisonStatus,
    string ComparisonSummary,
    IReadOnlyList<StrategyRunReviewMeasureDto> Measures,
    IReadOnlyList<string> AcknowledgedMeasures,
    string Fingerprint);

/// <summary>
/// The reviews retained for a run and whether the latest still describes the run.
/// </summary>
/// <param name="Standing">One of the <see cref="StrategyRunReviewTokens"/> standings.</param>
/// <param name="CurrentFingerprint">Fingerprint of the figures as read now; send it back when recording.</param>
/// <param name="CurrentComparison">The comparison with research as read now, against the latest review's backtest when there is one.</param>
/// <param name="MeasuresToAcknowledge">Measures a supporting conclusion would have to acknowledge now.</param>
/// <param name="CanSupportNextStage">Whether a supporting conclusion could be recorded on the figures as read now.</param>
/// <param name="SupportBlockers">Why a supporting conclusion cannot be recorded; empty when it can.</param>
/// <param name="ChangedSinceReview">What differs from the latest review's reading; empty when nothing does.</param>
/// <param name="PromotionEvidenceReference">
/// The reference a live promotion can cite for the latest review; null unless that review supports
/// the next stage, is current, and the run is a paper run.
/// </param>
/// <param name="HoldsLivePromotion">True when the retained reviews hold a live promotion of this paper run back.</param>
/// <param name="LivePromotionHoldReason">Why it is held; null when it is not.</param>
/// <param name="UnreadableRecordCount">
/// Stored records that cannot be relied on: records of this run that no longer match their
/// identifier, and lines of the store that cannot be read at all. Any such record holds a live promotion.
/// </param>
public sealed record StrategyRunReviewHistoryDto(
    string RunId,
    string RunMode,
    string Standing,
    string StandingDetail,
    string CurrentFingerprint,
    StrategyRunResearchComparisonDto CurrentComparison,
    IReadOnlyList<string> MeasuresToAcknowledge,
    bool CanSupportNextStage,
    IReadOnlyList<string> SupportBlockers,
    IReadOnlyList<string> ChangedSinceReview,
    string? PromotionEvidenceReference,
    bool HoldsLivePromotion,
    string? LivePromotionHoldReason,
    int UnreadableRecordCount,
    IReadOnlyList<StrategyRunReviewDto> Reviews,
    string AuthorityStatement);

/// <summary>How a request to record a review ended.</summary>
/// <param name="Status">One of the <see cref="StrategyRunReviewTokens"/> results.</param>
/// <param name="CurrentFingerprint">On a conflict, the fingerprint of the figures as they are now.</param>
public sealed record StrategyRunReviewResultDto(
    string Status,
    string Message,
    StrategyRunReviewDto? Review = null,
    string? CurrentFingerprint = null);

/// <summary>Tokens of the review queue: which paper and live runs need a reviewer's attention, and why.</summary>
public static class StrategyRunReviewQueueTokens
{
    /// <summary>The latest deciding review concludes against the run. For a paper run it holds a live promotion.</summary>
    public const string StateAdverseReview = "adverse-review";

    /// <summary>The run, its research or a measured figure differs from what the latest review read.</summary>
    public const string StateReviewSuperseded = "review-superseded";

    /// <summary>The run has ended and no review is retained for it.</summary>
    public const string StateAwaitingReview = "awaiting-review";

    /// <summary>The latest review is older than the age limit the caller asked for.</summary>
    public const string StateReviewStale = "review-stale";

    /// <summary>The latest review asked for more observation and still describes the run.</summary>
    public const string StateObserving = "observing";

    /// <summary>
    /// The run has no recorded end, and its monitoring reading asks for attention in a way no
    /// review recorded since has answered.
    /// </summary>
    public const string StateRunningAttention = "running-attention";

    /// <summary>The run has been open longer than the age limit the caller asked for and nobody has reviewed it.</summary>
    public const string StateRunningReviewDue = "running-review-due";

    /// <summary>Nothing of the strategy was started after the adverse review.</summary>
    public const string FollowUpNone = "none";

    /// <summary>A backtest of the strategy was started after the adverse review.</summary>
    public const string FollowUpResearchSince = "research-since";

    /// <summary>A paper or live run of the strategy was started after the adverse review.</summary>
    public const string FollowUpDeployedSince = "deployed-since";

    public const string UrgencyAct = "act";
    public const string UrgencyReview = "review";
    public const string UrgencyInformation = "information";
}

/// <summary>
/// What was started for the strategy after a review concluded against one of its runs. It reports
/// that runs exist; it does not say they answer the review.
/// </summary>
/// <param name="Status">One of the <see cref="StrategyRunReviewQueueTokens"/> follow-up values.</param>
/// <param name="ResearchRunId">The latest backtest of the strategy started after the review; null when there is none.</param>
/// <param name="ResearchUsesDifferentVersion">
/// Whether that backtest retained a strategy version other than the reviewed run's. Null when
/// there is no such backtest or either run retained no version.
/// </param>
/// <param name="DeployedRunId">The latest paper or live run of the strategy started after the review; null when there is none.</param>
public sealed record StrategyRunReviewFollowUpDto(
    string Status,
    string Detail,
    string? ResearchRunId,
    string? ResearchStrategyArtifactId,
    bool? ResearchUsesDifferentVersion,
    string? DeployedRunId);

/// <summary>One paper or live run that needs a reviewer's attention.</summary>
/// <param name="ItemId">Stable while the run stays in this state with this latest review; changes when either does.</param>
/// <param name="State">One of the <see cref="StrategyRunReviewQueueTokens"/> states.</param>
/// <param name="Urgency">One of the <see cref="StrategyRunReviewQueueTokens"/> urgencies. It orders attention; it is not a risk measure.</param>
/// <param name="ResultRetained">False when the run ended without a retained result, so it cannot be compared with research.</param>
/// <param name="HoldsLivePromotion">
/// True when a live promotion of this paper run is held: by a review against it, or because the
/// review store cannot be relied on.
/// </param>
/// <param name="DescendantLiveRunIds">Live runs whose parent is this paper run.</param>
/// <param name="EarlierUnreviewedRunCount">
/// Earlier ended runs of the same strategy, mode and account with no review, which this item stands for.
/// </param>
/// <param name="FollowUp">For an adverse review, what was started for the strategy afterwards; otherwise null.</param>
/// <param name="RunningFindings">
/// For a run with no recorded end, the monitoring findings that ask for attention, whether or not
/// a review has answered them. Empty for an ended run.
/// </param>
/// <param name="ConditionSince">When the condition arose, where it is known and is not the latest review or the run's end.</param>
public sealed record StrategyRunReviewQueueItemDto(
    string ItemId,
    string RunId,
    string RunMode,
    string StrategyId,
    string StrategyName,
    string? StrategyArtifactId,
    Guid? FundAccountId,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    bool ResultRetained,
    string State,
    string Urgency,
    string Reason,
    string NextStep,
    string? LatestReviewId,
    string? LatestConclusion,
    string? LatestReviewedBy,
    DateTimeOffset? LatestReviewedAt,
    IReadOnlyList<string> ChangedSinceReview,
    bool HoldsLivePromotion,
    IReadOnlyList<string> DescendantLiveRunIds,
    int EarlierUnreviewedRunCount,
    StrategyRunReviewFollowUpDto? FollowUp,
    IReadOnlyList<StrategyRunMonitoringFindingDto>? RunningFindings = null,
    DateTimeOffset? ConditionSince = null);

/// <summary>How every paper and live run visible to the caller was read. The counts add up to <paramref name="DeployedRuns"/>.</summary>
/// <param name="NotEnded">Unreviewed runs with no recorded end whose monitoring reading asks for nothing, or that could not be read.</param>
/// <param name="ReviewedCurrent">Runs whose latest review supports them and still describes them.</param>
/// <param name="EarlierUnreviewed">Unreviewed runs that a later run of the same strategy, mode and account stands for.</param>
/// <param name="RunningAttention">Runs with no recorded end whose monitoring reading asks for attention.</param>
/// <param name="RunningReviewDue">Unreviewed runs open longer than the caller's age limit.</param>
public sealed record StrategyRunReviewQueueCountsDto(
    int DeployedRuns,
    int NotEnded,
    int AdverseReview,
    int ReviewSuperseded,
    int AwaitingReview,
    int ReviewStale,
    int Observing,
    int ReviewedCurrent,
    int EarlierUnreviewed,
    int RunningAttention = 0,
    int RunningReviewDue = 0);

/// <summary>
/// The paper and live runs that need a reviewer's attention, most pressing first. Reading it
/// changes nothing: it records no review, lifts no hold, and starts, stops and promotes nothing.
/// </summary>
/// <param name="MaxAgeDays">The age limit the caller asked for; null when none, in which case no review reads as stale.</param>
/// <param name="TotalItemCount">Items before <paramref name="Items"/> was cut to the caller's limit.</param>
/// <param name="StoreUnreadableReason">
/// Why the retained reviews cannot be relied on, or null. While it is set every live promotion is
/// held, and the queue lists only what the readable records show.
/// </param>
public sealed record StrategyRunReviewQueueDto(
    DateTimeOffset AsOf,
    int? MaxAgeDays,
    IReadOnlyList<StrategyRunReviewQueueItemDto> Items,
    int TotalItemCount,
    StrategyRunReviewQueueCountsDto Counts,
    string? StoreUnreadableReason,
    string Method,
    string AuthorityStatement);
