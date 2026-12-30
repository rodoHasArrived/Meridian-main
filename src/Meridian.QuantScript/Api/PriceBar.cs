using System.Text.Json.Serialization;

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
    /// <summary>Optional provider measurement. Older whole-share rows have no precision evidence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactVolume { get; init; }

    /// <summary>Most precise volume available for calculations.</summary>
    [JsonIgnore]
    public decimal Quantity => ExactVolume ?? Volume;
}
