using Meridian.Contracts.Domain.Events;

namespace Meridian.Contracts.Domain.Models;

/// <summary>
/// Rolling order-flow statistics derived from recent trades.
/// </summary>
public sealed record OrderFlowStatistics(
    DateTimeOffset Timestamp,
    string Symbol,
    decimal BuyVolume,
    decimal SellVolume,
    decimal UnknownVolume,
    decimal VWAP,
    decimal Imbalance,
    ushort TradeCount,
    long SequenceNumber,
    string? StreamId = null,
    string? Venue = null
) : MarketEventPayload
{
    /// <summary>Published rolling totals include executions exactly this far back.</summary>
    public static TimeSpan Window { get; } = TimeSpan.FromSeconds(10);

    /// <summary>Native print or amendment that produced this snapshot. Timestamps and venue-local IDs can repeat.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CauseId { get; init; }
}
