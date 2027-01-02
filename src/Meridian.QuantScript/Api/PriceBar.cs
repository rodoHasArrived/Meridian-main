using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Models;

namespace Meridian.QuantScript.Api;

/// <summary>Single OHLCV bar.</summary>
public sealed record PriceBar(
    DateOnly Date,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    long Volume)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public VolumeAvailability VolumeStatus { get; init; }

    [JsonIgnore]
    public decimal? TradedQuantity => VolumeStatus == VolumeAvailability.Available ? ExactVolume ?? Volume : null;

    /// <summary>Optional provider measurement. Older whole-share rows have no precision evidence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactVolume { get; init; }

    /// <summary>Most precise volume available for calculations.</summary>
    [JsonIgnore]
    public decimal Quantity => TradedQuantity ?? throw new InvalidOperationException("Trade volume is not available.");
}
