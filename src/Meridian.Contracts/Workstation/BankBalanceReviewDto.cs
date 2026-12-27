using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>Read-only comparison of a retained bank observation and statement evidence.</summary>
public sealed record BankBalanceReviewDto(
    string AccountName,
    DateOnly ReviewDate,
    string ObservationStatus,
    BankBalanceObservationDto? Observation,
    BankStatementClosingEvidenceDto? Statement,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Difference,
    string ComparisonStatus);

/// <summary>Retained cash snapshot and its acquisition provenance.</summary>
public sealed record BankBalanceObservationDto(
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Amount,
    string Currency,
    DateOnly Date,
    string Source,
    Guid SnapshotId,
    DateTimeOffset RecordedAt,
    /// <summary>When the institution says the balance was last updated; null means it did not say.</summary>
    DateTimeOffset? ProviderBalanceAt = null,
    /// <summary>When Meridian read the balance from the provider; null when unknown.</summary>
    DateTimeOffset? FetchedAt = null);

/// <summary>Closing evidence selected from a complete retained statement batch.</summary>
public sealed record BankStatementClosingEvidenceDto(
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Amount,
    string Currency,
    DateOnly Date,
    Guid BatchId,
    int? Revision);
