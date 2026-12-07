using System.Text.Json.Serialization;

namespace Meridian.Contracts.DirectLending;

/// <summary>How a recorded index fixing compares with what a publisher states for the same date.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PublishedIndexFixingStatus>))]
public enum PublishedIndexFixingStatus
{
    /// <summary>The publisher has a fixing for the date and the fixing store has none.</summary>
    NotRecorded,

    /// <summary>The recorded fixing equals the published one.</summary>
    Agrees,

    /// <summary>The recorded fixing and the published one are different rates.</summary>
    Differs,

    /// <summary>A fixing is recorded for a date the publisher returned nothing for.</summary>
    RecordedNotPublished,

    /// <summary>The publisher returned more than one value for the date, so none is taken.</summary>
    PublishedAmbiguous
}

/// <summary>
/// One observation date. Published fields are null when the publisher returned nothing for the date
/// and recorded fields are null when the store holds nothing; neither is ever shown as zero.
/// </summary>
public sealed record PublishedIndexFixingRowDto(
    DateOnly ObservationDate,
    PublishedIndexFixingStatus Status,
    string? PublishedOriginalValue,
    string? PublishedUnit,
    decimal? PublishedRateFraction,
    string? PublishedNote,
    decimal? RecordedRateFraction,
    int? RecordedRevision,
    string? RecordedSourceRef,
    string? RecordedBy,
    decimal? DifferenceBasisPoints);

/// <summary>
/// The fixings recorded for a loan index beside the fixings a publisher states for a series, over
/// one inclusive date window. Reading it records nothing.
/// </summary>
public sealed record PublishedIndexFixingReviewDto(
    string IndexName,
    string Provider,
    string SeriesId,
    bool SeriesDiffersFromIndexName,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<PublishedIndexFixingRowDto> Rows,
    int NotRecordedCount,
    int AgreesCount,
    int DiffersCount,
    int RecordedNotPublishedCount,
    int PublishedAmbiguousCount,
    DateTimeOffset RetrievedAt,
    IReadOnlyList<string> Notes);

/// <summary>
/// Records published fixings for the named dates. <paramref name="Dates"/> are recorded only where
/// nothing is recorded yet. A date whose recorded fixing differs from the publisher is replaced only
/// when it is also named in <paramref name="SupersedeDates"/>. Values are always re-read from the
/// publisher; none is taken from the request.
/// </summary>
public sealed record RecordPublishedIndexFixingsRequest(
    string IndexName,
    string Provider,
    string? SeriesId,
    IReadOnlyList<DateOnly> Dates,
    IReadOnlyList<DateOnly>? SupersedeDates = null);

[JsonConverter(typeof(JsonStringEnumConverter<RecordPublishedIndexFixingOutcome>))]
public enum RecordPublishedIndexFixingOutcome
{
    /// <summary>A first fixing was recorded for the date.</summary>
    Recorded,

    /// <summary>A differing recorded fixing was superseded by a new revision, as explicitly requested.</summary>
    Superseded,

    /// <summary>The recorded fixing already equals the published one; nothing was written.</summary>
    AlreadyAgrees,

    /// <summary>The recorded fixing differs and the date was not named for supersession; nothing was written.</summary>
    RefusedDiffers,

    /// <summary>The publisher returned nothing usable for the date; nothing was written.</summary>
    NotPublished,

    /// <summary>The fixing store refused the value; nothing was written for the date.</summary>
    Rejected
}

public sealed record RecordPublishedIndexFixingOutcomeDto(
    DateOnly ObservationDate,
    RecordPublishedIndexFixingOutcome Outcome,
    string Message,
    DirectLendingIndexFixingDto? Fixing);

public sealed record RecordPublishedIndexFixingsResultDto(
    string IndexName,
    string Provider,
    string SeriesId,
    IReadOnlyList<RecordPublishedIndexFixingOutcomeDto> Outcomes,
    int WrittenCount,
    int UnchangedCount);
