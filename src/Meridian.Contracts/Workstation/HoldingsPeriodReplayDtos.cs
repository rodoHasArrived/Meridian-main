namespace Meridian.Contracts.Workstation;

/// <summary>Tokens shared by clients that read a period replay.</summary>
public static class HoldingsPeriodReplayTokens
{
    /// <summary>Every holding is in the figures.</summary>
    public const string StatusReplayed = "replayed";

    /// <summary>Some holdings are left out; the figures say nothing about them.</summary>
    public const string StatusPartial = "partial";

    /// <summary>Nothing could be replayed.</summary>
    public const string StatusUnavailable = "unavailable";

    /// <summary>Left out because it cannot be repriced today, whatever the period.</summary>
    public const string LeftOutPricing = "pricing";

    /// <summary>Left out because stored closes do not cover the period. A stand-in may include it.</summary>
    public const string LeftOutHistory = "history";
}

/// <summary>Another symbol whose past moves are used for one that has none stored.</summary>
/// <param name="Symbol">A share, fund, coin or option underlying. Options on it follow the stand-in too.</param>
/// <param name="MovesLike">Symbol whose stored closes are read.</param>
public sealed record HoldingsReplayStandInDto(string Symbol, string MovesLike);

/// <summary>A trade to try at today's mark. It is never sent, staged or reserved.</summary>
/// <param name="Quantity">Signed quantity: positive buys, negative sells. Contracts, for an option.</param>
public sealed record HoldingsReplayTradeDto(string Symbol, decimal Quantity);

/// <summary>
/// Asks what today's holdings would do if a past period's price moves happened again from here.
/// Give either both dates, or a length to find the stretch that would have cost the most.
/// </summary>
/// <param name="From">The moves start from the last close on or before this date.</param>
/// <param name="To">The moves end on the last close on or before this date.</param>
/// <param name="StretchSessions">Length, in sessions, of the stretch to look for in place of dates.</param>
/// <param name="SearchSessions">How many recent sessions to look through.</param>
/// <param name="PriceBasis">Which stored closes to accept; a <see cref="HoldingsLossStudyTokens"/> basis token.</param>
/// <param name="BarSource">Source to read where a symbol has bars from more than one.</param>
/// <param name="VolatilityChangePoints">Added to each option's implied volatility throughout the period. It is chosen, not read from history.</param>
/// <param name="OptionRatePercent">Interest rate assumed for options, continuously compounded.</param>
/// <param name="OptionDividendYieldPercent">Yearly dividend yield assumed for every option's underlying.</param>
/// <param name="StandIns">Symbols to read in place of others, at most 20.</param>
/// <param name="Trades">Trades to try on top of the holdings, at most 20.</param>
public sealed record HoldingsPeriodReplayRequest(
    DateOnly? From = null,
    DateOnly? To = null,
    int? StretchSessions = null,
    int SearchSessions = 1000,
    string PriceBasis = HoldingsLossStudyTokens.BasisAdjusted,
    string? BarSource = null,
    decimal VolatilityChangePoints = 0m,
    decimal OptionRatePercent = 4m,
    decimal OptionDividendYieldPercent = 0m,
    IReadOnlyList<HoldingsReplayStandInDto>? StandIns = null,
    IReadOnlyList<HoldingsReplayTradeDto>? Trades = null);

/// <summary>Change in value over the period, in the book's currency; a loss is negative.</summary>
/// <param name="EndChange">Change from the start to the period's last close.</param>
/// <param name="EndOfPortfolio">That change as a fraction of portfolio value; null when that is unknown or not positive.</param>
/// <param name="WorstChange">Lowest point below the starting value; zero when it never fell below it.</param>
/// <param name="WorstDate">Close it was reached on; null when it never fell below the starting value.</param>
/// <param name="LargestFall">Largest fall from an earlier high point to a later low one, as a positive amount.</param>
/// <param name="FallFrom">Close of that high point.</param>
/// <param name="FallTo">Close of that low point.</param>
/// <param name="RecoveredOn">First close after the worst one back at or above the starting value; null when there was none in the period.</param>
public sealed record HoldingsReplayMeasureDto(
    decimal EndChange,
    decimal? EndOfPortfolio,
    decimal WorstChange,
    decimal? WorstOfPortfolio,
    DateOnly? WorstDate,
    decimal LargestFall,
    DateOnly? FallFrom,
    DateOnly? FallTo,
    DateOnly? RecoveredOn);

/// <summary>The same period's move as another stored source has it.</summary>
/// <param name="Return">Move from the first to the last close, as a fraction; null when it lacks one of the two.</param>
public sealed record HoldingsReplaySourceMoveDto(string Source, string PriceBasis, double? Return);

/// <summary>One holding, or a symbol a trade adds.</summary>
/// <param name="MarketValue">Signed value now, at the mark the portfolio page shows; null when it has none.</param>
/// <param name="Kind">A <see cref="HoldingsScenarioTokens"/> kind token; null when it could not be priced.</param>
/// <param name="Underlying">Symbol whose price drives it today.</param>
/// <param name="StandIn">Symbol whose past moves were used in its place; null when its own were.</param>
/// <param name="Source">Source of the closes read.</param>
/// <param name="PriceBasis">Basis they declare; <c>Unknown</c> when the source declared none.</param>
/// <param name="PeriodReturn">Move of the closes read, first to last, as a fraction.</param>
/// <param name="ReturnAtWorst">The same up to the day the holdings were worst.</param>
/// <param name="Change">Change in its value by the end.</param>
/// <param name="ChangeAtWorst">Change in its value on the day the holdings were worst. These add up to the worst change.</param>
/// <param name="ExpiresOn">Option expiry, when the contract would run out before the period ends.</param>
/// <param name="ProposedQuantity">Quantity after the trades; null when none were tried.</param>
/// <param name="ProposedChange">Change in its value by the end, after the trades.</param>
/// <param name="SourceMoves">Every usable source's move, when more than one stores it.</param>
/// <param name="Excluded">Why it is not in the figures; null when it is.</param>
/// <param name="LeftOut">A <see cref="HoldingsPeriodReplayTokens"/> token saying which kind of reason that is.</param>
public sealed record HoldingsReplayHoldingDto(
    string Symbol,
    decimal Quantity,
    decimal? MarketValue,
    string? Kind,
    string? Underlying,
    string? StandIn,
    string? Source,
    string? PriceBasis,
    IReadOnlyList<string> StoredSources,
    double? PeriodReturn,
    double? ReturnAtWorst,
    decimal? Change,
    decimal? ChangeAtWorst,
    DateOnly? ExpiresOn,
    decimal? ProposedQuantity,
    decimal? ProposedChange,
    IReadOnlyList<HoldingsReplaySourceMoveDto> SourceMoves,
    string? Excluded,
    string? LeftOut);

/// <summary>Change in value since the first close, for charting.</summary>
public sealed record HoldingsReplayPointDto(DateOnly Date, decimal Change, decimal? ProposedChange);

/// <summary>One stretch of the searched history, replayed from its first close to its last.</summary>
/// <param name="ProposedChange">The same stretch after the trades; null when none were tried.</param>
/// <param name="MainSymbol">Holding behind most of the loss.</param>
public sealed record HoldingsReplayStretchDto(
    DateOnly From,
    DateOnly To,
    decimal Change,
    decimal? OfPortfolio,
    decimal? ProposedChange,
    string? MainSymbol,
    decimal? MainChange);

/// <summary>What was looked through for the stretches that would have cost the most.</summary>
/// <param name="From">First close looked at.</param>
/// <param name="To">Last close looked at.</param>
/// <param name="Compared">Stretches compared.</param>
/// <param name="Worst">The most costly that do not overlap, worst first. Empty when none lost money.</param>
/// <param name="WorstAfterTrades">The most costly stretch once the trades are included, which may be a different one.</param>
public sealed record HoldingsReplaySearchDto(
    int StretchSessions,
    DateOnly From,
    DateOnly To,
    int Compared,
    IReadOnlyList<HoldingsReplayStretchDto> Worst,
    HoldingsReplayStretchDto? WorstAfterTrades);

/// <summary>
/// Today's holdings carried through a past period's price moves. Hypothetical: not what the account
/// earned then, not a forecast, and not an input to any order or risk control.
/// </summary>
/// <param name="Assumptions">The request as replayed.</param>
/// <param name="From">First close of the period replayed; null when none was.</param>
/// <param name="To">Last close.</param>
/// <param name="Sessions">Moves replayed.</param>
/// <param name="SkippedSessions">Dates left off the path because a holding had no close. The figures at each date shown are not affected.</param>
/// <param name="CoveredGrossShare">Gross value of the holdings in the figures over all gross value; null when any holding has no value.</param>
/// <param name="Proposed">Figures after the trades; null when none were tried or one could not be included.</param>
/// <param name="ProposalUnavailable">Why the trades could not be compared.</param>
/// <param name="Search">Set when a stretch was looked for.</param>
/// <param name="Checks">Things to verify before relying on the figures.</param>
/// <param name="InputDigest">SHA-256 of the holdings, marks, closes and assumptions used.</param>
public sealed record HoldingsPeriodReplayDto(
    string Status,
    string Summary,
    string ModelVersion,
    DateTimeOffset AsOf,
    string? Currency,
    decimal? PortfolioValue,
    HoldingsPeriodReplayRequest Assumptions,
    DateOnly? From,
    DateOnly? To,
    int Sessions,
    int SkippedSessions,
    decimal? CoveredGrossShare,
    HoldingsReplayMeasureDto? Current,
    HoldingsReplayMeasureDto? Proposed,
    string? ProposalUnavailable,
    IReadOnlyList<HoldingsReplayPointDto> Path,
    IReadOnlyList<HoldingsReplayHoldingDto> Holdings,
    HoldingsReplaySearchDto? Search,
    IReadOnlyList<string> Checks,
    IReadOnlyList<string> Methodology,
    IReadOnlyList<string> Limitations,
    string? InputDigest);
