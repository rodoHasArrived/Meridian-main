using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Events;

namespace Meridian.Contracts.Domain.Models;

/// <summary>
/// Historical bar with two independently declared OHLC price sets and corporate-action data.
/// The primary fields are not necessarily raw. Optional adjusted fields never prove raw availability.
/// </summary>
public sealed record AdjustedHistoricalBar(
    string Symbol,
    DateOnly SessionDate,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    long Volume,
    string Source = "unknown",
    long SequenceNumber = 0,
    decimal? AdjustedOpen = null,
    decimal? AdjustedHigh = null,
    decimal? AdjustedLow = null,
    decimal? AdjustedClose = null,
    long? AdjustedVolume = null,
    decimal? SplitFactor = null,
    decimal? DividendAmount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [property: JsonConverter(typeof(HistoricalPriceBasisJsonConverter))]
    HistoricalPriceBasis PriceBasis = HistoricalPriceBasis.Unknown,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [property: JsonConverter(typeof(HistoricalPriceBasisJsonConverter))]
    HistoricalPriceBasis AdjustedPriceBasis = HistoricalPriceBasis.Unknown
) : MarketEventPayload
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public VolumeAvailability VolumeStatus
    {
        get;
        init => field = Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(VolumeStatus));
    }

    [JsonIgnore]
    public decimal? TradedQuantity => VolumeStatus == VolumeAvailability.Available ? ExactVolume ?? Volume : null;

    /// <summary>The reported primary volume when <see cref="Volume"/> dropped a fraction of it; otherwise null.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactVolume { get; init; }

    /// <summary>The reported adjusted volume when <see cref="AdjustedVolume"/> dropped a fraction of it; otherwise null.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactAdjustedVolume { get; init; }

    /// <summary>Native window start and session at that instant, when supplied by an aggregate feed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HistoricalAggregateWindow? AggregateWindow { get; init; }

    /// <summary>
    /// Projects a complete available price set without synthesizing prices. The default prefers
    /// the optional adjusted set, otherwise preserves the primary set and its declared basis.
    /// Setting <paramref name="preferAdjusted"/> to false requires explicitly raw prices.
    /// Partial adjusted OHLC is rejected rather than borrowing individual primary components.
    /// </summary>
    public HistoricalBar ToHistoricalBar(bool preferAdjusted = true)
    {
        if (!preferAdjusted)
            return ToHistoricalBar(HistoricalPriceBasis.Raw);

        return HasAdjustedPrices ? CreateAdjustedBar() : CreatePrimaryBar();
    }

    /// <summary>
    /// Selects a complete price set in exactly the requested basis. This method does not reverse
    /// adjustments, derive raw prices from ratios, or silently substitute a different basis.
    /// </summary>
    public HistoricalBar ToHistoricalBar(HistoricalPriceBasis requiredBasis)
    {
        if (!Enum.IsDefined(requiredBasis) || requiredBasis == HistoricalPriceBasis.Unknown)
            throw new ArgumentOutOfRangeException(nameof(requiredBasis), "A known historical price basis is required.");

        if (PriceBasis == requiredBasis)
            return CreatePrimaryBar();

        if (HasAdjustedPrices && AdjustedPriceBasis == requiredBasis)
            return CreateAdjustedBar();

        throw new InvalidOperationException(
            $"{Source} history for {Symbol} on {SessionDate:yyyy-MM-dd} does not contain a complete {requiredBasis} OHLC set.");
    }

    private bool HasAdjustedPrices => AdjustedOpen.HasValue || AdjustedHigh.HasValue
        || AdjustedLow.HasValue || AdjustedClose.HasValue;

    private HistoricalBar CreatePrimaryBar() => new HistoricalBar(
        Symbol, SessionDate, Open, High, Low, Close, Volume, Source, SequenceNumber,
        PriceBasis: PriceBasis)
    { AggregateWindow = AggregateWindow, ExactVolume = ExactVolume, VolumeStatus = VolumeStatus };

    private HistoricalBar CreateAdjustedBar()
    {
        if (AdjustedOpen is not { } open || AdjustedHigh is not { } high
            || AdjustedLow is not { } low || AdjustedClose is not { } close)
        {
            throw new InvalidOperationException(
                $"{Source} history for {Symbol} on {SessionDate:yyyy-MM-dd} has incomplete adjusted OHLC prices.");
        }

        if (open <= 0 || high <= 0 || low <= 0 || close <= 0)
            throw new ArgumentOutOfRangeException(nameof(AdjustedOpen), "Adjusted OHLC values must be greater than zero.");

        // Preserve the existing rounding repair, but only within one complete price set.
        high = Math.Max(high, Math.Max(Math.Max(open, close), low));
        low = Math.Min(low, Math.Min(Math.Min(open, close), high));

        return new HistoricalBar(
            Symbol, SessionDate, open, high, low, close, AdjustedVolume ?? Volume, Source, SequenceNumber,
            PriceBasis: AdjustedPriceBasis)
        {
            AggregateWindow = AggregateWindow,
            VolumeStatus = AdjustedVolume.HasValue ? VolumeAvailability.Available : VolumeStatus,
            // The exact value belongs to whichever whole volume was used above.
            ExactVolume = AdjustedVolume.HasValue ? ExactAdjustedVolume : ExactVolume
        };
    }
}

/// <summary>Window inferred from the requested endpoint. The feed does not echo a measured duration.</summary>
public sealed record HistoricalAggregateWindow(
    DateTimeOffset StartUtc, string RequestedInterval, TimeSpan Duration, string Session, bool Delayed)
{
    /// <summary>The requested data feed, when identified. This does not establish live entitlement.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Feed { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VolumeSession { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PriceSession { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VwapSession { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Vwap { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TradeCount { get; init; }

    /// <summary>
    /// The provider's daily window was still open when this observation was requested.
    /// An absent flag on an older observation makes no claim about finality.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPartial { get; init; }

    /// <summary>Bind measured values and their populations without changing any legacy receipt.</summary>
    public string MeasurementIdentitySuffix()
    {
        if (!IsPartial && Feed is null && VolumeSession is null && PriceSession is null && VwapSession is null && Vwap is null && TradeCount is null)
            return string.Empty;
        static string Encode(string? field) => field is null ? "-" : FormattableString.Invariant($"{field.Length}:{field}");
        var measured = FormattableString.Invariant(
            $"|measurements:v1|{StartUtc.UtcTicks}|{Duration.Ticks}|{Encode(RequestedInterval)}|{Encode(Session)}|{Delayed}|{Encode(VolumeSession)}|{Encode(PriceSession)}|{Encode(VwapSession)}|{Vwap:G29}|{TradeCount}");
        var identity = Feed is null ? measured : measured + "|feed:v1|" + Encode(Feed);
        return IsPartial ? identity + "|partial" : identity;
    }
}
