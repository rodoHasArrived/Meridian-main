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
    /// <summary>Exact native RFC3339 timestamp, when supplied; no precision is invented.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceTimestampText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Feed { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ReceiptTimestamp { get; init; }
    /// <summary>Native bid venue of a quote, independent of its ask venue.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BidExchangeCode { get; init; }
    /// <summary>Native ask venue of a quote.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AskExchangeCode { get; init; }
    /// <summary>Reporting exchange on the observed trade.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExchangeCode { get; init; }
    /// <summary>Literal option condition, including a single ASCII space when reported.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConditionCode { get; init; }
    /// <summary>Contracts in the last option trade. This is independent of session volume.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TradeSizeContracts { get; init; }
    public bool IsIndicative => string.Equals(Feed, "indicative", StringComparison.OrdinalIgnoreCase);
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
    /// <summary>Native date-only open interest evidence; never converted into an intraday timestamp.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? OpenInterestSourceDate { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ContractReceiptTimestamp { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContractNativeId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnderlyingNativeId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<OptionDeliverableObservation>? Deliverables { get; init; }
    public bool IsIndicative => Quote.IsIndicative || Trade?.IsIndicative == true;
    public bool IsDelayed => Quote.IsDelayed || Underlying.IsDelayed || Trade?.IsDelayed == true
        || string.Equals(ResponseStatus, "DELAYED", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Native deliverable evidence for admitted simple share contracts. The observation
/// does not add settlement or adjusted-contract execution capability.</summary>
public sealed record OptionDeliverableObservation(
    string Type, string Symbol, string AssetId, decimal Amount, decimal AllocationPercentage,
    string SettlementType, string SettlementMethod, bool DelayedSettlement);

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
    /// <summary>The requested number of strikes on either side of ATM; null is unbounded.</summary>
    public int? RequestedStrikeRange { get; init; }
    /// <summary>The source of the chain's underlying price, retained even if its option is filtered out.</summary>
    public OptionObservationComponent? Underlying { get; init; }
    public string? UnderlyingSourceSymbol { get; init; }
}
