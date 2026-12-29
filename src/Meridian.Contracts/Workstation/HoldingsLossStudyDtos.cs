namespace Meridian.Contracts.Workstation;

/// <summary>Tokens shared by clients that read a holdings loss study.</summary>
public static class HoldingsLossStudyTokens
{
    /// <summary>Every holding is in the figures.</summary>
    public const string StatusStudied = "studied";

    /// <summary>Some holdings are left out; the figures say nothing about them.</summary>
    public const string StatusPartial = "partial";

    /// <summary>No loss figure could be calculated.</summary>
    public const string StatusUnavailable = "unavailable";

    public const string ReadingMeasured = "measured";

    /// <summary>The figure is shown, but rests on too few sessions to rely on.</summary>
    public const string ReadingSmallSample = "small-sample";

    /// <summary>Closes declared adjusted for splits, or for splits and dividends.</summary>
    public const string BasisAdjusted = "adjusted";

    /// <summary>Closes declared as originally traded.</summary>
    public const string BasisAsTraded = "as-traded";

    /// <summary>Closes on whatever single basis is stored, including one the source never declared.</summary>
    public const string BasisAsStored = "as-stored";

    /// <summary>Valued at the live or broker-reported mark the portfolio page shows.</summary>
    public const string ValuedAtMark = "mark";

    /// <summary>No mark was available; valued at the latest stored daily close.</summary>
    public const string ValuedAtStoredClose = "stored-close";
}

/// <summary>A trade to try. It is never sent, staged or reserved.</summary>
/// <param name="Symbol">Symbol, held or not.</param>
/// <param name="Quantity">Signed quantity: positive buys, negative sells.</param>
public sealed record HoldingsLossTradeDto(string Symbol, decimal Quantity);

/// <summary>Asks how today's holdings would have fared over past sessions.</summary>
/// <param name="Sessions">Daily moves to replay, 20 to 1,000.</param>
/// <param name="Confidence">Confidence of the loss figures: 0.90, 0.95, 0.975 or 0.99.</param>
/// <param name="PriceBasis">Which stored closes to accept; a <see cref="HoldingsLossStudyTokens"/> basis token.</param>
/// <param name="BarSource">Source to read where a holding has bars from more than one. A holding stored by one source always reads that one.</param>
/// <param name="Trades">Trades to try on top of the holdings, at most 20.</param>
public sealed record HoldingsLossStudyRequest(
    int Sessions = 250,
    decimal Confidence = 0.95m,
    string PriceBasis = HoldingsLossStudyTokens.BasisAdjusted,
    string? BarSource = null,
    IReadOnlyList<HoldingsLossTradeDto>? Trades = null);

/// <summary>Loss figures for one set of holdings, in the book's currency. Losses are positive.</summary>
/// <param name="ValueAtRisk">Loss reached or exceeded on the worst sessions at the chosen confidence. Negative means even that session made money.</param>
/// <param name="ExpectedShortfall">Average loss across those worst sessions.</param>
/// <param name="ExpectedShortfallOfPortfolio">That average as a fraction of portfolio value; null when the value is unknown or not positive.</param>
/// <param name="WorstLoss">Largest one-session loss.</param>
/// <param name="AnnualVolatility">Annualised standard deviation of the daily change in value (252 sessions).</param>
public sealed record HoldingsLossMeasureDto(
    double ValueAtRisk,
    double ExpectedShortfall,
    double? ExpectedShortfallOfPortfolio,
    double WorstLoss,
    DateOnly WorstDate,
    double AnnualVolatility);

/// <summary>One holding, or a symbol a trade adds.</summary>
/// <param name="MarketValue">Signed value now; null when neither a mark nor a recent stored close exists.</param>
/// <param name="ValuedAt">A <see cref="HoldingsLossStudyTokens"/> valuation token.</param>
/// <param name="ValuedOn">Date of the stored close used, when one was.</param>
/// <param name="Source">Source of the bars read.</param>
/// <param name="PriceBasis">Basis the bars declare, for example <c>SplitAdjusted</c>; <c>Unknown</c> when the source declared none.</param>
/// <param name="StoredSources">Every source storing bars for the symbol.</param>
/// <param name="Excluded">Why it is not in the figures; null when it is.</param>
/// <param name="ShortfallContribution">Its part of expected shortfall. Parts add up to the whole; a negative part reduced the loss.</param>
/// <param name="VolatilityContribution">Its part of annual volatility.</param>
/// <param name="ProposedMarketValue">Signed value after the trades; null when none were tried.</param>
/// <param name="ProposedShortfallContribution">Its part of expected shortfall after the trades.</param>
public sealed record HoldingsLossHoldingDto(
    string Symbol,
    decimal Quantity,
    decimal? MarketValue,
    string? ValuedAt,
    DateOnly? ValuedOn,
    string? Source,
    string? PriceBasis,
    IReadOnlyList<string> StoredSources,
    string? Excluded,
    double? ShortfallContribution,
    double? VolatilityContribution,
    decimal? ProposedMarketValue,
    double? ProposedShortfallContribution);

/// <summary>One holding's part in one session.</summary>
/// <param name="Return">The stored close-to-close move, as a fraction.</param>
public sealed record HoldingsLossMoveDto(string Symbol, double Change, double Return);

/// <summary>Today's holdings replayed over one past session.</summary>
/// <param name="ProposedChange">The same session after the trades; null when none were tried.</param>
/// <param name="Moves">Largest movers, largest loss first.</param>
/// <param name="OtherChange">Sum of the holdings not listed.</param>
public sealed record HoldingsLossDayDto(
    DateOnly Date,
    double Change,
    double? ProposedChange,
    IReadOnlyList<HoldingsLossMoveDto> Moves,
    double OtherChange);

/// <summary>One session's change in value, for charting.</summary>
public sealed record HoldingsLossPointDto(DateOnly Date, double Change, double? ProposedChange);

/// <summary>The same holdings and sessions read from one source.</summary>
/// <param name="PriceBases">Bases its bars declare. Sources on different bases differ on dividend days even when both are right.</param>
public sealed record HoldingsLossSourceDto(string Source, IReadOnlyList<string> PriceBases, HoldingsLossMeasureDto Measure);

/// <summary>
/// Whether the figures depend on which provider's bars are read. Only holdings every listed source
/// stores are compared, over the sessions they all have. No source is chosen.
/// </summary>
/// <param name="Symbols">Holdings compared.</param>
/// <param name="LeftOut">Holdings that could not be compared across every source.</param>
/// <param name="WidestDate">Session on which the sources disagree most about the change in value; null when they agree throughout.</param>
/// <param name="WidestSymbol">Holding behind most of that disagreement.</param>
/// <param name="WidestReturns">That holding's stored move under each source, in <paramref name="Sources"/> order.</param>
/// <param name="Unavailable">Why no comparison was made.</param>
public sealed record HoldingsLossSourceComparisonDto(
    IReadOnlyList<HoldingsLossSourceDto> Sources,
    IReadOnlyList<string> Symbols,
    IReadOnlyList<string> LeftOut,
    int Sessions,
    DateOnly? WidestDate,
    double? WidestDifference,
    string? WidestSymbol,
    IReadOnlyList<double> WidestReturns,
    string? Unavailable);

/// <summary>
/// How today's holdings would have fared had past daily moves happened to them now. A description of
/// stored history: not a forecast, not a limit, and not an input to any order or risk control.
/// </summary>
/// <param name="Currency">Book currency; null when the book does not state one.</param>
/// <param name="CoveredGrossShare">Gross value of the holdings in the figures over all gross value; null when any holding has no value.</param>
/// <param name="From">Close the first move starts from.</param>
/// <param name="To">Close the last move ends on.</param>
/// <param name="Sessions">Daily moves replayed.</param>
/// <param name="SkippedSessions">Moves in the window left out because a holding lacked one of the two closes.</param>
/// <param name="TailSessions">Sessions' worth of history the loss figures rest on: sessions × (1 − confidence).</param>
/// <param name="Proposed">Figures after the trades; null when none were tried or one could not be included.</param>
/// <param name="ProposalUnavailable">Why the trades could not be compared.</param>
/// <param name="Checks">Stored moves large enough to verify before relying on the figures.</param>
/// <param name="InputDigest">SHA-256 of the values and moves used, so two studies can be shown to have read the same inputs.</param>
public sealed record HoldingsLossStudyDto(
    string Status,
    string Summary,
    DateTimeOffset AsOf,
    string? Currency,
    decimal? PortfolioValue,
    int RequestedSessions,
    decimal Confidence,
    string PriceBasis,
    double? CoveredGrossShare,
    DateOnly? From,
    DateOnly? To,
    int Sessions,
    int SkippedSessions,
    double TailSessions,
    string? Reading,
    HoldingsLossMeasureDto? Current,
    HoldingsLossMeasureDto? Proposed,
    string? ProposalUnavailable,
    IReadOnlyList<HoldingsLossHoldingDto> Holdings,
    IReadOnlyList<HoldingsLossDayDto> WorstDays,
    IReadOnlyList<HoldingsLossPointDto> Series,
    HoldingsLossSourceComparisonDto? SourceComparison,
    IReadOnlyList<string> Checks,
    IReadOnlyList<string> Limitations,
    string? InputDigest)
{
    /// <summary>Absent in older payloads. The input digest continues to cover only the original inputs.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HoldingsLossDistributionDto? Distribution { get; init; }
}

/// <summary>A finite estimate or the reason it cannot be shown.</summary>
public sealed record HoldingsLossStatisticDto(double? Value, string? Unavailable);

/// <summary>Daily monetary mean and deviation, dimensionless skewness and excess kurtosis.</summary>
public sealed record HoldingsLossShapeDto(
    HoldingsLossStatisticDto MeanLoss,
    HoldingsLossStatisticDto StandardDeviation,
    HoldingsLossStatisticDto Skewness,
    HoldingsLossStatisticDto ExcessKurtosis);

/// <summary>
/// Both sides use the parent study's exact Series, Holdings, PriceBasis, exclusions and InputDigest.
/// Change is proposed minus current, computed before formatting. No tail or notional weights.
/// </summary>
public sealed record HoldingsLossDistributionDto(
    string Method,
    string Convention,
    int Sessions,
    DateOnly From,
    DateOnly To,
    string? Currency,
    double? CoveredGrossShare,
    int SkippedSessions,
    HoldingsLossShapeDto Current,
    HoldingsLossShapeDto? Proposed,
    HoldingsLossShapeDto? Change,
    string? ComparisonUnavailable);
