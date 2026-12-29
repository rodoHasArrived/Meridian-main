namespace Meridian.Contracts.Workstation;

/// <summary>Tokens shared by clients that read a research comparison.</summary>
public static class StrategyRunResearchComparisonTokens
{
    public const string StatusCompared = "compared";

    /// <summary>The run is itself a backtest; there is no deployment to compare.</summary>
    public const string StatusNotDeployed = "not-a-deployed-run";

    /// <summary>No backtest was found in the run's parent chain and none was named.</summary>
    public const string StatusNoResearchRun = "no-research-run";

    public const string StatusObservedUnavailable = "observed-result-unavailable";
    public const string StatusResearchUnavailable = "research-result-unavailable";

    public const string ReadingWithin = "within-range";
    public const string ReadingAbove = "above-range";
    public const string ReadingBelow = "below-range";

    /// <summary>Figures are shown, but too little was observed to read them against the range.</summary>
    public const string ReadingSmallSample = "small-sample";

    /// <summary>Reported for context. No range is applied.</summary>
    public const string ReadingNotJudged = "not-judged";

    public const string ReadingUnavailable = "unavailable";
}

/// <summary>
/// How a paper or live run behaved beside the backtest it descends from, per weekday of each
/// result's own window. Each measure is an arithmetic comparison of retained figures. A reading
/// outside its range is an observation to investigate; it does not establish a cause, and it is
/// not a judgement that the strategy has deteriorated.
/// </summary>
public sealed record StrategyRunResearchComparisonDto(
    string RunId,
    string RunMode,
    string? ResearchRunId,
    string Status,
    string Summary,
    StrategyRunBehaviourWindowDto? Observed,
    StrategyRunBehaviourWindowDto? Research,
    string? ObservedStrategyArtifactId,
    string? ResearchStrategyArtifactId,
    bool? SameStrategyVersion,
    IReadOnlyList<StrategyRunBehaviourMeasureDto> Measures,
    IReadOnlyList<string> Notes,
    string Method);

/// <summary>The span one retained result covers.</summary>
/// <param name="Weekdays">Monday to Friday dates from <paramref name="From"/> to <paramref name="To"/> inclusive.</param>
/// <param name="FillCount">Fills in that span; null when the result does not retain them.</param>
/// <param name="TradedNotional">Sum of |quantity| × fill price; null when not retained.</param>
public sealed record StrategyRunBehaviourWindowDto(
    DateOnly From,
    DateOnly To,
    int Weekdays,
    decimal InitialCapital,
    int? FillCount,
    decimal? TradedNotional);

/// <param name="Unit">"per-day", "fraction-of-capital-per-day", "currency", "bps" or "fraction".</param>
/// <param name="Ratio">Observed divided by research; null when either is missing or research is zero.</param>
/// <param name="LowerBound">Lowest observed value read as within range; null when no lower bound applies.</param>
/// <param name="UpperBound">Highest observed value read as within range; null when no upper bound applies.</param>
public sealed record StrategyRunBehaviourMeasureDto(
    string Code,
    string Label,
    string Unit,
    decimal? Research,
    decimal? Observed,
    decimal? Ratio,
    decimal? LowerBound,
    decimal? UpperBound,
    string Reading,
    string Detail);
