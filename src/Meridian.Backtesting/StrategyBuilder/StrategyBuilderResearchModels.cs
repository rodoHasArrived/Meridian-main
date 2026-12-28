using System.Text.Json.Serialization;
using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>What a research study ranks runs by. Higher is always better.</summary>
public enum StrategyBuilderObjective
{
    /// <summary>Net result less the result of the same definition with its trade rules off.</summary>
    RuleContribution,

    /// <summary>Net profit or loss of the run.</summary>
    NetPnl,

    /// <summary>Total return of the run.</summary>
    TotalReturn,

    /// <summary>Sharpe ratio of the run.</summary>
    SharpeRatio,

    /// <summary>Sum of the closed trades' gains against not having traded.</summary>
    ClosedTradePnl,

    /// <summary>Share of closed trades that gained.</summary>
    WinRate,

    /// <summary>Total return divided by the largest drawdown.</summary>
    ReturnOverDrawdown
}

/// <summary>Values to try for one of the definition's named parameters.</summary>
/// <param name="Name">Parameter name, as declared in the definition.</param>
/// <param name="Values">Values to try.</param>
public sealed record StrategyBuilderParameterRange(string Name, IReadOnlyList<double> Values);

/// <summary>One backtest inside a study.</summary>
/// <param name="Parameters">Parameter values this run used, over the definition's own.</param>
/// <param name="Objective">The value the study ranks by; null when it could not be computed.</param>
/// <param name="Summary">Headline result.</param>
/// <param name="RuleContribution">Net result less the rules-off baseline; null without trade rules.</param>
/// <param name="TradeStatistics">Closed-trade statistics.</param>
/// <param name="Error">Why the run produced no result.</param>
/// <param name="Warnings">What qualifies this run's result: its data-quality findings, and a note when its rules-off baseline failed. Null when there is nothing to say.</param>
/// <param name="ReturnStatistics">Sharpe ratio of the run's weekday returns, over the rules-off baseline when there is one, with its sampling inputs; null when the returns are too few or do not vary.</param>
public sealed record StrategyBuilderResearchRun(
    IReadOnlyDictionary<string, double> Parameters,
    double? Objective = null,
    StrategyBuilderBacktestSummary? Summary = null,
    decimal? RuleContribution = null,
    ComposedTradeStatistics? TradeStatistics = null,
    string? Error = null,
    StrategyBuilderReturnStatistics? ReturnStatistics = null,
    IReadOnlyList<string>? Warnings = null)
{
    internal ResearchWorkingSetEvidence? WorkingSet { get; init; }

    /// <summary>Which stored source each instrument's bars came from; kept for a retained sweep and not serialized.</summary>
    internal IReadOnlyList<StrategyBuilderDataSource>? DataSources { get; init; }

    /// <summary>
    /// The weekday returns <see cref="ReturnStatistics"/> was measured on, dated by the close
    /// each ends at; kept for the study's overfitting estimate and not serialized.
    /// </summary>
    internal StrategyBuilderDatedReturns? Returns { get; init; }
}

/// <summary>A run's weekday returns, each dated by the close it ends at, on one basis.</summary>
internal sealed record StrategyBuilderDatedReturns(
    IReadOnlyList<DateOnly> Dates,
    IReadOnlyList<double> Values,
    StrategyBuilderReturnBasis Basis);

/// <summary>
/// Result of combinatorially symmetric cross-validation over several trials' return series.
/// Sharpe ratios are per period, with no risk-free deduction.
/// </summary>
/// <param name="Trials">Series compared.</param>
/// <param name="Partitions">Contiguous blocks the periods were cut into.</param>
/// <param name="ObservationsUsed">Periods inside the blocks.</param>
/// <param name="ObservationsLeftOut">Earliest periods left out so the blocks are the same size.</param>
/// <param name="Splits">In-sample/out-of-sample splits evaluated: every choice of half the blocks.</param>
/// <param name="Probability">Share of splits in which the in-sample best ranked at or below the out-of-sample median.</param>
/// <param name="ProbabilityOfOutOfSampleLoss">Share of splits in which the in-sample best had a negative out-of-sample Sharpe ratio.</param>
/// <param name="MedianLogit">Median of the logit of the in-sample best's out-of-sample relative rank; above zero means it usually stayed above the median.</param>
/// <param name="MeanInSampleSharpe">Mean, across splits, of the in-sample best's in-sample Sharpe ratio.</param>
/// <param name="MeanOutOfSampleSharpe">Mean, across splits, of the same trial's out-of-sample Sharpe ratio.</param>
public sealed record BacktestOverfittingEstimate(
    int Trials,
    int Partitions,
    int ObservationsUsed,
    int ObservationsLeftOut,
    int Splits,
    double Probability,
    double ProbabilityOfOutOfSampleLoss,
    double MedianLogit,
    double MeanInSampleSharpe,
    double MeanOutOfSampleSharpe);

/// <summary>Which returns a run's statistics were measured on.</summary>
public enum StrategyBuilderReturnBasis
{
    /// <summary>The run's own returns.</summary>
    Total,

    /// <summary>The run's returns less those of the same definition with its trade rules off.</summary>
    OverBaseline
}

/// <summary>
/// Sharpe ratio of one run measured on returns between weekday closes, with no risk-free
/// deduction, and what its sampling error depends on. It differs from the headline Sharpe ratio,
/// which counts every calendar day and deducts a risk-free rate.
/// </summary>
/// <param name="Observations">Number of weekday returns.</param>
/// <param name="SharpePerPeriod">Mean return over its sample standard deviation.</param>
/// <param name="AnnualizedSharpe"><paramref name="SharpePerPeriod"/> scaled by the square root of 261 weekday periods.</param>
/// <param name="Skewness">Skewness of the returns; 0 for a symmetric distribution.</param>
/// <param name="Kurtosis">Kurtosis of the returns; 3 for a normal distribution.</param>
/// <param name="ProbabilisticSharpe">
/// Probability that the Sharpe ratio behind this sample is above zero, given its length, skewness
/// and kurtosis. It makes no allowance for other runs having been tried. Null below
/// <see cref="SelectionBiasStatistics.MinimumObservations"/> returns.
/// </param>
/// <param name="Basis">Which returns were measured.</param>
public sealed record StrategyBuilderReturnStatistics(
    int Observations,
    double SharpePerPeriod,
    double AnnualizedSharpe,
    double Skewness,
    double Kurtosis,
    double? ProbabilisticSharpe,
    StrategyBuilderReturnBasis Basis = StrategyBuilderReturnBasis.Total);

/// <summary>Whether a sweep's selection evidence could be worked out.</summary>
public enum StrategyBuilderSelectionStatus
{
    /// <summary>The best run's Sharpe ratio was discounted for the number of runs tried.</summary>
    Computed,

    /// <summary>Only one run was tried, so there was no selection to discount.</summary>
    SingleTrial,

    /// <summary>A requirement was not met; <see cref="StrategyBuilderSelectionEvidence.Reason"/> says which.</summary>
    NotComputable
}

/// <summary>
/// How much of the best run's Sharpe ratio could be the product of choosing it from many, after
/// Bailey and López de Prado's deflated Sharpe ratio. Evidence about this sample only: it does
/// not predict later results and is not an approval to trade.
/// </summary>
/// <param name="Status">Whether the discount could be worked out.</param>
/// <param name="Trials">Runs of this study that produced a result.</param>
/// <param name="PriorTrials">Earlier runs allowed for: those the request declared plus <paramref name="CountedPriorTrials"/>.</param>
/// <param name="SelectedRun">Index into the sweep's runs of the run assessed: the highest objective.</param>
/// <param name="Selected">That run's return statistics.</param>
/// <param name="SharpeVarianceAcrossTrials">Sample variance of the per-period Sharpe ratio across this study's runs.</param>
/// <param name="ExpectedMaximumSharpe">Highest per-period Sharpe ratio expected from that many runs with no edge.</param>
/// <param name="ExpectedMaximumAnnualizedSharpe">The same, scaled to a year of weekday periods.</param>
/// <param name="DeflatedSharpe">Probability that the Sharpe ratio behind the selected run exceeds <paramref name="ExpectedMaximumSharpe"/>.</param>
/// <param name="Reason">Why nothing was computed.</param>
/// <param name="Method">The assumptions the figures rest on.</param>
/// <param name="CountedPriorTrials">
/// The part of <paramref name="PriorTrials"/> taken from the record of distinct variants tried on
/// the saved definition; zero when the study was not run against one.
/// </param>
/// <param name="EarlierCountUnreadable">
/// True when the study was run against a saved definition whose record of earlier variants could
/// not be read. <paramref name="CountedPriorTrials"/> is then zero because the count is unknown,
/// and every figure here allows for fewer runs than were made.
/// </param>
public sealed record StrategyBuilderSelectionEvidence(
    StrategyBuilderSelectionStatus Status,
    int Trials,
    int PriorTrials = 0,
    int? SelectedRun = null,
    StrategyBuilderReturnStatistics? Selected = null,
    double? SharpeVarianceAcrossTrials = null,
    double? ExpectedMaximumSharpe = null,
    double? ExpectedMaximumAnnualizedSharpe = null,
    double? DeflatedSharpe = null,
    string? Reason = null,
    IReadOnlyList<string>? Method = null,
    int CountedPriorTrials = 0,
    bool EarlierCountUnreadable = false);

/// <summary>
/// How often choosing the best run on one half of the window picks a run that does no better
/// than the median on the other half, after Bailey, Borwein, López de Prado and Zhu's probability
/// of backtest overfitting. It complements <see cref="StrategyBuilderSelectionEvidence"/>: it uses
/// the runs' actual returns rather than assuming the runs are independent. Evidence about this
/// sample only: it does not predict later results and is not an approval to trade.
/// </summary>
/// <param name="Status">Whether the estimate could be worked out; <c>SingleTrial</c> when fewer than two runs had returns.</param>
/// <param name="Trials">Runs whose returns were compared.</param>
/// <param name="RunsLeftOut">Runs that produced a result but whose returns could not be compared, because they had none or covered other days or another basis.</param>
/// <param name="Basis">Which returns were compared.</param>
/// <param name="Partitions">Contiguous blocks the weekday returns were cut into.</param>
/// <param name="Splits">Splits of the blocks into two halves that were evaluated.</param>
/// <param name="Observations">Weekday returns inside the blocks.</param>
/// <param name="ObservationsLeftOut">Earliest weekday returns left out so the blocks are the same size.</param>
/// <param name="ProbabilityOfOverfitting">Share of splits in which the run chosen on one half ranked at or below the median on the other.</param>
/// <param name="ProbabilityOfOutOfSampleLoss">Share of splits in which the chosen run's Sharpe ratio on the other half was negative.</param>
/// <param name="MedianLogit">Median logit of the chosen run's relative rank on the other half; above zero means usually above the median.</param>
/// <param name="MeanInSampleAnnualizedSharpe">Average annualized Sharpe ratio of the chosen run on the half it was chosen on.</param>
/// <param name="MeanOutOfSampleAnnualizedSharpe">Average annualized Sharpe ratio of the same run on the other half.</param>
/// <param name="Reason">Why nothing was computed.</param>
/// <param name="Method">The assumptions the figures rest on.</param>
public sealed record StrategyBuilderOverfittingEvidence(
    StrategyBuilderSelectionStatus Status,
    int Trials,
    int RunsLeftOut = 0,
    StrategyBuilderReturnBasis? Basis = null,
    int? Partitions = null,
    int? Splits = null,
    int? Observations = null,
    int? ObservationsLeftOut = null,
    double? ProbabilityOfOverfitting = null,
    double? ProbabilityOfOutOfSampleLoss = null,
    double? MedianLogit = null,
    double? MeanInSampleAnnualizedSharpe = null,
    double? MeanOutOfSampleAnnualizedSharpe = null,
    string? Reason = null,
    IReadOnlyList<string>? Method = null);

/// <summary>A run one grid step from the best run along one parameter, the others unchanged.</summary>
/// <param name="Parameter">The parameter that differs.</param>
/// <param name="Value">Its value in the neighbouring run.</param>
/// <param name="Run">Index into the sweep's runs.</param>
/// <param name="Objective">The neighbour's objective; null when it could not be scored.</param>
public sealed record StrategyBuilderNeighbour(string Parameter, double Value, int Run, double? Objective);

/// <summary>Whether the best run's result survives a one-step change to each parameter.</summary>
/// <param name="Neighbours">Every run one grid step from the best.</param>
/// <param name="WorstNeighbourObjective">Lowest objective among the scored neighbours.</param>
/// <param name="WorstRetention">
/// <paramref name="WorstNeighbourObjective"/> as a fraction of the best objective; null unless the
/// best objective is positive.
/// </param>
/// <param name="UnscoredNeighbours">Neighbours that produced no objective.</param>
public sealed record StrategyBuilderParameterStability(
    IReadOnlyList<StrategyBuilderNeighbour> Neighbours,
    double? WorstNeighbourObjective = null,
    double? WorstRetention = null,
    int UnscoredNeighbours = 0);

/// <summary>Runs one definition across every combination of the listed parameter values.</summary>
/// <param name="Backtest">The run to vary: definition, window and costs.</param>
/// <param name="Parameters">Parameters to vary and the values to try for each.</param>
/// <param name="Objective">What to rank by.</param>
/// <param name="PriorTrials">
/// Runs already tried on the same data before this study, which the selection evidence adds to
/// this study's own. A sweep run against a saved definition adds the variants counted for it, so
/// declare here only what that count cannot know: work elsewhere or before the definition was saved.
/// </param>
public sealed record StrategyBuilderSweepRequest(
    StrategyBuilderBacktestRequest? Backtest,
    IReadOnlyList<StrategyBuilderParameterRange>? Parameters,
    StrategyBuilderObjective Objective = StrategyBuilderObjective.RuleContribution,
    int PriorTrials = 0);

/// <summary>Result of a parameter sweep.</summary>
/// <param name="Validation">Findings about the definition as posted.</param>
/// <param name="Objective">What the runs were ranked by.</param>
/// <param name="Runs">One entry per combination, in grid order.</param>
/// <param name="BestRun">Index into <paramref name="Runs"/> of the highest objective.</param>
/// <param name="Warnings">Things to know when reading the result.</param>
/// <param name="Error">Why the study could not run.</param>
/// <param name="Selection">How far choosing the best of many runs could explain its Sharpe ratio; null when the study did not run.</param>
/// <param name="Stability">How the runs next to the best one scored; null when no parameter had a neighbouring value.</param>
/// <param name="Overfitting">How often the run chosen on one half of the window fell to the median or below on the other; null when the study did not run.</param>
public sealed record StrategyBuilderSweepResponse(
    StrategyBuilderValidation Validation,
    StrategyBuilderObjective Objective = StrategyBuilderObjective.RuleContribution,
    IReadOnlyList<StrategyBuilderResearchRun>? Runs = null,
    int? BestRun = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null,
    StrategyBuilderSelectionEvidence? Selection = null,
    StrategyBuilderParameterStability? Stability = null,
    StrategyBuilderOverfittingEvidence? Overfitting = null)
{
    /// <summary>
    /// The retained experiment this sweep was kept as, when it was run against a saved definition
    /// and kept; absent otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExperimentId { get; init; }
    /// <summary>How far other saved definitions already used these instruments and days; null for an uncounted sweep or when none is on record.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StrategyBuilderWindowUse? WindowUse { get; init; }
}

/// <summary>
/// Chooses parameters on one period and judges them on the next, repeatedly, so a setting is
/// scored on data it was not chosen on.
/// </summary>
/// <param name="Backtest">The run to study; its window is the whole span walked.</param>
/// <param name="Parameters">Parameters to choose among in each training period.</param>
/// <param name="TrainingDays">Calendar days of each training period.</param>
/// <param name="TestDays">Calendar days of each test period.</param>
/// <param name="StepDays">Calendar days between windows; 0 means the test length.</param>
/// <param name="AnchoredTraining">When true, every training period starts at the window's start.</param>
/// <param name="Objective">What training selects on and testing reports.</param>
/// <param name="WarmupDays">
/// Calendar days of earlier history replayed to the rules before every training and test period,
/// so rolling series can signal from the first day. Null uses <paramref name="TrainingDays"/>;
/// 0 starts every period cold.
/// </param>
/// <param name="EmbargoDays">Calendar days left unused between each training period and its test period.</param>
public sealed record StrategyBuilderWalkForwardRequest(
    StrategyBuilderBacktestRequest? Backtest,
    IReadOnlyList<StrategyBuilderParameterRange>? Parameters,
    int TrainingDays,
    int TestDays,
    int StepDays = 0,
    bool AnchoredTraining = false,
    StrategyBuilderObjective Objective = StrategyBuilderObjective.RuleContribution,
    int? WarmupDays = null,
    int EmbargoDays = 0)
{
    /// <summary>The warm-up actually applied: <see cref="WarmupDays"/>, or <see cref="TrainingDays"/>.</summary>
    public int EffectiveWarmupDays => WarmupDays ?? TrainingDays;
}

/// <summary>One train-then-test step.</summary>
/// <param name="Index">Position in the walk.</param>
/// <param name="TrainFrom">First training day.</param>
/// <param name="TrainTo">Last training day.</param>
/// <param name="TestFrom">First test day.</param>
/// <param name="TestTo">Last test day.</param>
/// <param name="SelectedParameters">The combination that scored best in training.</param>
/// <param name="TrainObjective">Its training score.</param>
/// <param name="Test">The same combination run on the test period.</param>
/// <param name="TrainRunsFailed">Training runs that produced no result.</param>
/// <param name="Error">Why the window has no test result.</param>
public sealed record StrategyBuilderWalkForwardWindow(
    int Index,
    DateOnly TrainFrom,
    DateOnly TrainTo,
    DateOnly TestFrom,
    DateOnly TestTo,
    IReadOnlyDictionary<string, double>? SelectedParameters = null,
    double? TrainObjective = null,
    StrategyBuilderResearchRun? Test = null,
    int TrainRunsFailed = 0,
    string? Error = null);

/// <summary>Result of a walk-forward study.</summary>
/// <param name="Validation">Findings about the definition as posted.</param>
/// <param name="Objective">What training selected on.</param>
/// <param name="Windows">Each step, in order.</param>
/// <param name="OutOfSampleNetPnl">Sum of the test periods' net results.</param>
/// <param name="OutOfSampleRuleContribution">Sum of the test periods' rule contributions.</param>
/// <param name="OutOfSampleClosedTrades">Trades closed across the test periods.</param>
/// <param name="OutOfSampleWinRate">Share of those that gained.</param>
/// <param name="MeanTrainObjective">Average training score of the selected combinations.</param>
/// <param name="MeanTestObjective">Average test score of the same combinations.</param>
/// <param name="Warnings">Things to know when reading the result.</param>
/// <param name="Error">Why the study could not run.</param>
public sealed record StrategyBuilderWalkForwardResponse(
    StrategyBuilderValidation Validation,
    StrategyBuilderObjective Objective = StrategyBuilderObjective.RuleContribution,
    IReadOnlyList<StrategyBuilderWalkForwardWindow>? Windows = null,
    decimal? OutOfSampleNetPnl = null,
    decimal? OutOfSampleRuleContribution = null,
    int OutOfSampleClosedTrades = 0,
    double? OutOfSampleWinRate = null,
    double? MeanTrainObjective = null,
    double? MeanTestObjective = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null)
{
    /// <summary>Absent for earlier studies and unsuccessful requests.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrategyBuilderWalkForwardDiagnostics? Diagnostics { get; init; }
}

/// <summary>Reruns one backtest at several slippage levels.</summary>
/// <param name="Backtest">The run to stress.</param>
/// <param name="SlippageBasisPoints">Levels to try; a default ladder is used when omitted.</param>
public sealed record StrategyBuilderCostSensitivityRequest(
    StrategyBuilderBacktestRequest? Backtest,
    IReadOnlyList<decimal>? SlippageBasisPoints = null);

/// <summary>One slippage level.</summary>
/// <param name="SlippageBasisPoints">Slippage charged on every fill.</param>
/// <param name="Run">The result at that level.</param>
public sealed record StrategyBuilderCostRun(decimal SlippageBasisPoints, StrategyBuilderResearchRun Run);

/// <summary>How a result changes as trading gets more expensive.</summary>
/// <param name="Validation">Findings about the definition as posted.</param>
/// <param name="Runs">One entry per level, cheapest first.</param>
/// <param name="BreakevenSlippageBasisPoints">
/// Slippage at which the rules stop adding anything (or, without trade rules, at which the run
/// stops making money), interpolated between tested levels; null when no tested level crosses zero.
/// </param>
/// <param name="Warnings">Things to know when reading the result.</param>
/// <param name="Error">Why the study could not run.</param>
public sealed record StrategyBuilderCostSensitivityResponse(
    StrategyBuilderValidation Validation,
    IReadOnlyList<StrategyBuilderCostRun>? Runs = null,
    decimal? BreakevenSlippageBasisPoints = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null);
