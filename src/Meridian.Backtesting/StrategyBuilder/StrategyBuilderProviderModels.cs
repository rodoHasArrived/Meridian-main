using System.Text.Json.Serialization;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Request to run one backtest once per stored data source and compare the results.</summary>
/// <param name="Backtest">The backtest to repeat. Its own source restriction, if any, is ignored: the study sets one per run.</param>
/// <param name="PriceToleranceBasisPoints">
/// How far two sources' closes for the same instrument and day may differ, as a fraction of their
/// average in basis points, before the day counts as disputed.
/// </param>
/// <param name="Sources">Sources to compare; null compares every source the stored bars of the definition's instruments came from.</param>
public sealed record StrategyBuilderProviderSensitivityRequest(
    StrategyBuilderBacktestRequest? Backtest,
    decimal PriceToleranceBasisPoints = 10m,
    IReadOnlyList<string>? Sources = null);

/// <summary>What became of one source's run.</summary>
public enum StrategyBuilderProviderRunStatus
{
    /// <summary>The backtest ran on this source's bars alone.</summary>
    Ran,

    /// <summary>The source holds no bars for at least one instrument, so no run was made; nothing was substituted.</summary>
    IncompleteCoverage,

    /// <summary>The run was attempted and refused.</summary>
    Failed
}

/// <summary>The backtest as run on one source's bars.</summary>
/// <param name="Source">The source, as recorded on the stored bars.</param>
/// <param name="Status">Whether the run happened.</param>
/// <param name="Coverage">Bars this source holds for each instrument inside the window.</param>
/// <param name="MissingSymbols">Instruments it holds no bars for.</param>
/// <param name="Summary">Headline results; null unless the run happened.</param>
/// <param name="RuleContribution">What the trade rules added over the rules-off baseline on this source; null when no baseline was run.</param>
/// <param name="Entries">Trades the rules opened.</param>
/// <param name="ClosedTrades">Of those, trades that closed.</param>
/// <param name="Error">Why the run was refused, when it was.</param>
public sealed record StrategyBuilderProviderRun(
    string Source,
    StrategyBuilderProviderRunStatus Status,
    IReadOnlyList<StrategyBuilderDataSource> Coverage,
    IReadOnlyList<string> MissingSymbols,
    StrategyBuilderBacktestSummary? Summary = null,
    decimal? RuleContribution = null,
    int? Entries = null,
    int? ClosedTrades = null,
    string? Error = null)
{
    /// <summary>
    /// Portfolio value at each day's close on this source's bars, for overlaying the sources' runs.
    /// At most <see cref="StrategyBuilderResearchService.MaxProviderEquityPoints"/> points: a longer
    /// run is sampled evenly, keeping its first and last day. Null unless the run happened, and on
    /// responses that predate it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StrategyBuilderProviderEquityPoint>? Equity { get; init; }

    /// <summary>Days the run had a closing value for; more than <see cref="Equity"/> holds when it was sampled.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? EquityDays { get; init; }
}

/// <summary>Portfolio value at one day's close in one source's run.</summary>
public sealed record StrategyBuilderProviderEquityPoint(DateOnly Date, decimal Equity);

/// <summary>Both sources' closes for one instrument on the day a trade was entered by one run only.</summary>
/// <param name="Alias">The instrument's alias in the definition.</param>
/// <param name="Symbol">Its symbol.</param>
/// <param name="FirstClose">The first source's close that day; null when it has no bar.</param>
/// <param name="SecondClose">The second source's close that day; null when it has no bar.</param>
/// <param name="DifferenceBasisPoints">How far the closes differ, as a fraction of their average in basis points; null unless both have a bar.</param>
/// <param name="Disputed">True when they differ by more than the study's tolerance.</param>
public sealed record StrategyBuilderProviderDayClose(
    string Alias,
    string Symbol,
    decimal? FirstClose,
    decimal? SecondClose,
    decimal? DifferenceBasisPoints,
    bool Disputed);

/// <summary>How two sources' closes for one instrument compare over the window.</summary>
/// <param name="Alias">The instrument's alias in the definition.</param>
/// <param name="Symbol">Its symbol.</param>
/// <param name="SharedDays">Days both sources have a bar for.</param>
/// <param name="DisputedDays">Of those, days the closes differ by more than the tolerance.</param>
/// <param name="OnlyInFirst">Days only the first source has a bar for.</param>
/// <param name="OnlyInSecond">Days only the second source has a bar for.</param>
/// <param name="LargestDifferenceBasisPoints">The widest difference on a shared day; null when no day is shared.</param>
/// <param name="LargestDifferenceDate">The day it fell on.</param>
/// <param name="FirstClose">The first source's close that day.</param>
/// <param name="SecondClose">The second source's close that day.</param>
public sealed record StrategyBuilderProviderPriceDifference(
    string Alias,
    string Symbol,
    int SharedDays,
    int DisputedDays,
    int OnlyInFirst,
    int OnlyInSecond,
    decimal? LargestDifferenceBasisPoints,
    DateOnly? LargestDifferenceDate,
    decimal? FirstClose,
    decimal? SecondClose);

/// <summary>What the stored bars show on the day one source entered a trade and the other did not.</summary>
public enum StrategyBuilderProviderDifferenceCause
{
    /// <summary>An instrument's closes differ by more than the tolerance on the entry day.</summary>
    PriceDisputedThatDay,

    /// <summary>One source has a bar for an instrument on the entry day and the other does not.</summary>
    BarMissingThatDay,

    /// <summary>
    /// The entry day's closes agree. The difference lies elsewhere: an earlier day (a rolling
    /// series that had already read different prices, or positions and cash already different),
    /// or the entry day's open, high, low or volume, which are not compared.
    /// </summary>
    EarlierDifference
}

/// <summary>A trade one source's run entered and the other's did not.</summary>
/// <param name="Rule">The rule that entered.</param>
/// <param name="EntryDate">The day it decided to.</param>
/// <param name="TakenBy">The source whose run made the trade.</param>
/// <param name="Cause">What the two sources' bars show on that day. It describes the data; it is not proof of why the rule fired.</param>
/// <param name="RelativePnl">The trade's gain or loss against not having traded, where it has one.</param>
public sealed record StrategyBuilderProviderEntryDifference(
    string Rule,
    DateOnly EntryDate,
    string TakenBy,
    StrategyBuilderProviderDifferenceCause Cause,
    decimal? RelativePnl)
{
    /// <summary>
    /// Each instrument's close on <see cref="EntryDate"/> in the pair's first and second source: the
    /// bars behind the divergence. Null on responses that predate it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StrategyBuilderProviderDayClose>? Closes { get; init; }
}

/// <summary>Entry and exit decisions and terminal P&amp;L only. Inspect Impact for path and fill differences.</summary>
public enum StrategyBuilderProviderAgreement
{
    /// <summary>The same trades, entered and exited on the same days for the same reasons, and net P&amp;L equal to the cent.</summary>
    Identical,

    /// <summary>The same trades on the same days, with a different result: the fills or marks differ.</summary>
    SameTradesDifferentResult,

    /// <summary>At least one trade was entered by one run only, or exited on a different day or for a different reason.</summary>
    DifferentTrades
}

/// <summary>Two sources' runs set against each other. Differences are the second less the first.</summary>
/// <param name="First">The first source.</param>
/// <param name="Second">The second source.</param>
/// <param name="Agreement">How far the two runs agree.</param>
/// <param name="SharedEntries">Trades both runs entered: the same rule on the same day.</param>
/// <param name="OnlyInFirst">Trades only the first run entered.</param>
/// <param name="OnlyInSecond">Trades only the second run entered.</param>
/// <param name="ExitDifferences">Shared trades that exited on a different day or for a different reason.</param>
/// <param name="NetPnlDifference">The second run's net P&amp;L less the first's.</param>
/// <param name="TotalReturnDifference">The second run's total return less the first's, as a fraction.</param>
/// <param name="NetPnlSignDiffers">True when one run made money and the other lost it.</param>
/// <param name="RuleContributionSignDiffers">True when the rules added value on one source and cost it on the other; null when either run has no baseline.</param>
/// <param name="Prices">Each instrument's closes compared.</param>
/// <param name="EntryDifferences">Trades one run entered and the other did not, earliest first; truncated to <see cref="StrategyBuilderResearchService.MaxListedEntryDifferences"/>.</param>
public sealed record StrategyBuilderProviderComparison(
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
    IReadOnlyList<StrategyBuilderProviderPriceDifference> Prices,
    IReadOnlyList<StrategyBuilderProviderEntryDifference> EntryDifferences)
{
    /// <summary>Equity and simulated fill evidence. Absent on older comparisons.</summary>
    public StrategyBuilderProviderImpact? Impact { get; init; }
}

/// <summary>Result of a source comparison.</summary>
/// <param name="Validation">Findings about the definition.</param>
/// <param name="PriceToleranceBasisPoints">The tolerance closes were compared at.</param>
/// <param name="AsStored">Headline results of the run on every stored bar, whatever its source: what a backtest with no restriction returns.</param>
/// <param name="Runs">One row per source, by name; null when the study could not run.</param>
/// <param name="Comparisons">Every pair of sources that ran, set against each other.</param>
/// <param name="Warnings">Things that limit how far the comparison can be trusted.</param>
/// <param name="Error">Why the study could not run, when it could not.</param>
/// <param name="StoredSources">Every source the stored bars of the definition's instruments came from, whether or not it was compared.</param>
public sealed record StrategyBuilderProviderSensitivityResponse(
    StrategyBuilderValidation Validation,
    decimal PriceToleranceBasisPoints = 10m,
    StrategyBuilderBacktestSummary? AsStored = null,
    IReadOnlyList<StrategyBuilderProviderRun>? Runs = null,
    IReadOnlyList<StrategyBuilderProviderComparison>? Comparisons = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null,
    IReadOnlyList<string>? StoredSources = null)
{
    /// <summary>Verified sealed dataset shared by the runs. Null for mutable storage.</summary>
    public string? DatasetIdentity { get; init; }
}
