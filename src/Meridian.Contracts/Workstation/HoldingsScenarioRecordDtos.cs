namespace Meridian.Contracts.Workstation;

/// <summary>Tokens shared by clients that read kept holdings scenarios.</summary>
public static class HoldingsScenarioRecordTokens
{
    /// <summary>The holdings were reported by a linked broker.</summary>
    public const string SourceBroker = "broker";

    /// <summary>The holdings were in this host's own simulated book.</summary>
    public const string SourcePaper = "paper";

    /// <summary>Held at both times and repriced at both.</summary>
    public const string RowHeld = "held";

    /// <summary>Held only now.</summary>
    public const string RowOpened = "opened";

    /// <summary>Held only then.</summary>
    public const string RowClosed = "closed";

    /// <summary>Could be repriced at only one of the two times, or at neither.</summary>
    public const string RowCoverage = "coverage";
}

/// <summary>Asks the host to evaluate a scenario on the current holdings and keep it.</summary>
/// <param name="Name">What the operator calls it, at most 80 characters.</param>
/// <param name="Note">Why it was kept, at most 500 characters.</param>
public sealed record HoldingsScenarioKeepRequest(HoldingsScenarioRequest Scenario, string Name, string? Note = null);

/// <summary>
/// A scenario kept with the holdings, prices and reference facts it used. It is never rewritten:
/// evaluating the same assumptions later makes another record.
/// </summary>
/// <param name="Source">A <see cref="HoldingsScenarioRecordTokens"/> source token.</param>
/// <param name="Result">The result as produced when it was kept.</param>
/// <param name="ContentDigest">SHA-256 of the record. It shows damage or an edit; it is not a signature.</param>
public sealed record HoldingsScenarioRecordDto(
    string RecordId,
    string Name,
    string? Note,
    DateTimeOffset KeptAt,
    string KeptBy,
    string Source,
    HoldingsScenarioDto Result,
    string ContentDigest);

/// <param name="Change">Change in value of the holdings at the time, in <paramref name="Currency"/>.</param>
/// <param name="LeftOut">Holdings that could not be repriced.</param>
public sealed record HoldingsScenarioRecordSummaryDto(
    string RecordId,
    string Name,
    string? Note,
    DateTimeOffset KeptAt,
    string KeptBy,
    string Source,
    HoldingsScenarioRequest Assumptions,
    string? Currency,
    decimal? Change,
    decimal? OfPortfolio,
    int LeftOut);

/// <param name="Records">Newest first.</param>
/// <param name="Unreadable">Files that could not be read, and so are not listed.</param>
/// <param name="NotShown">Older records that exist and are not listed.</param>
public sealed record HoldingsScenarioRecordListDto(IReadOnlyList<HoldingsScenarioRecordSummaryDto> Records, int Unreadable, int NotShown);

/// <summary>
/// Why the difference between the two results arose. The four parts add up to the whole difference.
/// </summary>
/// <param name="FromHoldings">The change in quantities, at the sensitivity each holding had then.</param>
/// <param name="FromMarket">The change in prices, option volatility and time left, on the quantities held then.</param>
/// <param name="FromBoth">What appears only because quantities and prices both changed.</param>
/// <param name="FromCoverage">Holdings that could be repriced at only one of the two times.</param>
public sealed record HoldingsScenarioDifferenceDto(decimal Total, decimal FromHoldings, decimal FromMarket, decimal FromBoth, decimal FromCoverage);

/// <summary>One symbol at both times. A change is null when it could not be measured at that time.</summary>
/// <param name="Status">A <see cref="HoldingsScenarioRecordTokens"/> row token.</param>
/// <param name="Reason">Why it could not be repriced; null when it could.</param>
public sealed record HoldingsScenarioSinceRowDto(
    string Symbol,
    string Status,
    decimal QuantityThen,
    decimal QuantityNow,
    decimal? ChangeThen,
    decimal? ChangeNow,
    HoldingsScenarioDifferenceDto? Difference,
    string? Reason);

/// <summary>
/// The kept assumptions applied to the kept holdings and to today's, both with today's model, and
/// why the results differ. Hypothetical at both times.
/// </summary>
/// <param name="Reproduced">Whether today's model returns the kept result from the kept inputs.</param>
/// <param name="ReproductionNote">What differs when it does not.</param>
/// <param name="CurrencyThen">Currency of the kept figures; null when the book did not state it.</param>
/// <param name="Currency">Currency of today's figures. When the two differ there is no difference to show.</param>
/// <param name="Then">Figures on the kept holdings; null when nothing could be repriced.</param>
/// <param name="Now">Figures on today's holdings; null when nothing could be repriced.</param>
/// <param name="Difference">Null when either side is missing.</param>
/// <param name="LossPercent">The loss the kept scenario looked for; null when it looked for none.</param>
/// <param name="FallThen">The fall that reached it on the kept holdings; null when it could not be looked for.</param>
/// <param name="FallNow">The fall that reaches the same percentage of today's portfolio value.</param>
public sealed record HoldingsScenarioSinceDto(
    string RecordId,
    string Name,
    DateTimeOffset KeptAt,
    DateTimeOffset AsOf,
    string Summary,
    string ModelVersion,
    string KeptModelVersion,
    bool Reproduced,
    string? ReproductionNote,
    string? CurrencyThen,
    string? Currency,
    HoldingsScenarioRequest Assumptions,
    HoldingsScenarioMeasureDto? Then,
    HoldingsScenarioMeasureDto? Now,
    HoldingsScenarioDifferenceDto? Difference,
    decimal? LossPercent,
    HoldingsScenarioBreachDto? FallThen,
    HoldingsScenarioBreachDto? FallNow,
    IReadOnlyList<HoldingsScenarioSinceRowDto> Rows,
    IReadOnlyList<string> Checks,
    IReadOnlyList<string> Methodology);
