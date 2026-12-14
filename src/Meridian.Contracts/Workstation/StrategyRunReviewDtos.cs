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
