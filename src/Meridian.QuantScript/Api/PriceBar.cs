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
    public VolumeAvailability VolumeStatus { get; init; }
    public decimal? ExactVolume { get; init; }
    public decimal? TradedQuantity => VolumeStatus == VolumeAvailability.Available ? ExactVolume ?? Volume : null;
}
