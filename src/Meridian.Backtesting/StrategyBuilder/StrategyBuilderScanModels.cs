using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>One assignment of symbols to a definition's instrument aliases.</summary>
/// <param name="Symbols">Symbol for each alias the definition declares.</param>
/// <param name="Label">Name shown for the candidate; the symbols joined when omitted.</param>
public sealed record StrategyBuilderScanCandidate(IReadOnlyDictionary<string, string> Symbols, string? Label = null);

/// <summary>
/// The instruments a scan tries a definition on. Explicit candidates win; otherwise candidates
/// are generated from a symbol list: every symbol for a one-instrument definition, every
/// unordered pair for a two-instrument one.
/// </summary>
/// <param name="Candidates">Explicit assignments.</param>
/// <param name="Symbols">Symbols to generate candidates from.</param>
/// <param name="AllStoredSymbols">Generate from every symbol with stored daily bars in the window.</param>
public sealed record StrategyBuilderScanUniverse(
    IReadOnlyList<StrategyBuilderScanCandidate>? Candidates = null,
    IReadOnlyList<string>? Symbols = null,
    bool AllStoredSymbols = false);

/// <summary>Backtests one definition on each candidate and ranks the candidates.</summary>
/// <param name="Backtest">Definition (used as a template), window and costs.</param>
/// <param name="Universe">What to try it on.</param>
/// <param name="Objective">What to rank by.</param>
public sealed record StrategyBuilderUniverseScanRequest(
    StrategyBuilderBacktestRequest? Backtest,
    StrategyBuilderScanUniverse? Universe,
    StrategyBuilderObjective Objective = StrategyBuilderObjective.RuleContribution);

/// <summary>One candidate's backtest.</summary>
/// <param name="Label">Candidate name.</param>
/// <param name="Symbols">Symbol per alias.</param>
/// <param name="Run">Result scored by the objective, or the reason it did not run.</param>
/// <param name="Coverage">Share of trading days the least-covered instrument printed a bar.</param>
/// <param name="DataWarnings">Data-quality warnings the run raised.</param>
public sealed record StrategyBuilderUniverseScanRow(
    string Label,
    IReadOnlyDictionary<string, string> Symbols,
    StrategyBuilderResearchRun Run,
    double? Coverage = null,
    int DataWarnings = 0,
    IReadOnlyList<StrategyBuilderEconomicInputEvidence>? EconomicInputs = null);

/// <summary>Result of a universe scan.</summary>
/// <param name="Validation">Findings about the definition as posted.</param>
/// <param name="Objective">What the rows are ranked by.</param>
/// <param name="Rows">Candidates, best first; those that did not run last.</param>
/// <param name="Warnings">Things to know when reading the result.</param>
/// <param name="Error">Why the scan could not run.</param>
public sealed record StrategyBuilderUniverseScanResponse(
    StrategyBuilderValidation Validation,
    StrategyBuilderObjective Objective = StrategyBuilderObjective.RuleContribution,
    IReadOnlyList<StrategyBuilderUniverseScanRow>? Rows = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null);

/// <summary>Where a rule stands on the latest day.</summary>
public enum StrategyBuilderSignalState
{
    /// <summary>The entry condition held and nothing blocked it.</summary>
    Entered,

    /// <summary>The entry condition held but a filter or limit turned it away.</summary>
    Blocked,

    /// <summary>A trade the rule opened earlier is still on.</summary>
    InTrade,

    /// <summary>No entry signal on the latest day.</summary>
    Quiet
}

/// <summary>Asks which candidates a definition is signalling on as of a date.</summary>
/// <param name="Definition">Definition, used as a template.</param>
/// <param name="Universe">What to evaluate it on.</param>
/// <param name="AsOf">Date to evaluate at; today when omitted.</param>
/// <param name="LookbackDays">Calendar days of history replayed before that date so rolling series are warm.</param>
public sealed record StrategyBuilderSignalScanRequest(
    StrategyDefinition? Definition,
    StrategyBuilderScanUniverse? Universe,
    DateOnly? AsOf = null,
    int LookbackDays = 250);

/// <summary>One rule's state for a candidate.</summary>
/// <param name="Rule">Rule name.</param>
/// <param name="State">Where it stands on the candidate's latest day.</param>
/// <param name="Reason">Why a signal was blocked.</param>
/// <param name="LastSignalDate">Most recent day in the lookback the entry condition held, traded or not.</param>
public sealed record StrategyBuilderRuleSignal(
    string Rule,
    StrategyBuilderSignalState State,
    string? Reason = null,
    DateOnly? LastSignalDate = null);

/// <summary>One candidate's standing.</summary>
/// <param name="Label">Candidate name.</param>
/// <param name="Symbols">Symbol per alias.</param>
/// <param name="LastBarDate">Latest trading day evaluated; earlier than the scan date when data stops short.</param>
/// <param name="Series">Each series' value on that day.</param>
/// <param name="Rules">Each rule's state on that day.</param>
/// <param name="Error">Why the candidate could not be evaluated.</param>
public sealed record StrategyBuilderSignalScanRow(
    string Label,
    IReadOnlyDictionary<string, string> Symbols,
    DateOnly? LastBarDate = null,
    IReadOnlyDictionary<string, double?>? Series = null,
    IReadOnlyList<StrategyBuilderRuleSignal>? Rules = null,
    string? Error = null,
    IReadOnlyList<StrategyBuilderEconomicInputEvidence>? EconomicInputs = null);

/// <summary>Result of a signal scan.</summary>
/// <param name="Validation">Findings about the definition as posted.</param>
/// <param name="AsOf">Date evaluated at.</param>
/// <param name="Rows">Candidates: signalling first, then blocked, in a trade, quiet, and failed.</param>
/// <param name="Warnings">Things to know when reading the result.</param>
/// <param name="Error">Why the scan could not run.</param>
public sealed record StrategyBuilderSignalScanResponse(
    StrategyBuilderValidation Validation,
    DateOnly? AsOf = null,
    IReadOnlyList<StrategyBuilderSignalScanRow>? Rows = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null);

/// <summary>Two symbols to compare.</summary>
/// <param name="A">First symbol, available to the spread expression as <c>A</c>.</param>
/// <param name="B">Second symbol, available as <c>B</c>.</param>
public sealed record StrategyBuilderPair(string A, string B);

/// <summary>Asks how pairs of instruments have moved against each other.</summary>
/// <param name="From">First day.</param>
/// <param name="To">Last day.</param>
/// <param name="Pairs">Explicit pairs.</param>
/// <param name="Symbols">Symbols to form every unordered pair from, when no pairs are listed.</param>
/// <param name="Window">Trading days each statistic looks back over, ending on the last day.</param>
/// <param name="SpreadExpression">The spread, written with instruments <c>A</c> and <c>B</c>.</param>
/// <param name="RequireFreshPrices">Count only days both instruments traded.</param>
public sealed record StrategyBuilderPairStatisticsRequest(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<StrategyBuilderPair>? Pairs = null,
    IReadOnlyList<string>? Symbols = null,
    int Window = 250,
    string SpreadExpression = "log(A.close / B.close)",
    bool RequireFreshPrices = true);

/// <summary>How one pair has behaved over the window ending on its last day.</summary>
/// <param name="A">First symbol.</param>
/// <param name="B">Second symbol.</param>
/// <param name="LastDate">Latest trading day evaluated.</param>
/// <param name="Observations">Days in the window on which the spread had a value.</param>
/// <param name="BothTradedShare">Share of the window's days on which both printed volume.</param>
/// <param name="Spread">Latest spread.</param>
/// <param name="SpreadMean">Its mean over the window.</param>
/// <param name="SpreadStdev">Its standard deviation over the window.</param>
/// <param name="SpreadZ">Latest spread in standard deviations from the mean.</param>
/// <param name="HalfLifeDays">Mean-reversion half-life in trading days; null when it is not mean-reverting.</param>
/// <param name="ReturnCorrelation">Correlation of the two instruments' daily returns.</param>
/// <param name="MedianDollarVolumeA">Median daily dollar volume of the first.</param>
/// <param name="MedianDollarVolumeB">Median daily dollar volume of the second.</param>
/// <param name="Error">Why the pair could not be evaluated.</param>
public sealed record StrategyBuilderPairStatisticsRow(
    string A,
    string B,
    DateOnly? LastDate = null,
    int Observations = 0,
    double? BothTradedShare = null,
    double? Spread = null,
    double? SpreadMean = null,
    double? SpreadStdev = null,
    double? SpreadZ = null,
    double? HalfLifeDays = null,
    double? ReturnCorrelation = null,
    double? MedianDollarVolumeA = null,
    double? MedianDollarVolumeB = null,
    string? Error = null);

/// <summary>Result of a pair statistics request.</summary>
/// <param name="Rows">Pairs, fastest mean reversion first; pairs without a half-life after those.</param>
/// <param name="Warnings">Things to know when reading the result.</param>
/// <param name="Error">Why the request could not run.</param>
public sealed record StrategyBuilderPairStatisticsResponse(
    IReadOnlyList<StrategyBuilderPairStatisticsRow>? Rows = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null);
