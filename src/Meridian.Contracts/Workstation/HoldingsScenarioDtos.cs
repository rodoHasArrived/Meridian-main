namespace Meridian.Contracts.Workstation;

/// <summary>Tokens shared by clients that read a holdings scenario.</summary>
public static class HoldingsScenarioTokens
{
    /// <summary>Every holding is in the figures.</summary>
    public const string StatusEvaluated = "evaluated";

    /// <summary>Some holdings are left out; the figures say nothing about them.</summary>
    public const string StatusPartial = "partial";

    /// <summary>Nothing could be evaluated.</summary>
    public const string StatusUnavailable = "unavailable";

    /// <summary>Changes in proportion to its price.</summary>
    public const string KindShare = "share";

    /// <summary>Repriced as an option on its underlying.</summary>
    public const string KindOption = "option";

    public const string BreachReached = "reached";

    /// <summary>The loss is reached by the other changes alone, before prices move.</summary>
    public const string BreachAlready = "already-reached";

    /// <summary>No price move in the range searched reaches the loss.</summary>
    public const string BreachNotReached = "not-reached";
}

/// <summary>A price change for one symbol and the options on it, in place of the general one.</summary>
/// <param name="PriceChangePercent">-40 is a 40% fall.</param>
public sealed record HoldingsScenarioSymbolMoveDto(string Symbol, decimal PriceChangePercent);

/// <summary>A trade to try at today's mark. It is never sent, staged or reserved.</summary>
/// <param name="Quantity">Signed quantity: positive buys, negative sells. Contracts, for an option.</param>
public sealed record HoldingsScenarioTradeDto(string Symbol, decimal Quantity);

/// <summary>
/// Asks what today's holdings would be worth if conditions changed. Every value is an assumption
/// the caller chose, not an observation or a forecast.
/// </summary>
/// <param name="PriceChangePercent">Price change of every share, fund, coin and option underlying. -25 is a 25% fall.</param>
/// <param name="SymbolMoves">Symbols that move by a different amount.</param>
/// <param name="VolatilityChangePoints">Added to each option's implied volatility: 15 takes 30% to 45%.</param>
/// <param name="RateChangeBasisPoints">Added to the interest rate used for options.</param>
/// <param name="DaysLater">Calendar days that pass before the change, which options lose value over.</param>
/// <param name="OptionRatePercent">Interest rate assumed for options now, continuously compounded.</param>
/// <param name="OptionDividendYieldPercent">Yearly dividend yield assumed for every option's underlying.</param>
/// <param name="LossLimitPercent">A loss, as a percentage of portfolio value, to find the price move for. Null skips the search.</param>
/// <param name="Trades">Trades to try on top of the holdings, at most 20.</param>
public sealed record HoldingsScenarioRequest(
    decimal PriceChangePercent = -20m,
    IReadOnlyList<HoldingsScenarioSymbolMoveDto>? SymbolMoves = null,
    decimal VolatilityChangePoints = 0m,
    decimal RateChangeBasisPoints = 0m,
    int DaysLater = 0,
    decimal OptionRatePercent = 4m,
    decimal OptionDividendYieldPercent = 0m,
    decimal? LossLimitPercent = null,
    IReadOnlyList<HoldingsScenarioTradeDto>? Trades = null);

/// <summary>
/// Change in value under the scenario, in the book's currency; a loss is negative. Each effect moves
/// one factor alone from today's values. They do not add up when factors compound, so
/// <paramref name="Interaction"/> states the rest instead of spreading it over them.
/// </summary>
/// <param name="OfPortfolio">Change as a fraction of portfolio value; null when that is unknown or not positive.</param>
/// <param name="StraightLineChange">
/// What the price moves alone would do if every option kept today's sensitivity. The gap to
/// <paramref name="PriceEffect"/> is what a delta-only estimate misses.
/// </param>
public sealed record HoldingsScenarioMeasureDto(
    decimal Change,
    decimal? OfPortfolio,
    decimal PriceEffect,
    decimal VolatilityEffect,
    decimal RateEffect,
    decimal TimeEffect,
    decimal Interaction,
    decimal StraightLineChange);

/// <summary>One holding, or a symbol a trade adds.</summary>
/// <param name="MarketValue">Signed value now, at the mark the portfolio page shows; null when it has none.</param>
/// <param name="Kind">A <see cref="HoldingsScenarioTokens"/> kind token; null when left out.</param>
/// <param name="Underlying">Symbol whose price drives it.</param>
/// <param name="UnderlyingPrice">That symbol's price now.</param>
/// <param name="ImpliedVolatility">Annual volatility, as a fraction, at which the model returns the option's mark.</param>
/// <param name="ScenarioVolatility">Volatility used under the scenario.</param>
/// <param name="Expires">Option expiry.</param>
/// <param name="Change">Change in value under the scenario.</param>
/// <param name="ProposedQuantity">Quantity after the trades; null when none were tried.</param>
/// <param name="ProposedChange">Change in value under the scenario after the trades.</param>
/// <param name="Excluded">Why it is not in the figures; null when it is.</param>
public sealed record HoldingsScenarioHoldingDto(
    string Symbol,
    decimal Quantity,
    decimal? MarketValue,
    string? Kind,
    string? Underlying,
    decimal? UnderlyingPrice,
    decimal? PriceChangePercent,
    decimal? ImpliedVolatility,
    decimal? ScenarioVolatility,
    DateOnly? Expires,
    decimal? Change,
    decimal? ProposedQuantity,
    decimal? ProposedChange,
    string? Excluded);

/// <param name="ProposedChange">The same cell after the trades; null when none were tried.</param>
public sealed record HoldingsScenarioCellDto(decimal Change, decimal? ProposedChange);

/// <summary>
/// Change in value over even price moves and volatility changes, with the scenario's rate change and
/// days held. Every symbol moves by the row's amount; symbol-specific moves are not used.
/// </summary>
/// <param name="Cells">Indexed by price change, then volatility change.</param>
public sealed record HoldingsScenarioGridDto(
    IReadOnlyList<decimal> PriceChangePercents,
    IReadOnlyList<decimal> VolatilityChangePoints,
    IReadOnlyList<IReadOnlyList<HoldingsScenarioCellDto>> Cells);

/// <param name="Status">A <see cref="HoldingsScenarioTokens"/> breach token.</param>
public sealed record HoldingsScenarioBreachDto(string Status, decimal? PriceChangePercent);

/// <summary>
/// The price move nearest zero, the same for every symbol, at which the loss is reached. The
/// scenario's volatility, rate and days are held.
/// </summary>
/// <param name="LossAmount">The loss searched for, in the book's currency.</param>
/// <param name="SearchedFromPercent">Largest fall searched.</param>
/// <param name="SearchedToPercent">Largest rise searched.</param>
/// <param name="ProposedFalling">The same after the trades; null when none were tried.</param>
public sealed record HoldingsScenarioLossLimitDto(
    decimal LossPercent,
    decimal LossAmount,
    decimal SearchedFromPercent,
    decimal SearchedToPercent,
    HoldingsScenarioBreachDto Falling,
    HoldingsScenarioBreachDto Rising,
    HoldingsScenarioBreachDto? ProposedFalling,
    HoldingsScenarioBreachDto? ProposedRising);

/// <summary>
/// Hypothetical change in value of today's holdings. Not a balance, a forecast, a margin figure or an
/// input to any order or risk control.
/// </summary>
/// <param name="Assumptions">The request as evaluated.</param>
/// <param name="PricesFrom">Oldest observation time among the marks used; null when any mark carries none.</param>
/// <param name="PricesTo">Newest observation time among them.</param>
/// <param name="CoveredGrossShare">Gross value of the holdings in the figures over all gross value; null when any holding has no value.</param>
/// <param name="Proposed">Figures after the trades; null when none were tried or one could not be included.</param>
/// <param name="ProposalUnavailable">Why the trades could not be compared.</param>
/// <param name="LossLimitUnavailable">Why the loss was not searched for; null when it was, or was not asked for.</param>
/// <param name="Checks">Things to verify before relying on the figures.</param>
/// <param name="Methodology">How the figures were calculated.</param>
/// <param name="InputDigest">SHA-256 of the holdings, marks and assumptions used.</param>
public sealed record HoldingsScenarioDto(
    string Status,
    string Summary,
    string ModelVersion,
    DateTimeOffset AsOf,
    string? Currency,
    decimal? PortfolioValue,
    HoldingsScenarioRequest Assumptions,
    DateTimeOffset? PricesFrom,
    DateTimeOffset? PricesTo,
    decimal? CoveredGrossShare,
    HoldingsScenarioMeasureDto? Current,
    HoldingsScenarioMeasureDto? Proposed,
    string? ProposalUnavailable,
    IReadOnlyList<HoldingsScenarioHoldingDto> Holdings,
    HoldingsScenarioGridDto? Grid,
    HoldingsScenarioLossLimitDto? LossLimit,
    string? LossLimitUnavailable,
    IReadOnlyList<string> Checks,
    IReadOnlyList<string> Methodology,
    IReadOnlyList<string> Limitations,
    string? InputDigest);
