using System.Text.Json.Serialization;
using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Why a strategy is expected to work, written down before the research is read.</summary>
/// <param name="Rationale">The economic reason the strategy should earn a return.</param>
/// <param name="ExpectedEdge">Where the return is expected to come from, and roughly how large.</param>
/// <param name="FalsificationCriterion">The result that would mean the idea is wrong and should be dropped.</param>
/// <param name="Benchmark">What the strategy is measured against, when there is one.</param>
/// <param name="Horizon">How long a position or the strategy is expected to be held.</param>
public sealed record StrategyBuilderThesis(
    string Rationale,
    string ExpectedEdge,
    string FalsificationCriterion,
    string? Benchmark = null,
    string? Horizon = null);

/// <summary>One recorded version of a definition's thesis. Earlier versions are kept.</summary>
/// <param name="Sequence">1 for the first thesis recorded, increasing by one each time it is rewritten.</param>
/// <param name="Thesis">The thesis as written.</param>
/// <param name="RecordedAt">When it was recorded.</param>
/// <param name="RecordedBy">Who recorded it.</param>
/// <param name="DefinitionRevision">Revision of the saved definition at the time; null when the definition had been deleted.</param>
public sealed record StrategyBuilderThesisRevision(
    int Sequence,
    StrategyBuilderThesis Thesis,
    DateTimeOffset RecordedAt,
    string RecordedBy,
    string? DefinitionRevision);

/// <summary>Kind of research retained as evidence.</summary>
public enum StrategyBuilderEvidenceKind
{
    /// <summary>One backtest of the definition as saved.</summary>
    Backtest,

    /// <summary>Parameters chosen on one period and scored on the next.</summary>
    WalkForward,

    /// <summary>The same backtest repeated at several slippage levels.</summary>
    CostSensitivity,

    /// <summary>A parameter sweep, kept for how many variants were tried and which was chosen.</summary>
    Sweep,

    /// <summary>The same backtest run once per stored data source and compared.</summary>
    SourceAgreement
}

/// <summary>What a retained backtest found.</summary>
/// <param name="Summary">Headline results.</param>
/// <param name="Baseline">Headline results with the trade rules switched off; null when the definition has none.</param>
/// <param name="Attribution">Where the result came from; null when no baseline was run.</param>
/// <param name="TradeStatistics">Summary of the closed trades.</param>
/// <param name="DataQualityWarnings">Findings about the input data, as reported by the run.</param>
/// <param name="OutcomeFingerprint">
/// Hash of the daily equity and the fills. A later run of the same definition with the same
/// assumptions has the same fingerprint only when it produced the same result.
/// </param>
public sealed record StrategyBuilderBacktestEvidence(
    StrategyBuilderBacktestSummary Summary,
    StrategyBuilderBacktestSummary? Baseline,
    StrategyBuilderAttribution? Attribution,
    ComposedTradeStatistics? TradeStatistics,
    IReadOnlyList<string> DataQualityWarnings,
    string OutcomeFingerprint,
    IReadOnlyList<StrategyBuilderEconomicInputEvidence>? EconomicInputs = null)
{
    /// <summary>Exact supported Security Master fields evaluated by the primary strategy. Null for pre-capture records.</summary>
    public IReadOnlyList<StrategyBuilderSecurityTermInput>? SecurityTermInputs { get; init; }

    /// <summary>
    /// The engine's warnings and cautions about the run that could flatter its result; null when
    /// there were none or the record predates them.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BiasDisclosureItem>? BiasWarnings { get; init; }

    /// <summary>
    /// Content identity of the sealed working set the run read. Null when it read the data root as is,
    /// or when the record predates this field.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DatasetIdentity { get; init; }
}

/// <summary>Direct numeric projections supported for retained expression lineage.</summary>
public sealed record StrategyBuilderSecurityTermField(string TermPath, string ReferenceField)
{
    public static StrategyBuilderSecurityTermField DividendRate { get; } = new("preferredTerms.dividendRate", "dividend_rate");
    public static StrategyBuilderSecurityTermField RedemptionPrice { get; } = new("preferredTerms.redemptionPrice", "redemption_price");
    public static StrategyBuilderSecurityTermField ConversionRatio { get; } = new("convertibleTerms.conversionRatio", "conversion_ratio");
    public static StrategyBuilderSecurityTermField ConversionPrice { get; } = new("convertibleTerms.conversionPrice", "conversion_price");
    public static IReadOnlyList<StrategyBuilderSecurityTermField> Supported { get; } =
        Array.AsReadOnly(new[] { DividendRate, RedemptionPrice, ConversionRatio, ConversionPrice });
}

/// <summary>One evaluated input from a versioned Security Master projection read for this run.</summary>
public sealed record StrategyBuilderSecurityTermInput(
    Guid SecurityId, long StreamVersion, string Alias, string Symbol, string TermPath,
    string ReferenceField, string SourceValue, double EngineValue);

/// <summary>What a retained walk-forward study found.</summary>
/// <param name="TrainingDays">Days in each training period.</param>
/// <param name="TestDays">Days in each test period.</param>
/// <param name="StepDays">Days between windows; 0 means the test length.</param>
/// <param name="AnchoredTraining">True when training always started on the first day.</param>
/// <param name="Objective">What training selected on.</param>
/// <param name="Parameters">The values tried in each training period.</param>
/// <param name="Windows">Windows walked.</param>
/// <param name="WindowsScored">Windows whose test period produced a result.</param>
/// <param name="OutOfSampleNetPnl">Net result summed over the test periods.</param>
/// <param name="OutOfSampleRuleContribution">What the trade rules added over the test periods.</param>
/// <param name="OutOfSampleClosedTrades">Trades closed in the test periods.</param>
/// <param name="OutOfSampleWinRate">Share of those trades that gained.</param>
/// <param name="MeanTrainObjective">Mean objective of the selected runs on their training periods.</param>
/// <param name="MeanTestObjective">Mean objective of the same parameters on the following test periods.</param>
public sealed record StrategyBuilderWalkForwardEvidence(
    int TrainingDays,
    int TestDays,
    int StepDays,
    bool AnchoredTraining,
    StrategyBuilderObjective Objective,
    IReadOnlyList<StrategyBuilderParameterRange> Parameters,
    int Windows,
    int WindowsScored,
    decimal? OutOfSampleNetPnl,
    decimal? OutOfSampleRuleContribution,
    int OutOfSampleClosedTrades,
    double? OutOfSampleWinRate,
    double? MeanTrainObjective,
    double? MeanTestObjective)
{
    /// <summary>Absent for earlier studies and unsuccessful requests.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrategyBuilderWalkForwardDiagnostics? Diagnostics { get; init; }

    /// <summary>
    /// Days left unused between each training period and its test period. Zero, and omitted from
    /// the record, for studies whose test periods follow training directly, including earlier ones.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int EmbargoDays { get; init; }
}

/// <summary>One slippage level of a retained cost study.</summary>
/// <param name="SlippageBasisPoints">Slippage charged on every fill.</param>
/// <param name="RuleContribution">What the trade rules added at that level; null when the run failed.</param>
/// <param name="NetPnl">Net result at that level; null when the run failed.</param>
public sealed record StrategyBuilderCostLevel(decimal SlippageBasisPoints, decimal? RuleContribution, decimal? NetPnl);

/// <summary>What a retained cost study found.</summary>
/// <param name="Levels">Each level tested, cheapest first.</param>
/// <param name="BreakevenSlippageBasisPoints">Slippage at which the rules' contribution reaches zero; null when it does not cross zero within the levels tested.</param>
public sealed record StrategyBuilderCostEvidence(
    IReadOnlyList<StrategyBuilderCostLevel> Levels,
    decimal? BreakevenSlippageBasisPoints);

/// <summary>What a retained parameter sweep found.</summary>
/// <param name="Objective">What the runs were ranked on.</param>
/// <param name="Parameters">The values tried.</param>
/// <param name="Runs">Combinations run.</param>
/// <param name="RunsFailed">Combinations that produced no result.</param>
/// <param name="PriorTrials">Earlier variants the researcher declared.</param>
/// <param name="SelectedParameters">Parameters of the best run; null when no run could be ranked.</param>
/// <param name="SelectedObjective">Objective of the best run.</param>
/// <param name="Selection">How far choosing the best of the runs could explain its Sharpe ratio.</param>
/// <param name="WorstRetention">Smallest share of the best run's objective kept by a neighbouring run.</param>
/// <param name="Overfitting">How often the run chosen on one half of the window fell to the median or below on the other; null on records kept before it was measured.</param>
public sealed record StrategyBuilderSweepEvidence(
    StrategyBuilderObjective Objective,
    IReadOnlyList<StrategyBuilderParameterRange> Parameters,
    int Runs,
    int RunsFailed,
    int PriorTrials,
    IReadOnlyDictionary<string, double>? SelectedParameters,
    double? SelectedObjective,
    StrategyBuilderSelectionEvidence? Selection,
    double? WorstRetention,
    StrategyBuilderOverfittingEvidence? Overfitting = null);

/// <summary>One source's run in a retained source comparison.</summary>
/// <param name="Source">The source, as recorded on the stored bars.</param>
/// <param name="Status">Whether the run happened.</param>
/// <param name="NetPnl">Net result on this source's bars alone; null unless the run happened.</param>
/// <param name="TotalReturn">Total return as a fraction; null unless the run happened.</param>
/// <param name="Entries">Trades the rules opened; null unless the run happened.</param>
/// <param name="ClosedTrades">Of those, trades that closed; null unless the run happened.</param>
/// <param name="RuleContribution">What the trade rules added over the rules-off baseline; null when no baseline was run.</param>
public sealed record StrategyBuilderSourceRunEvidence(
    string Source,
    StrategyBuilderProviderRunStatus Status,
    decimal? NetPnl = null,
    decimal? TotalReturn = null,
    int? Entries = null,
    int? ClosedTrades = null,
    decimal? RuleContribution = null);

/// <summary>Two sources' runs set against each other in a retained source comparison. Differences are the second less the first.</summary>
/// <param name="First">The first source.</param>
/// <param name="Second">The second source.</param>
/// <param name="Agreement">How far the two runs agree.</param>
/// <param name="SharedEntries">Trades both runs entered.</param>
/// <param name="OnlyInFirst">Trades only the first run entered.</param>
/// <param name="OnlyInSecond">Trades only the second run entered.</param>
/// <param name="ExitDifferences">Shared trades that exited on a different day or for a different reason.</param>
/// <param name="NetPnlDifference">The second run's net result less the first's.</param>
/// <param name="TotalReturnDifference">The second run's total return less the first's, as a fraction.</param>
/// <param name="NetPnlSignDiffers">True when one run made money and the other lost it.</param>
/// <param name="RuleContributionSignDiffers">True when the rules added value on one source and cost it on the other; null when either run has no baseline.</param>
/// <param name="SharedDays">Days both sources have a bar for, summed over the instruments.</param>
/// <param name="DisputedDays">Of those, days the closes differ by more than the tolerance.</param>
/// <param name="DaysOnlyInFirst">Days only the first source has a bar for, summed over the instruments.</param>
/// <param name="DaysOnlyInSecond">Days only the second source has a bar for, summed over the instruments.</param>
/// <param name="LargestDifferenceBasisPoints">The widest difference between closes on a shared day, across the instruments; null when no day is shared.</param>
public sealed record StrategyBuilderSourcePairEvidence(
    string First,
    string Second,
    StrategyBuilderProviderAgreement Agreement,
    int SharedEntries,
    int OnlyInFirst,
    int OnlyInSecond,
    int ExitDifferences,
    decimal NetPnlDifference,
    decimal TotalReturnDifference,
    bool NetPnlSignDiffers,
    bool? RuleContributionSignDiffers,
    int SharedDays,
    int DisputedDays,
    int DaysOnlyInFirst,
    int DaysOnlyInSecond,
    decimal? LargestDifferenceBasisPoints)
{
    /// <summary>Equity and simulated fill evidence. Absent on older comparisons.</summary>
    public StrategyBuilderProviderImpact? Impact { get; init; }
}

/// <summary>
/// What a retained source comparison found: the counts and signs of the study, without its
/// per-trade and per-instrument lists.
/// </summary>
/// <param name="PriceToleranceBasisPoints">The tolerance closes were compared at.</param>
/// <param name="Sources">One row per source, by name. Fewer than two that ran means there was nothing to compare.</param>
/// <param name="Comparisons">Every pair of sources that ran, set against each other.</param>
public sealed record StrategyBuilderSourceEvidence(
    decimal PriceToleranceBasisPoints,
    IReadOnlyList<StrategyBuilderSourceRunEvidence> Sources,
    IReadOnlyList<StrategyBuilderSourcePairEvidence> Comparisons,
    IReadOnlyList<string>? StoredSources = null)
{
    /// <summary>Verified sealed dataset if captured. Absent on older or unsealed studies.</summary>
    public string? DatasetIdentity { get; init; }

    /// <summary>Stored sources the comparison did not include, for example because the request named a subset.</summary>
    public IReadOnlyList<string> UncomparedSources() =>
        [.. (StoredSources ?? []).Where(stored => !Sources.Any(source => string.Equals(source.Source, stored, StringComparison.Ordinal)))];
}

/// <summary>
/// Research the server ran on a saved definition and kept. A record is written once and never
/// changed: it holds the definition exactly as it was evaluated, so the revision stays readable
/// after the saved definition moves on or is deleted.
/// </summary>
/// <param name="EvidenceId">Identifier within the definition.</param>
/// <param name="DefinitionId">Saved definition the research was run on.</param>
/// <param name="DefinitionRevision">Content hash of the definition evaluated.</param>
/// <param name="EconomicFingerprint">Content hash of the definition ignoring its name, description and version label.</param>
/// <param name="Kind">Kind of research.</param>
/// <param name="RecordedAt">When it was run and recorded.</param>
/// <param name="RecordedBy">Who recorded it.</param>
/// <param name="Assumptions">Window, capital, costs and corporate-action source used; carries no definition.</param>
/// <param name="Warnings">Things that limit how far the result can be trusted, as reported by the run.</param>
/// <param name="Definition">The definition as evaluated; omitted from lists.</param>
/// <param name="Note">The researcher's conclusion, when one was written.</param>
/// <param name="Backtest">Result of a backtest.</param>
/// <param name="WalkForward">Result of a walk-forward study.</param>
/// <param name="CostSensitivity">Result of a cost study.</param>
/// <param name="Sweep">Result of a parameter sweep.</param>
/// <param name="SourceAgreement">Result of a source comparison.</param>
public sealed record StrategyBuilderEvidenceRecord(
    string EvidenceId,
    string DefinitionId,
    string DefinitionRevision,
    string EconomicFingerprint,
    StrategyBuilderEvidenceKind Kind,
    DateTimeOffset RecordedAt,
    string RecordedBy,
    StrategyBuilderBacktestRequest Assumptions,
    IReadOnlyList<string> Warnings,
    StrategyDefinition? Definition = null,
    string? Note = null,
    StrategyBuilderBacktestEvidence? Backtest = null,
    StrategyBuilderWalkForwardEvidence? WalkForward = null,
    StrategyBuilderCostEvidence? CostSensitivity = null,
    StrategyBuilderSweepEvidence? Sweep = null,
    StrategyBuilderSourceEvidence? SourceAgreement = null,
    string? StrategyArtifactId = null);

/// <summary>Outcome of running a retained backtest again.</summary>
public enum StrategyBuilderReproductionOutcome
{
    /// <summary>The same definition and assumptions produced the same equity and fills.</summary>
    Reproduced,

    /// <summary>They produced a different result, so something the run reads has changed.</summary>
    Diverged,

    /// <summary>The run could not be completed this time.</summary>
    CouldNotRun
}

/// <summary>A later re-run of a retained backtest, kept beside the evidence it checked.</summary>
/// <param name="CheckId">Identifier within the definition.</param>
/// <param name="EvidenceId">Evidence that was re-run.</param>
/// <param name="CheckedAt">When.</param>
/// <param name="CheckedBy">Who asked for it.</param>
/// <param name="Outcome">Whether the result was the same.</param>
/// <param name="Detail">What was compared and what differed.</param>
/// <param name="RecordedNetPnl">Net result in the evidence.</param>
/// <param name="ObservedNetPnl">Net result of the re-run; null when it could not run.</param>
/// <param name="RecordedFillCount">Fills in the evidence.</param>
/// <param name="ObservedFillCount">Fills in the re-run; null when it could not run.</param>
public sealed record StrategyBuilderReproductionCheck(
    string CheckId,
    string EvidenceId,
    DateTimeOffset CheckedAt,
    string CheckedBy,
    StrategyBuilderReproductionOutcome Outcome,
    string Detail,
    decimal? RecordedNetPnl = null,
    decimal? ObservedNetPnl = null,
    int? RecordedFillCount = null,
    int? ObservedFillCount = null);

/// <summary>Whether retained evidence describes the definition as it is saved now.</summary>
public enum StrategyBuilderEvidenceApplicability
{
    /// <summary>It was run on the revision now saved.</summary>
    Current,

    /// <summary>It was run on a revision that differs only in name, description or version label.</summary>
    LabelOnlyDifference,

    /// <summary>It was run on a revision whose instruments, parameters or rules differ.</summary>
    Superseded,

    /// <summary>The definition is no longer saved, so there is nothing for it to describe.</summary>
    DefinitionMissing
}

/// <summary>One retained record as listed: without the definition snapshot, with its standing.</summary>
/// <param name="Record">The record, with <see cref="StrategyBuilderEvidenceRecord.Definition"/> omitted.</param>
/// <param name="Applicability">Whether it describes the saved definition.</param>
/// <param name="LatestCheck">The most recent re-run attempt, when there has been one.</param>
/// <param name="LatestConclusiveCheck">
/// The most recent re-run that completed and compared results. A later attempt that could not
/// run does not replace it, so a known divergence stays known.
/// </param>
public sealed record StrategyBuilderEvidenceEntry(
    StrategyBuilderEvidenceRecord Record,
    StrategyBuilderEvidenceApplicability Applicability,
    StrategyBuilderReproductionCheck? LatestCheck = null,
    StrategyBuilderReproductionCheck? LatestConclusiveCheck = null);

/// <summary>Standing of one readiness requirement.</summary>
public enum StrategyBuilderReadinessStatus
{
    /// <summary>Retained evidence meets it.</summary>
    Satisfied,

    /// <summary>Nothing retained for the saved revision addresses it.</summary>
    Missing,

    /// <summary>Evidence exists but is too old or no longer reproduces.</summary>
    Stale,

    /// <summary>Evidence exists and what it shows needs a person's judgement.</summary>
    ReviewRequired,

    /// <summary>The requirement does not apply to this definition.</summary>
    NotApplicable
}

/// <summary>One line of the readiness review.</summary>
/// <param name="Id">Stable identifier.</param>
/// <param name="Title">What is required.</param>
/// <param name="Mandatory">True when the review is incomplete while this is missing or stale.</param>
/// <param name="Status">Where it stands.</param>
/// <param name="Detail">The figures or the gap, in words.</param>
/// <param name="EvidenceIds">Records the line was read from.</param>
public sealed record StrategyBuilderReadinessRequirement(
    string Id,
    string Title,
    bool Mandatory,
    StrategyBuilderReadinessStatus Status,
    string Detail,
    IReadOnlyList<string> EvidenceIds);

/// <summary>Result of the readiness review.</summary>
public enum StrategyBuilderReadinessOutcome
{
    /// <summary>The mandatory evidence is retained for the saved revision, current, and raises nothing to review.</summary>
    EvidenceComplete,

    /// <summary>The mandatory evidence is retained and current, and something it shows needs a person's judgement.</summary>
    FindingsToReview,

    /// <summary>Mandatory evidence is missing or stale.</summary>
    EvidenceIncomplete,

    /// <summary>The definition is no longer saved; only its history can be read.</summary>
    DefinitionMissing
}

/// <summary>One difference between two revisions of a definition.</summary>
/// <param name="Area">Part of the definition: parameters, instruments, series, rules and so on.</param>
/// <param name="Detail">What changed.</param>
/// <param name="Economic">False when the change is to the name, description or version label only.</param>
public sealed record StrategyDefinitionChange(string Area, string Detail, bool Economic = true);

/// <summary>
/// Whether the saved revision has the research evidence expected before deployment is prepared.
/// The review reads retained records; it approves nothing and grants no authority to trade.
/// </summary>
/// <param name="Outcome">Whether the mandatory evidence is complete.</param>
/// <param name="AssessedAt">When the review was computed.</param>
/// <param name="MaxEvidenceAgeDays">Age beyond which evidence is reported stale.</param>
/// <param name="Requirements">Each requirement and where it stands.</param>
/// <param name="SupersededEvidence">Records run on earlier revisions, which do not count toward this one.</param>
/// <param name="SupersededRevision">The most recent earlier revision that has evidence.</param>
/// <param name="ChangesSinceSupersededRevision">How the saved definition differs from that revision.</param>
/// <param name="Authority">Statement of what the review does not do.</param>
public sealed record StrategyBuilderReadinessReview(
    StrategyBuilderReadinessOutcome Outcome,
    DateTimeOffset AssessedAt,
    int MaxEvidenceAgeDays,
    IReadOnlyList<StrategyBuilderReadinessRequirement> Requirements,
    int SupersededEvidence = 0,
    string? SupersededRevision = null,
    IReadOnlyList<StrategyDefinitionChange>? ChangesSinceSupersededRevision = null,
    string Authority = StrategyBuilderReadinessReview.AuthorityStatement)
{
    /// <summary>What the review is not.</summary>
    public const string AuthorityStatement =
        "This review reads retained research. It is not an approval, does not promote the strategy, and grants no authority to trade on paper or live.";
}

/// <summary>Everything retained about one definition's research.</summary>
/// <param name="DefinitionId">The definition.</param>
/// <param name="CurrentRevision">Revision now saved; null when the definition has been deleted.</param>
/// <param name="Thesis">The thesis as last written; null when none has been.</param>
/// <param name="ThesisHistory">Every recorded thesis, oldest first.</param>
/// <param name="Evidence">Retained research, newest first.</param>
/// <param name="Review">The readiness review.</param>
/// <param name="UnreadableRecords">Files in the definition's research folder that could not be read or failed their integrity check.</param>
public sealed record StrategyBuilderResearchFile(
    string DefinitionId,
    string? CurrentRevision,
    StrategyBuilderThesisRevision? Thesis,
    IReadOnlyList<StrategyBuilderThesisRevision> ThesisHistory,
    IReadOnlyList<StrategyBuilderEvidenceEntry> Evidence,
    StrategyBuilderReadinessReview Review,
    int UnreadableRecords = 0);

/// <summary>Request to run research on the saved definition and keep the result.</summary>
/// <param name="Kind">Kind of research to run.</param>
/// <param name="ExpectedRevision">Revision the researcher is looking at. The request is refused when the saved definition has moved on.</param>
/// <param name="Backtest">Window, capital and costs. It must not carry a definition: the saved one is used.</param>
/// <param name="Parameters">Values to try, for a sweep or a walk-forward study.</param>
/// <param name="Objective">What a sweep ranks on or a walk-forward study selects on.</param>
/// <param name="PriorTrials">Earlier variants to count in a sweep's selection evidence.</param>
/// <param name="TrainingDays">Walk-forward training period.</param>
/// <param name="TestDays">Walk-forward test period.</param>
/// <param name="StepDays">Days between walk-forward windows; 0 means the test length.</param>
/// <param name="AnchoredTraining">True to start every walk-forward training period on the first day.</param>
/// <param name="EmbargoDays">Days left unused between each walk-forward training period and its test period.</param>
/// <param name="SlippageBasisPoints">Levels for a cost study; the default ladder when omitted.</param>
/// <param name="Note">The researcher's conclusion, kept with the record.</param>
/// <param name="PriceToleranceBasisPoints">For a source comparison, how far two closes may differ before the day counts as disputed; the study's default when omitted.</param>
/// <param name="Sources">For a source comparison, the sources to compare; every stored source when omitted.</param>
public sealed record StrategyBuilderRecordEvidenceRequest(
    StrategyBuilderEvidenceKind Kind,
    string? ExpectedRevision,
    StrategyBuilderBacktestRequest? Backtest,
    IReadOnlyList<StrategyBuilderParameterRange>? Parameters = null,
    StrategyBuilderObjective Objective = StrategyBuilderObjective.RuleContribution,
    int PriorTrials = 0,
    int TrainingDays = 0,
    int TestDays = 0,
    int StepDays = 0,
    bool AnchoredTraining = false,
    IReadOnlyList<decimal>? SlippageBasisPoints = null,
    string? Note = null,
    decimal? PriceToleranceBasisPoints = null,
    IReadOnlyList<string>? Sources = null,
    int EmbargoDays = 0);

/// <summary>How a request to record evidence, a thesis or a re-run ended.</summary>
public enum StrategyBuilderEvidenceStatus
{
    /// <summary>It was written.</summary>
    Recorded,

    /// <summary>No such saved definition, or no such evidence.</summary>
    NotFound,

    /// <summary>The saved definition is not the revision the request named.</summary>
    RevisionConflict,

    /// <summary>The request cannot be honoured as written, or the research did not produce a result.</summary>
    Refused,

    /// <summary>The definition already holds as many records as are kept.</summary>
    LimitReached
}

/// <summary>Result of a request to record evidence, a thesis or a re-run.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Error">Why, when nothing was written.</param>
/// <param name="CurrentRevision">On a revision conflict, the revision now saved.</param>
/// <param name="Evidence">The record written.</param>
/// <param name="Thesis">The thesis written.</param>
/// <param name="Check">The re-run written.</param>
public sealed record StrategyBuilderEvidenceResult(
    StrategyBuilderEvidenceStatus Status,
    string? Error = null,
    string? CurrentRevision = null,
    StrategyBuilderEvidenceRecord? Evidence = null,
    StrategyBuilderThesisRevision? Thesis = null,
    StrategyBuilderReproductionCheck? Check = null);
