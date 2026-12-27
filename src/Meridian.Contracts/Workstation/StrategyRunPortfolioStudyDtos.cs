namespace Meridian.Contracts.Workstation;

/// <summary>Tokens shared by clients that read a portfolio study of retained runs.</summary>
public static class StrategyRunPortfolioStudyTokens
{
    public const string StatusStudied = "studied";

    /// <summary>At least one chosen run retained no daily values, so nothing was combined.</summary>
    public const string StatusResultUnavailable = "result-unavailable";

    /// <summary>The chosen runs report in different currencies; no amounts were added.</summary>
    public const string StatusMixedCurrency = "mixed-currency";

    /// <summary>The runs' retained dates share fewer than two dates.</summary>
    public const string StatusNoCommonWindow = "no-common-window";

    public const string ReadingMeasured = "measured";

    /// <summary>The figure is shown, but rests on too few shared observations to rely on.</summary>
    public const string ReadingSmallSample = "small-sample";

    public const string ReadingUnavailable = "unavailable";
}

/// <summary>Retained runs to read as one portfolio.</summary>
/// <param name="RunIds">Two to eight distinct run identifiers.</param>
/// <param name="Allocations">
/// Capital to assume for a run in place of the capital it ran with. The run's values are scaled in
/// proportion; nothing is simulated again.
/// </param>
/// <param name="SharedCash">
/// Cash the runs would share, in the runs' currency. When given, the study counts the dates on
/// which the runs together drew more than this.
/// </param>
public sealed record StrategyRunPortfolioStudyRequest(
    IReadOnlyList<string> RunIds,
    IReadOnlyList<StrategyRunPortfolioAllocationDto>? Allocations = null,
    decimal? SharedCash = null);

public sealed record StrategyRunPortfolioAllocationDto(string RunId, decimal Capital);

/// <summary>
/// Several retained runs added together over the dates they share. Every figure is arithmetic over
/// values the runs already retained. It simulates nothing, reserves no cash, creates no order and
/// is not an input to promotion or to any risk control.
/// </summary>
/// <param name="CommonDates">Dates in the shared window on which at least one run has a value.</param>
/// <param name="SymbolOverlapCount">All symbols held by two or more runs on one date; <paramref name="SymbolOverlaps"/> lists the most frequent.</param>
public sealed record StrategyRunPortfolioStudyDto(
    string Status,
    string Summary,
    string? Currency,
    DateOnly? From,
    DateOnly? To,
    int CommonDates,
    IReadOnlyList<StrategyRunPortfolioMemberDto> Runs,
    StrategyRunPortfolioCombinedDto? Combined,
    IReadOnlyList<StrategyRunPortfolioPairDto> Pairs,
    StrategyRunPortfolioCashDto? Cash,
    int SymbolOverlapCount,
    IReadOnlyList<StrategyRunPortfolioSymbolOverlapDto> SymbolOverlaps,
    IReadOnlyList<StrategyRunPortfolioEquityPointDto> Equity,
    IReadOnlyList<string> Notes,
    string Method)
{
    /// <summary>Observed interval changes, when a shared study was possible; absent on older responses.</summary>
    public StrategyRunPortfolioTailDto? EmpiricalTail { get; init; }
}

/// <summary>
/// Empirical fifth percentile of unadjusted combined value changes between adjacent grid dates.
/// Only intervals with every run's own value and common reporting currency at both endpoints
/// and a positive previous total qualify.
/// This is descriptive, not a forecast or a risk control.
/// </summary>
/// <param name="Reading">Unavailable below 20 observations or on a nonfinite result; otherwise small-sample at 20–99 and measured at 100 or more.</param>
/// <param name="FifthPercentile">R1 inverse empirical CDF, as a signed fraction; null when unavailable.</param>
/// <param name="ObservationCount">Valid adjacent intervals.</param>
/// <param name="ExcludedCount">Adjacent grid intervals excluded for missing values or currency evidence, nonpositive prior total, or nonfinite arithmetic.</param>
/// <param name="MinIntervalDays">Shortest valid interval in calendar days, or null when none.</param>
/// <param name="MaxIntervalDays">Longest valid interval in calendar days, or null when none.</param>
public sealed record StrategyRunPortfolioTailDto(
    string Reading,
    double? FifthPercentile,
    int ObservationCount,
    int ExcludedCount,
    int? MinIntervalDays,
    int? MaxIntervalDays)
{
    /// <summary>Otherwise eligible intervals excluded because endpoint currency evidence is missing or differs from the study currency.</summary>
    public int CurrencyExcludedCount { get; init; }
}

/// <summary>One run's part in the study.</summary>
/// <param name="Usable">False when the run retained no daily values; <paramref name="Detail"/> says why.</param>
/// <param name="RetainedCapital">Starting capital the run was retained with.</param>
/// <param name="StudyCapital">Capital assumed in the study: the allocation when one was given, otherwise the retained capital.</param>
/// <param name="Scale">Study capital divided by retained capital; 1 when the run is read as it ran.</param>
/// <param name="OwnDates">Dates in the shared window on which the run itself has a value.</param>
/// <param name="CarriedDates">Dates in the shared window on which the run's previous value was carried.</param>
/// <param name="StartWeight">The run's share of the combined value on the first shared date.</param>
/// <param name="RiskShare">The run's share of the variance of the combined daily return; the shares add up to one.</param>
/// <param name="PeakCashDrawn">Most the run drew from its starting capital on any shared date; null when cash is not read.</param>
public sealed record StrategyRunPortfolioMemberDto(
    string RunId,
    string StrategyId,
    string StrategyName,
    string RunMode,
    string? StrategyArtifactId,
    bool Usable,
    string Detail,
    DateOnly? RetainedFrom,
    DateOnly? RetainedTo,
    decimal? RetainedCapital,
    decimal? StudyCapital,
    decimal? Scale,
    int OwnDates,
    int CarriedDates,
    decimal? StartValue,
    decimal? EndValue,
    decimal? Return,
    decimal? MaxDrawdownAmount,
    decimal? MaxDrawdownFraction,
    double? DailyVolatility,
    decimal? StartWeight,
    double? RiskShare,
    decimal? PeakCashDrawn,
    DateOnly? PeakCashDrawnDate)
{
    /// <summary>The other runs added without this one. Null when nothing was combined, and on older responses.</summary>
    public StrategyRunPortfolioWithoutDto? Without { get; init; }
}

/// <summary>
/// The other runs of the study, added over the same dates. Amounts only: whether the capital of the
/// run left out would have been kept as cash or withdrawn changes a percentage but none of these.
/// </summary>
/// <param name="PeakCashDrawn">Most the other runs drew together on one date; null when cash is not read.</param>
/// <param name="DatesOverSharedCash">Dates the other runs together drew more than the shared cash; null when none was given or cash is not read.</param>
public sealed record StrategyRunPortfolioWithoutDto(
    decimal NetChange,
    decimal MaxDrawdownAmount,
    decimal? PeakCashDrawn,
    int? DatesOverSharedCash);

/// <summary>The runs added together over the shared window.</summary>
/// <param name="SumOfRunMaxDrawdowns">
/// Each run's own largest fall in the window, added. The combined fall cannot exceed it; the gap
/// is how far the runs' falls did not coincide.
/// </param>
public sealed record StrategyRunPortfolioCombinedDto(
    decimal StartValue,
    decimal EndValue,
    decimal NetChange,
    decimal? Return,
    decimal MaxDrawdownAmount,
    decimal MaxDrawdownFraction,
    decimal SumOfRunMaxDrawdowns,
    double? DailyVolatility,
    DateOnly? WorstDate,
    decimal? WorstDateChange);

/// <summary>How two runs' daily returns moved together on the dates both have a value.</summary>
/// <param name="SharedReturns">Returns between successive dates on which both runs have their own value.</param>
/// <param name="DatesBothFell">Of those, the returns on which both runs lost value.</param>
public sealed record StrategyRunPortfolioPairDto(
    string FirstRunId,
    string SecondRunId,
    int SharedReturns,
    double? Correlation,
    int DatesBothFell,
    string Reading);

/// <summary>
/// Cash the runs drew from their starting capital on the same dates. Cash drawn is starting
/// capital less the retained cash balance: it rises with purchases, realised losses and
/// borrowing, and falls with sales and realised gains.
/// </summary>
/// <param name="Reading"><c>measured</c>, or <c>unavailable</c> with the reason in <paramref name="Detail"/>.</param>
/// <param name="PeakCombinedCashDrawn">Most the runs drew together on one date.</param>
/// <param name="SumOfRunPeaks">Each run's own peak added, as if every peak fell on the same date.</param>
/// <param name="DatesOverSharedCash">Dates on which the runs together drew more than the shared cash; null when none was given.</param>
public sealed record StrategyRunPortfolioCashDto(
    string Reading,
    string Detail,
    decimal TotalStudyCapital,
    decimal? PeakCombinedCashDrawn,
    DateOnly? PeakDate,
    decimal? SumOfRunPeaks,
    decimal? SharedCash,
    int? DatesOverSharedCash,
    DateOnly? FirstDateOverSharedCash,
    decimal? LargestShortfall);

/// <summary>A symbol two or more runs held on the same date.</summary>
/// <param name="DatesOpposed">Dates on which one run was long and another short.</param>
public sealed record StrategyRunPortfolioSymbolOverlapDto(
    string Symbol,
    IReadOnlyList<string> RunIds,
    int DatesHeldTogether,
    int DatesOpposed,
    DateOnly FirstDate,
    DateOnly LastDate);

/// <param name="RunValues">Each run's value on the date, in the order of the study's runs.</param>
public sealed record StrategyRunPortfolioEquityPointDto(
    DateOnly Date,
    decimal Combined,
    IReadOnlyList<decimal> RunValues);
