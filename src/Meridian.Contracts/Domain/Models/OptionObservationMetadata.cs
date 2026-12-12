using Meridian.Contracts.Operations;
using System.Text.Json.Serialization;

namespace Meridian.Contracts.Domain.Models;

/// <summary>
/// Source time and feed posture for one component of an option observation. Nanoseconds are
/// retained because DateTimeOffset has only 100-nanosecond precision. Missing stays unknown.
/// </summary>
public sealed record OptionObservationComponent(
    DateTimeOffset? SourceTimestamp,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] long? TimestampNanoseconds,
    string? Timeframe)
{
    public bool IsDelayed => string.Equals(Timeframe, "DELAYED", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Independent quote, trade, underlying and session-bar evidence for an option quote.</summary>
public sealed record OptionObservationMetadata(
    DateTimeOffset ReceiptTimestamp,
    ProviderProvenanceSource Provenance,
    OptionObservationComponent Quote,
    OptionObservationComponent Underlying,
    OptionObservationComponent? Trade = null,
    OptionObservationComponent? Day = null)
{
    /// <summary>Daily prices remain separate from the observed last trade.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? DailyClose { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? PreviousClose { get; init; }
    /// <summary>Opaque identifier of the specific source page that supplied this observation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RequestId { get; init; }

    /// <summary>Provider response posture, independent of component timeframes.</summary>
    public string? ResponseStatus { get; init; }
    public bool IsDelayed => Quote.IsDelayed || Underlying.IsDelayed || Trade?.IsDelayed == true
        || string.Equals(ResponseStatus, "DELAYED", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A fully traversed chain is a collection of independently timed observations, not an atomic
/// exchange snapshot. Per-contract components remain on each quote; receipt time is separate.
/// </summary>
public sealed record OptionChainObservationMetadata(
    DateTimeOffset ReceiptTimestamp,
    ProviderProvenanceSource Provenance,
    int ReferencePages,
    int SnapshotPages)
{
    /// <summary>The source of the chain's underlying price, retained even if its option is filtered out.</summary>
    public OptionObservationComponent? Underlying { get; init; }
    public string? UnderlyingSourceSymbol { get; init; }
}
