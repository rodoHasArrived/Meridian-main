using System.Text.Json.Serialization;
using Meridian.Contracts.FundStructure;

namespace Meridian.Contracts.Reconciliation;

/// <summary>Whether one line of a statement check agreed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StatementTieOutRowResult>))]
public enum StatementTieOutRowResult
{
    Matches,
    Differs,
    NotCompared
}

/// <summary>One compared line. A null amount is not known; it is never a zero.</summary>
public sealed record StatementTieOutRowDto(
    string Id,
    string Name,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Recorded,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Stated,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Difference,
    StatementTieOutRowResult Result,
    string Reason);

/// <summary>A date with an accepted statement, and whether a separate balance exists to check it against.</summary>
public sealed record StatementTieOutDateDto(DateOnly Date, bool HasSeparateBalance);

/// <summary>The last check that was recorded for the account.</summary>
public sealed record StatementTieOutRecordDto(
    DateOnly StatementDate, StatementTieOutStatus Status, DateTimeOffset RecordedAtUtc, string RecordedBy);

/// <summary>
/// One account compared with its accepted statement for one date. Reading it changes nothing; recording it
/// keeps each difference as an open break.
/// </summary>
public sealed record StatementTieOutDto(
    Guid FundAccountId,
    string AccountName,
    string Currency,
    DateOnly? StatementDate,
    StatementTieOutStatus Status,
    string Summary,
    IReadOnlyList<StatementTieOutRowDto> Rows,
    IReadOnlyList<string> Notes,
    IReadOnlyList<StatementTieOutDateDto> StatementDates,
    StatementTieOutRecordDto? LastRecorded,
    bool CanRecord = false);

public sealed record StatementTieOutCommand(DateOnly StatementDate);
