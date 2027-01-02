using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Events;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.Domain.Models;

/// <summary>
/// Represents a real-time OHLCV aggregate bar from streaming data providers.
/// Unlike <see cref="HistoricalBar"/> which uses DateOnly for daily bars,
/// this model uses DateTimeOffset to support intraday timeframes (second, minute, etc.).
/// </summary>
public sealed record AggregateBarPayload(
    string Symbol,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    long Volume,
    decimal Vwap,
    int TradeCount,
    AggregateTimeframe Timeframe,
    string Source,
    long SequenceNumber
) : MarketEventPayload
{
    /// <summary>The provider omitted these fields. The legacy zero values are not measurements.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TradeCountUnavailable { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool VwapUnavailable { get; init; }

    /// <summary>Availability of the trade volume carried by the legacy and exact fields.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public VolumeAvailability VolumeStatus
    {
        get;
        init => field = Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(VolumeStatus));
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactVolume { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactAccumulatedVolume { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AccumulatedVolume { get; init; }

    /// <summary>Raw activity supplied with a quote-derived bar. No execution volume is established.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? QuoteActivity { get; init; }

    /// <summary>The source omitted the end timestamp and the channel defines the duration.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EndTimeDerived { get; init; }

    [JsonIgnore]
    public decimal? TradedQuantity => QuoteActivity.HasValue || VolumeStatus != VolumeAvailability.Available ? null : Quantity;

    [JsonIgnore]
    public decimal Quantity => ExactVolume ?? Volume;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Feed { get; init; }

    /// <summary>Examples include Alpaca daily updates observed while the window is still open.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPartial { get; init; }

    /// <summary>Only a revision actually assigned by the source. A/AM have none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProviderRevision { get; init; }

    /// <summary>Canonical financial row used for both live and retained backfill evidence.</summary>
    public string ContentHash()
    {
        var row = FormattableString.Invariant(
            $"aggregate|{StartTime.UtcTicks}|{EndTime.UtcTicks}|{Open:G29}|{High:G29}|{Low:G29}|{Close:G29}|{Volume}|{Vwap:G29}|{TradeCount}|{(byte)Timeframe}");
        // Do not change the input bytes of a historical integer-only receipt.
        if (ExactVolume.HasValue || ExactAccumulatedVolume.HasValue || AccumulatedVolume.HasValue)
            row += FormattableString.Invariant($"|quantity:v1|{ExactVolume:G29}|{AccumulatedVolume}|{ExactAccumulatedVolume:G29}");
        if (VolumeStatus != VolumeAvailability.Available)
            row += $"|volume-status:v1|{VolumeStatus}";
        if (VwapUnavailable || TradeCountUnavailable)
            row += $"|missing:v1|{(VwapUnavailable ? "vw" : "")}|{(TradeCountUnavailable ? "n" : "")}";
        if (QuoteActivity.HasValue || EndTimeDerived)
            row += FormattableString.Invariant($"|quote-bar:v1|{QuoteActivity}|{(EndTimeDerived ? 1 : 0)}");
        return Sha256Digest.ComputeUtf8(IsPartial ? row + "|partial" : row);
    }
}

/// <summary>
/// Timeframe for aggregate bars.
/// </summary>
public enum AggregateTimeframe : byte
{
    /// <summary>
    /// Per-second aggregate (Polygon "A" event).
    /// </summary>
    Second = 0,

    /// <summary>
    /// Per-minute aggregate (Polygon "AM" event).
    /// </summary>
    Minute = 1,

    /// <summary>
    /// Hourly aggregate.
    /// </summary>
    Hour = 2,

    /// <summary>
    /// Daily aggregate.
    /// </summary>
    Day = 3
}
