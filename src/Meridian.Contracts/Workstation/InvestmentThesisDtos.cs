namespace Meridian.Contracts.Workstation;

/// <summary>Tokens shared by clients that read or record an investment thesis.</summary>
public static class InvestmentThesisTokens
{
    /// <summary>Net return over the retained result's window, as a fraction (0.10 is 10%).</summary>
    public const string MeasureTotalReturn = "total-return";

    /// <summary>Annualized return of a backtest, as a fraction. Not read on a paper or live run.</summary>
    public const string MeasureAnnualizedReturn = "annualized-return";

    /// <summary>Largest fall from a peak, as a fraction of the peak. A criterion on it is an upper limit.</summary>
    public const string MeasureMaxDrawdown = "max-drawdown";

    /// <summary>Sharpe ratio of a backtest. Not read on a paper or live run.</summary>
    public const string MeasureSharpeRatio = "sharpe-ratio";

    /// <summary>Number of fills in the retained result: a floor on how much trading the evidence rests on.</summary>
    public const string MeasureFillCount = "fill-count";

    /// <summary>Sharpe ratio of the stitched out-of-sample curve recorded on the backtest.</summary>
    public const string MeasureOutOfSampleSharpe = "out-of-sample-sharpe";

    /// <summary>Mean out-of-sample to in-sample objective ratio recorded on the backtest (1 is no degradation).</summary>
    public const string MeasureWalkForwardDegradation = "walk-forward-degradation";

    public const string ComparatorAtLeast = "at-least";
    public const string ComparatorAtMost = "at-most";

    /// <summary>Read on the backtest named as a candidate's research.</summary>
    public const string StageResearch = "research";

    /// <summary>Read on the latest paper or live run of a candidate's strategy version.</summary>
    public const string StageDeployed = "deployed";

    public const string ReadingMet = "met";
    public const string ReadingNotMet = "not-met";

    /// <summary>The figure is not retained. It is never read as zero, and never as met.</summary>
    public const string ReadingUnavailable = "unavailable";

    public const string StatusOpen = "open";
    public const string StatusConcluded = "concluded";

    /// <summary>A conclusion is retained, but the thesis, its candidates or their figures changed since.</summary>
    public const string StatusConclusionSuperseded = "conclusion-superseded";

    public const string ConclusionSupportedSoFar = "supported-so-far";
    public const string ConclusionNotSupported = "not-supported";
    public const string ConclusionInconclusive = "inconclusive";
    public const string ConclusionWithdrawn = "withdrawn";

    public const string CurrencyCurrent = "current";
    public const string CurrencySuperseded = "superseded";

    /// <summary>The run's strategy version is a candidate of the thesis.</summary>
    public const string RelationCandidateVersion = "candidate-version";

    /// <summary>The run was started from a candidate's research run and retained no version of its own.</summary>
    public const string RelationCandidateDescendant = "candidate-descendant";

    /// <summary>Another version of the same strategy is a candidate. This version has not been linked.</summary>
    public const string RelationSameStrategyOtherVersion = "same-strategy-other-version";

    public static readonly IReadOnlyList<string> Measures =
    [
        MeasureTotalReturn, MeasureAnnualizedReturn, MeasureMaxDrawdown, MeasureSharpeRatio,
        MeasureFillCount, MeasureOutOfSampleSharpe, MeasureWalkForwardDegradation
    ];

    public static readonly IReadOnlyList<string> Conclusions =
        [ConclusionSupportedSoFar, ConclusionNotSupported, ConclusionInconclusive, ConclusionWithdrawn];

    /// <summary>The thesis expects the strategy's net return to be above zero.</summary>
    public const string ExpectedSignPositive = "positive";

    /// <summary>The thesis expects the strategy's net return to be below zero (for example, a hedge that costs carry).</summary>
    public const string ExpectedSignNegative = "negative";

    public static readonly IReadOnlyList<string> ExpectedSigns = [ExpectedSignPositive, ExpectedSignNegative];
}

/// <summary>
/// A measurable condition stated with the thesis. The comparator follows from the measure: a
/// drawdown criterion is an upper limit, every other criterion a floor.
/// </summary>
public sealed record InvestmentThesisCriterionDto(
    string Code,
    string Measure,
    string Comparator,
    decimal Threshold,
    string Stage,
    string? Note);

/// <summary>A criterion as a caller states it. The server assigns the code and the comparator.</summary>
public sealed record InvestmentThesisCriterionRequest(
    string? Measure,
    decimal? Threshold,
    string? Stage,
    string? Note = null);

/// <summary>
/// One wording of a thesis. A revision adds a wording; it never replaces an earlier one.
/// <paramref name="ExpectedSign"/> is the direction of net return the thesis predicts, one of
/// <see cref="InvestmentThesisTokens.ExpectedSigns"/>; null on wordings that stated none.
/// </summary>
public sealed record InvestmentThesisRevisionDto(
    int Revision,
    string Title,
    string Rationale,
    string? ExpectedReturnSource,
    string? Universe,
    string? Horizon,
    string? Benchmark,
    string? InvalidatedBy,
    IReadOnlyList<InvestmentThesisCriterionDto> Criteria,
    string StatedBy,
    DateTimeOffset StatedAt,
    string? RevisionReason,
    string? ExpectedSign = null);

/// <summary>A strategy version put forward to test the thesis, named by the backtest that is its research.</summary>
public sealed record InvestmentThesisCandidateDto(
    string CandidateId,
    string RunId,
    string StrategyId,
    string StrategyName,
    string? StrategyArtifactId,
    string? Label,
    string LinkedBy,
    DateTimeOffset LinkedAt,
    int LinkedAtRevision,
    string? WithdrawnBy = null,
    DateTimeOffset? WithdrawnAt = null,
    string? WithdrawalReason = null);

/// <summary>One criterion read on one retained result.</summary>
public sealed record InvestmentThesisCriterionReadingDto(
    string Code,
    string Measure,
    string Comparator,
    decimal Threshold,
    decimal? Observed,
    string Reading,
    string? Detail);

/// <summary>The criteria of one stage read on one run.</summary>
public sealed record InvestmentThesisStageEvidenceDto(
    string RunId,
    string RunMode,
    DateOnly? From,
    DateOnly? To,
    bool ResultRetained,
    IReadOnlyList<InvestmentThesisCriterionReadingDto> Readings,
    int Met,
    int NotMet,
    int Unavailable);

/// <summary>
/// What is retained for one candidate. <see cref="Research"/> is null when the named backtest is
/// no longer visible. <see cref="Deployed"/> is null when the version has no paper or live run.
/// </summary>
public sealed record InvestmentThesisCandidateEvidenceDto(
    InvestmentThesisCandidateDto Candidate,
    InvestmentThesisStageEvidenceDto? Research,
    InvestmentThesisStageEvidenceDto? Deployed,
    int BacktestsOfVersion,
    int? BacktestsOfVersionMeetingResearchCriteria,
    int PaperRunsOfVersion,
    int LiveRunsOfVersion,
    IReadOnlyList<string> Notes);

/// <summary>
/// How much was tried under the thesis. The more versions and backtests behind a result, the more
/// likely one of them meets the criteria by chance. The counts are stated; no adjustment is applied.
/// </summary>
public sealed record InvestmentThesisTrialDisclosureDto(
    int CandidateCount,
    int WithdrawnCandidateCount,
    int BacktestsOfCandidateVersions,
    int OtherBacktestsOfCandidateStrategies,
    bool CriteriaStatedAfterResearchEnded,
    string Statement);

/// <summary>A person's retained conclusion on the thesis, with the figures it was reached on.</summary>
public sealed record InvestmentThesisConclusionDto(
    string ConclusionId,
    string Conclusion,
    string Reason,
    int Revision,
    string EvidenceFingerprint,
    int CandidateCount,
    int BacktestsOfCandidateVersions,
    string ConcludedBy,
    DateTimeOffset ConcludedAt);

/// <summary>
/// A thesis with the evidence retained for its candidates at the time of the read. Reading it
/// writes nothing. It is not an approval and gives no permission to trade.
/// </summary>
public sealed record InvestmentThesisDto(
    string ThesisId,
    string Status,
    InvestmentThesisRevisionDto Current,
    IReadOnlyList<InvestmentThesisRevisionDto> EarlierRevisions,
    IReadOnlyList<InvestmentThesisCandidateEvidenceDto> Candidates,
    IReadOnlyList<InvestmentThesisCandidateDto> WithdrawnCandidates,
    InvestmentThesisTrialDisclosureDto Trials,
    InvestmentThesisConclusionDto? Conclusion,
    string? ConclusionCurrency,
    IReadOnlyList<string> ConclusionChanges,
    IReadOnlyList<InvestmentThesisConclusionDto> EarlierConclusions,
    string EvidenceFingerprint,
    IReadOnlyList<string> Notes,
    string Method)
{
    /// <summary>Strategy versions retired under this thesis, latest first.</summary>
    public IReadOnlyList<StrategyRetirementDto> Retirements { get; init; } = [];
}

/// <summary>
/// The closing record of one strategy version: the thesis outcome, what its last deployed run did
/// beside its research, and what was found when it was retired. It is never changed afterwards.
/// </summary>
/// <param name="Conclusion">The thesis conclusion in force when the version was retired.</param>
/// <param name="Lessons">What the person retiring it learned.</param>
/// <param name="Deployed">The deployed criteria read on the latest paper or live run; null when there was none.</param>
/// <param name="Comparison">That run beside its backtest; null when there was no such run.</param>
/// <param name="HoldingsNote">What became of positions the runs' own records do not show closed; null when none were left.</param>
public sealed record StrategyRetirementDto(
    string RetirementId,
    string CandidateId,
    string StrategyId,
    string StrategyName,
    string StrategyArtifactId,
    string? Label,
    int ThesisRevision,
    InvestmentThesisConclusionDto Conclusion,
    string Lessons,
    InvestmentThesisStageEvidenceDto? Research,
    InvestmentThesisStageEvidenceDto? Deployed,
    StrategyRunResearchComparisonDto? Comparison,
    IReadOnlyList<StrategyRetirementRunDto> Runs,
    string? HoldingsNote,
    string RetiredBy,
    DateTimeOffset RetiredAt);

/// <summary>What was found for one paper or live run of a version when it was retired.</summary>
/// <param name="Flat">Whether the run's own fills leave no position; null when its record cannot show it.</param>
/// <param name="LiveAuthorization">None, Revoked or Expired for a live run; null for a paper run.</param>
public sealed record StrategyRetirementRunDto(
    string RunId,
    string RunMode,
    DateTimeOffset EndedAt,
    bool? Flat,
    string Holdings,
    string? LiveAuthorization);

/// <summary>
/// A thesis in a list. <c>LatestConclusion</c> is the conclusion as recorded; whether it still
/// describes the retained figures is established only by reading the thesis.
/// </summary>
public sealed record InvestmentThesisSummaryDto(
    string ThesisId,
    string Title,
    int Revision,
    int CandidateCount,
    string? LatestConclusion,
    string StatedBy,
    DateTimeOffset StatedAt,
    DateTimeOffset LastChangedAt);

/// <summary>Theses retained in the caller's scope, and how many stored records could not be read.</summary>
public sealed record InvestmentThesisListDto(
    IReadOnlyList<InvestmentThesisSummaryDto> Theses,
    int UnreadableRecords);

/// <summary>How a run relates to a thesis.</summary>
public sealed record StrategyRunThesisLinkDto(
    string ThesisId,
    string Title,
    int Revision,
    string Relation,
    string CandidateId,
    string CandidateRunId,
    string? CandidateLabel,
    string Rationale,
    string? InvalidatedBy,
    string? LatestConclusion,
    string Detail,
    string? ExpectedSign = null);

/// <summary>The theses a run was researched under, found through its strategy version.</summary>
public sealed record StrategyRunThesesDto(
    string RunId,
    string RunMode,
    string? StrategyArtifactId,
    IReadOnlyList<StrategyRunThesisLinkDto> Theses,
    IReadOnlyList<string> Notes);

public sealed record StateInvestmentThesisRequest(
    string? Title,
    string? Rationale,
    string? ExpectedReturnSource = null,
    string? Universe = null,
    string? Horizon = null,
    string? Benchmark = null,
    string? InvalidatedBy = null,
    IReadOnlyList<InvestmentThesisCriterionRequest>? Criteria = null,
    string? CandidateRunId = null,
    string? CandidateLabel = null,
    string? ExpectedSign = null);

public sealed record ReviseInvestmentThesisRequest(
    int ExpectedRevision,
    string? Reason,
    string? Title,
    string? Rationale,
    string? ExpectedReturnSource = null,
    string? Universe = null,
    string? Horizon = null,
    string? Benchmark = null,
    string? InvalidatedBy = null,
    IReadOnlyList<InvestmentThesisCriterionRequest>? Criteria = null,
    string? ExpectedSign = null);

public sealed record LinkInvestmentThesisCandidateRequest(string? RunId, string? Label = null);

public sealed record WithdrawInvestmentThesisCandidateRequest(string? CandidateId, string? Reason);

/// <summary>
/// <paramref name="ExpectedFingerprint"/> is the fingerprint of the reading the reviewer saw. A
/// conclusion is refused when the figures have changed since.
/// </summary>
public sealed record ConcludeInvestmentThesisRequest(string? Conclusion, string? Reason, string? ExpectedFingerprint);

/// <summary>
/// Retires one candidate's strategy version. It is refused while the thesis has no conclusion that
/// matches <paramref name="ExpectedFingerprint"/>, or while a run of the version can still trade.
/// </summary>
/// <param name="HoldingsNote">Required when a run's own record does not show its positions closed.</param>
/// <param name="EndIdleRuns">Confirms that runs of the version that are open but not running are ended for good.</param>
public sealed record RetireStrategyVersionRequest(
    string? CandidateId, string? Lessons, string? ExpectedFingerprint, string? HoldingsNote = null, bool EndIdleRuns = false);
