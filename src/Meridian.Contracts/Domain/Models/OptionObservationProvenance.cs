using System.Text.Json.Serialization;

namespace Meridian.Contracts.Domain.Models;

/// <summary>
/// Source evidence for one component of an options snapshot. Missing timestamps and feed labels
/// remain unknown; a successful retrieval does not establish a real-time observation.
/// </summary>
public sealed record OptionComponentObservation(
    DateTimeOffset? ObservedAt,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    long? UnixNanoseconds = null,
    string? Timeframe = null);

/// <summary>
/// Preserves independent options observations and acquisition time without inferring a shared
/// observation time, quote freshness, or unreported trading/reporting session.
/// </summary>
public sealed record OptionObservationProvenance(
    DateTimeOffset RetrievedAt,
    OptionComponentObservation? Quote = null,
    OptionComponentObservation? Trade = null,
    OptionComponentObservation? Underlying = null,
    OptionComponentObservation? DailyBar = null,
    decimal? DailyClose = null,
    decimal? PreviousClose = null,
    DateOnly? OpenInterestSession = null,
    string? RequestId = null);
