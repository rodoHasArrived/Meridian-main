namespace Meridian.Contracts.Workstation;

/// <summary>One set of hypothetical conditions. Units are those of <see cref="HoldingsScenarioRequest"/>.</summary>
public sealed record HoldingsConditionDto(
    string Name,
    decimal PriceChangePercent = 0m,
    decimal VolatilityChangePoints = 0m,
    decimal RateChangeBasisPoints = 0m,
    int DaysLater = 0,
    IReadOnlyList<HoldingsScenarioSymbolMoveDto>? SymbolMoves = null);

/// <summary>A set of trades to try together at today's marks. It is never sent, staged or reserved.</summary>
public sealed record HoldingsChoiceDto(string Name, IReadOnlyList<HoldingsScenarioTradeDto> Trades);

/// <summary>Asks how several sets of trades would each do under the same conditions, from one starting point.</summary>
/// <param name="Conditions">One to eight.</param>
/// <param name="Choices">None to five. Doing nothing is always shown.</param>
/// <param name="RecordId">A kept scenario whose holdings and prices to start from; null for today's.</param>
public sealed record HoldingsChoicesRequest(
    IReadOnlyList<HoldingsConditionDto> Conditions,
    IReadOnlyList<HoldingsChoiceDto> Choices,
    decimal OptionRatePercent = 4m,
    decimal OptionDividendYieldPercent = 0m,
    string? RecordId = null);

/// <summary>
/// One column of the comparison. Lists follow the order of the conditions and are null, never zero,
/// when the choice could not be measured.
/// </summary>
/// <param name="CashChange">Cash its trades would bring in, or use when negative, at today's marks before costs.</param>
/// <param name="CashAfter">The book's cash after that; below zero is money that would have to be borrowed.</param>
/// <param name="Changes">Change in value under each condition, in the book's currency.</param>
/// <param name="OfPortfolio">The same as a fraction of portfolio value; null when that is unknown or not positive.</param>
/// <param name="WorstCondition">Index of the condition with the largest loss; null when no condition loses.</param>
/// <param name="Unavailable">Why it could not be measured.</param>
public sealed record HoldingsChoiceResultDto(
    string Name,
    IReadOnlyList<HoldingsScenarioTradeDto> Trades,
    decimal? CashChange,
    decimal? CashAfter,
    IReadOnlyList<decimal>? Changes,
    IReadOnlyList<decimal>? OfPortfolio,
    int? WorstCondition,
    string? Unavailable);

public sealed record HoldingsLeftOutDto(string Symbol, string Reason);

/// <summary>
/// Hypothetical outcomes of several choices side by side. It ranks nothing and recommends nothing.
/// </summary>
/// <param name="Status">A <see cref="HoldingsScenarioTokens"/> status token.</param>
/// <param name="StartedFrom">When the holdings and prices were read.</param>
/// <param name="Cash">The book's cash at that time; null when it is not known.</param>
/// <param name="DoingNothing">The holdings as they are; null when nothing could be repriced.</param>
/// <param name="LeftOut">Holdings the figures say nothing about.</param>
public sealed record HoldingsChoicesDto(
    string Status,
    string Summary,
    string ModelVersion,
    DateTimeOffset StartedFrom,
    string? RecordId,
    string? Currency,
    decimal? PortfolioValue,
    decimal? Cash,
    DateTimeOffset? PricesFrom,
    DateTimeOffset? PricesTo,
    decimal? CoveredGrossShare,
    HoldingsChoicesRequest Assumptions,
    HoldingsChoiceResultDto? DoingNothing,
    IReadOnlyList<HoldingsChoiceResultDto> Choices,
    IReadOnlyList<HoldingsLeftOutDto> LeftOut,
    IReadOnlyList<string> Checks,
    IReadOnlyList<string> Methodology,
    IReadOnlyList<string> Limitations,
    string? InputDigest);
