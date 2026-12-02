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
public sealed record StrategyBuilderResearchRun(
    IReadOnlyDictionary<string, double> Parameters,
    double? Objective = null,
    StrategyBuilderBacktestSummary? Summary = null,
    decimal? RuleContribution = null,
    ComposedTradeStatistics? TradeStatistics = null,
    string? Error = null);

/// <summary>Runs one definition across every combination of the listed parameter values.</summary>
/// <param name="Backtest">The run to vary: definition, window and costs.</param>
/// <param name="Parameters">Parameters to vary and the values to try for each.</param>
/// <param name="Objective">What to rank by.</param>
public sealed record StrategyBuilderSweepRequest(
    StrategyBuilderBacktestRequest? Backtest,
    IReadOnlyList<StrategyBuilderParameterRange>? Parameters,
    StrategyBuilderObjective Objective = StrategyBuilderObjective.RuleContribution);

/// <summary>Result of a parameter sweep.</summary>
/// <param name="Validation">Findings about the definition as posted.</param>
/// <param name="Objective">What the runs were ranked by.</param>
/// <param name="Runs">One entry per combination, in grid order.</param>
/// <param name="BestRun">Index into <paramref name="Runs"/> of the highest objective.</param>
/// <param name="Warnings">Things to know when reading the result.</param>
/// <param name="Error">Why the study could not run.</param>
public sealed record StrategyBuilderSweepResponse(
    StrategyBuilderValidation Validation,
    StrategyBuilderObjective Objective = StrategyBuilderObjective.RuleContribution,
    IReadOnlyList<StrategyBuilderResearchRun>? Runs = null,
    int? BestRun = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null);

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
public sealed record StrategyBuilderWalkForwardRequest(
    StrategyBuilderBacktestRequest? Backtest,
    IReadOnlyList<StrategyBuilderParameterRange>? Parameters,
    int TrainingDays,
    int TestDays,
    int StepDays = 0,
    bool AnchoredTraining = false,
    StrategyBuilderObjective Objective = StrategyBuilderObjective.RuleContribution);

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
    string? Error = null);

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
