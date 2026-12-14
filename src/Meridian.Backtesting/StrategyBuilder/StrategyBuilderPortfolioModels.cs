namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Calendar span a period study splits a run into.</summary>
public enum StrategyBuilderPeriodLength
{
    /// <summary>Calendar months.</summary>
    Month,

    /// <summary>Calendar quarters.</summary>
    Quarter,

    /// <summary>Calendar years.</summary>
    Year
}

/// <summary>Splits one backtest's result by calendar period, to show when it was earned.</summary>
/// <param name="Backtest">The run to split.</param>
/// <param name="Period">Length of each period.</param>
public sealed record StrategyBuilderPeriodRequest(
    StrategyBuilderBacktestRequest? Backtest,
    StrategyBuilderPeriodLength Period = StrategyBuilderPeriodLength.Year);

/// <summary>What one calendar period of a run contributed.</summary>
/// <param name="Label">The period, such as 2021, 2021-Q3 or 2021-07.</param>
/// <param name="From">First day of the run inside the period.</param>
/// <param name="To">Last day of the run inside the period.</param>
/// <param name="IsPartial">True when no instrument had bars for more than a week of the calendar period at either end (four days for a month).</param>
/// <param name="StartEquity">Portfolio value at the previous period's last close; the starting cash for the first period.</param>
/// <param name="EndEquity">Portfolio value at the period's last close.</param>
/// <param name="NetPnl"><paramref name="EndEquity"/> less <paramref name="StartEquity"/>.</param>
/// <param name="Return"><paramref name="NetPnl"/> as a fraction of <paramref name="StartEquity"/>; null when that is not positive.</param>
/// <param name="BaselineNetPnl">The same change for the rules-off baseline; null when no baseline was run.</param>
/// <param name="RuleContribution"><paramref name="NetPnl"/> less <paramref name="BaselineNetPnl"/>; null when no baseline was run.</param>
/// <param name="MaxDrawdownPercent">Largest fall from a high inside the period, as a fraction of that high. The period's opening value counts as its first high.</param>
/// <param name="ClosedTrades">Trades whose last closing order filled inside the period.</param>
/// <param name="Wins">Those that beat not having traded.</param>
/// <param name="ClosedTradePnl">Sum of those trades' gain or loss against not having traded.</param>
public sealed record StrategyBuilderPeriodResult(
    string Label,
    DateOnly From,
    DateOnly To,
    bool IsPartial,
    decimal StartEquity,
    decimal EndEquity,
    decimal NetPnl,
    double? Return,
    decimal? BaselineNetPnl,
    decimal? RuleContribution,
    double MaxDrawdownPercent,
    int ClosedTrades,
    int Wins,
    decimal ClosedTradePnl);

/// <summary>Which figure a period study adds up and ranks periods by.</summary>
public enum StrategyBuilderPeriodMeasure
{
    /// <summary>Net result less the rules-off baseline: what the trade rules added.</summary>
    RuleContribution,

    /// <summary>Net result, used when the definition has no trade rules to switch off.</summary>
    NetPnl
}

/// <summary>How evenly a run's result is spread across its periods.</summary>
/// <param name="Measure">The figure each period is judged by.</param>
/// <param name="Total">Sum of the measure across every period: the run's whole result.</param>
/// <param name="PositivePeriods">Periods in which the measure was above zero.</param>
/// <param name="BestPeriod">Index of the period with the highest measure.</param>
/// <param name="WorstPeriod">Index of the period with the lowest measure.</param>
/// <param name="TotalWithoutBest"><paramref name="Total"/> less the best period's measure.</param>
/// <param name="BestShareOfGains">The best period's measure as a fraction of the sum over the periods that gained; null when none gained.</param>
public sealed record StrategyBuilderPeriodConcentration(
    StrategyBuilderPeriodMeasure Measure,
    decimal Total,
    int PositivePeriods,
    int BestPeriod,
    int WorstPeriod,
    decimal TotalWithoutBest,
    double? BestShareOfGains);

/// <summary>Result of a period study.</summary>
/// <param name="Validation">Findings about the definition as posted.</param>
/// <param name="Period">Length of each period.</param>
/// <param name="Periods">Each period, in date order.</param>
/// <param name="Concentration">How the result is spread across the periods; null when the study did not run.</param>
/// <param name="Warnings">Things to know when reading the result.</param>
/// <param name="Error">Why the study could not run.</param>
public sealed record StrategyBuilderPeriodResponse(
    StrategyBuilderValidation Validation,
    StrategyBuilderPeriodLength Period = StrategyBuilderPeriodLength.Year,
    IReadOnlyList<StrategyBuilderPeriodResult>? Periods = null,
    StrategyBuilderPeriodConcentration? Concentration = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null);

/// <summary>One strategy in a combination study, with the capital given to it.</summary>
/// <param name="Label">Name shown for the sleeve; the definition's name when omitted. Labels must differ.</param>
/// <param name="Backtest">The run for this sleeve. Its starting cash is the capital the sleeve is given.</param>
public sealed record StrategyBuilderSleeve(string? Label, StrategyBuilderBacktestRequest? Backtest);

/// <summary>
/// Runs several definitions side by side, each on its own capital over the same window, and
/// reports what holding them together would have looked like.
/// </summary>
/// <param name="Sleeves">The strategies to combine.</param>
public sealed record StrategyBuilderCombinationRequest(IReadOnlyList<StrategyBuilderSleeve>? Sleeves);

/// <summary>One sleeve's part in the combination.</summary>
/// <param name="Label">Name of the sleeve.</param>
/// <param name="Capital">Starting cash given to the sleeve.</param>
/// <param name="CapitalShare"><paramref name="Capital"/> as a fraction of all sleeves' starting cash.</param>
/// <param name="Symbols">Symbols the sleeve's definition names.</param>
/// <param name="Summary">Headline result of the sleeve run on its own; null when it did not run.</param>
/// <param name="PnlShare">
/// The sleeve's net result as a fraction of the combination's. Null unless the combination gained
/// and no sleeve lost: a share of a total that gains and losses partly cancel is not a share.
/// </param>
/// <param name="AnnualizedVolatility">Standard deviation of the sleeve's weekday returns, scaled to a year of weekday periods.</param>
/// <param name="ReturnStatistics">Sharpe ratio of the sleeve's weekday returns with its sampling inputs.</param>
/// <param name="RiskShare">
/// Fraction of the variance of the combination's weekday returns that this sleeve accounts for:
/// the covariance of its contribution with the combined return, over the combined variance. The
/// shares add to one. A negative share means the sleeve moved against the rest.
/// </param>
/// <param name="MaxDrawdownAmount">Largest fall in the sleeve's value from a high, in money.</param>
/// <param name="CarriedDays">Days on which the sleeve had no value of its own and its previous one was used.</param>
/// <param name="Error">Why the sleeve did not run.</param>
public sealed record StrategyBuilderSleeveResult(
    string Label,
    decimal Capital,
    double CapitalShare,
    IReadOnlyList<string> Symbols,
    StrategyBuilderBacktestSummary? Summary = null,
    double? PnlShare = null,
    double? AnnualizedVolatility = null,
    StrategyBuilderReturnStatistics? ReturnStatistics = null,
    double? RiskShare = null,
    decimal? MaxDrawdownAmount = null,
    int CarriedDays = 0,
    string? Error = null);

/// <summary>The sleeves held together.</summary>
/// <param name="InitialCapital">Sum of the sleeves' starting cash.</param>
/// <param name="FinalEquity">Sum of the sleeves' final values.</param>
/// <param name="NetPnl"><paramref name="FinalEquity"/> less <paramref name="InitialCapital"/>.</param>
/// <param name="TotalReturn"><paramref name="NetPnl"/> as a fraction of <paramref name="InitialCapital"/>.</param>
/// <param name="MaxDrawdownAmount">Largest fall in the combined value from a high, in money.</param>
/// <param name="MaxDrawdownPercent">Largest fall from a high as a fraction of that high.</param>
/// <param name="AnnualizedVolatility">Standard deviation of the combined weekday returns, scaled to a year of weekday periods.</param>
/// <param name="ReturnStatistics">Sharpe ratio of the combined weekday returns with its sampling inputs.</param>
/// <param name="WeightedSleeveVolatility">The sleeves' annualized volatilities, each weighted by the average share of the combined value the sleeve made up over the days measured: roughly what the combination's would be if they always moved together.</param>
/// <param name="DiversificationRatio"><paramref name="WeightedSleeveVolatility"/> over <paramref name="AnnualizedVolatility"/>. One means holding them together removed no risk; higher means it removed more.</param>
/// <param name="SumOfSleeveDrawdowns">Sum of each sleeve's own largest fall, in money: the combined fall had every sleeve's worst stretch coincided.</param>
/// <param name="DrawdownOverlap"><paramref name="MaxDrawdownAmount"/> over <paramref name="SumOfSleeveDrawdowns"/>. One means the sleeves' worst stretches coincided.</param>
public sealed record StrategyBuilderCombinedResult(
    decimal InitialCapital,
    decimal FinalEquity,
    decimal NetPnl,
    decimal TotalReturn,
    decimal MaxDrawdownAmount,
    double MaxDrawdownPercent,
    double? AnnualizedVolatility,
    StrategyBuilderReturnStatistics? ReturnStatistics,
    double? WeightedSleeveVolatility,
    double? DiversificationRatio,
    decimal SumOfSleeveDrawdowns,
    double? DrawdownOverlap);

/// <summary>How two sleeves' weekday returns moved together.</summary>
/// <param name="First">Index of one sleeve.</param>
/// <param name="Second">Index of the other.</param>
/// <param name="Correlation">Correlation of their weekday returns, from -1 to 1; null when either does not vary.</param>
/// <param name="Observations">Weekday returns it was measured on.</param>
public sealed record StrategyBuilderSleeveCorrelation(int First, int Second, double? Correlation, int Observations);

/// <summary>Combined value at one day's close.</summary>
/// <param name="Date">The day.</param>
/// <param name="Equity">Sum of the sleeves' values.</param>
/// <param name="Sleeves">Each sleeve's value, in sleeve order.</param>
public sealed record StrategyBuilderCombinedEquityPoint(DateOnly Date, decimal Equity, IReadOnlyList<decimal> Sleeves);

/// <summary>A symbol more than one sleeve names.</summary>
/// <param name="Symbol">The symbol.</param>
/// <param name="Sleeves">Labels of the sleeves that name it.</param>
/// <param name="OffsettingDays">Days on which one sleeve bought it while another sold it.</param>
/// <param name="OffsettingShares">Shares bought by one sleeve and sold by another on the same day, summed over those days.</param>
/// <param name="OffsettingNotional">Those shares valued at the day's average fill price across the sleeves.</param>
public sealed record StrategyBuilderSharedInstrument(
    string Symbol,
    IReadOnlyList<string> Sleeves,
    int OffsettingDays = 0,
    long OffsettingShares = 0,
    decimal OffsettingNotional = 0m);

/// <summary>
/// Result of a combination study. It describes the past of sleeves that never shared cash or
/// netted orders; it is not a forecast, an allocation instruction or an authority to trade.
/// </summary>
/// <param name="Validation">Whether every sleeve's definition is runnable and whether the Security Master was consulted. A sleeve that did not run carries its first finding in its error.</param>
/// <param name="Sleeves">Each sleeve, in request order.</param>
/// <param name="Combined">The sleeves held together; null when the study did not run.</param>
/// <param name="Correlations">Every pair of sleeves.</param>
/// <param name="Equity">Combined value per day.</param>
/// <param name="SharedInstruments">Symbols more than one sleeve names, and how often the sleeves traded them against each other.</param>
/// <param name="Method">The assumptions the figures rest on.</param>
/// <param name="Warnings">Things to know when reading the result.</param>
/// <param name="Error">Why the study could not run.</param>
public sealed record StrategyBuilderCombinationResponse(
    StrategyBuilderValidation Validation,
    IReadOnlyList<StrategyBuilderSleeveResult>? Sleeves = null,
    StrategyBuilderCombinedResult? Combined = null,
    IReadOnlyList<StrategyBuilderSleeveCorrelation>? Correlations = null,
    IReadOnlyList<StrategyBuilderCombinedEquityPoint>? Equity = null,
    IReadOnlyList<StrategyBuilderSharedInstrument>? SharedInstruments = null,
    IReadOnlyList<string>? Method = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null);
