namespace Meridian.Contracts.Workstation;

/// <summary>Asks the host to replay a period on the current holdings and keep the result.</summary>
/// <param name="Name">What the operator calls it, at most 80 characters.</param>
/// <param name="Note">Why it was kept, at most 500 characters.</param>
public sealed record HoldingsReplayKeepRequest(HoldingsPeriodReplayRequest Replay, string Name, string? Note = null);

/// <summary>
/// A replay kept with the holdings, prices, reference facts and closes of the period it replayed. It is
/// never rewritten: replaying the same period later makes another record.
/// </summary>
/// <param name="Source">A <see cref="HoldingsScenarioRecordTokens"/> source token.</param>
/// <param name="Result">The result as produced when it was kept.</param>
/// <param name="ContentDigest">SHA-256 of the record. It shows damage or an edit; it is not a signature.</param>
public sealed record HoldingsReplayRecordDto(
    string RecordId,
    string Name,
    string? Note,
    DateTimeOffset KeptAt,
    string KeptBy,
    string Source,
    HoldingsPeriodReplayDto Result,
    string ContentDigest);

/// <param name="From">First close replayed.</param>
/// <param name="To">Last close replayed.</param>
/// <param name="EndChange">Change in value of the holdings at the time, by the end of the period.</param>
/// <param name="WorstChange">The furthest they would have fallen below their value; zero when they never did.</param>
/// <param name="LeftOut">Holdings that could not be replayed.</param>
public sealed record HoldingsReplayRecordSummaryDto(
    string RecordId,
    string Name,
    string? Note,
    DateTimeOffset KeptAt,
    string KeptBy,
    string Source,
    HoldingsPeriodReplayRequest Assumptions,
    DateOnly? From,
    DateOnly? To,
    string? Currency,
    decimal? EndChange,
    decimal? WorstChange,
    int LeftOut);

/// <param name="Records">Newest first.</param>
/// <param name="Unreadable">Files that could not be read, and so are not listed.</param>
/// <param name="NotShown">Older records that exist and are not listed.</param>
public sealed record HoldingsReplayRecordListDto(IReadOnlyList<HoldingsReplayRecordSummaryDto> Records, int Unreadable, int NotShown);

/// <summary>
/// The kept period carried through the kept holdings and through today's, over the same closes and with
/// today's model, and why the change by the end differs. Hypothetical at both times.
/// </summary>
/// <param name="From">First close of the period. A stretch that was searched for is not searched for again.</param>
/// <param name="Reproduced">Whether today's model returns the kept figures from the kept inputs.</param>
/// <param name="ReproductionNote">What differs when it does not.</param>
/// <param name="CurrencyThen">Currency of the kept figures; null when it is not known.</param>
/// <param name="Currency">Currency of today's figures. When the two differ there is no difference to show.</param>
/// <param name="Then">Figures on the kept holdings; null when nothing could be replayed.</param>
/// <param name="Now">Figures on today's holdings; null when nothing could be replayed.</param>
/// <param name="Difference">Parts of the difference in the change by the end; null when either side is missing.</param>
/// <param name="Rows">Each symbol's change by the end at both times.</param>
public sealed record HoldingsReplaySinceDto(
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
    HoldingsPeriodReplayRequest Assumptions,
    DateOnly From,
    DateOnly To,
    HoldingsReplayMeasureDto? Then,
    HoldingsReplayMeasureDto? Now,
    HoldingsScenarioDifferenceDto? Difference,
    IReadOnlyList<HoldingsScenarioSinceRowDto> Rows,
    IReadOnlyList<string> Checks,
    IReadOnlyList<string> Methodology);
