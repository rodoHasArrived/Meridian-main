using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Events;

namespace Meridian.Contracts.Domain.Models;

/// <summary>
/// Daily historical bar (OHLCV) used for backfilling from free data sources.
/// </summary>
public sealed record HistoricalBar : MarketEventPayload
{
    /// <summary>
    /// Gets the ticker symbol for the security.
    /// </summary>
    public string Symbol { get; }

    /// <summary>
    /// Gets the trading session date for this bar.
    /// </summary>
    public DateOnly SessionDate { get; }

    /// <summary>
    /// Gets the opening price for the session.
    /// </summary>
    public decimal Open { get; }

    /// <summary>
    /// Gets the highest price during the session.
    /// </summary>
    public decimal High { get; }

    /// <summary>
    /// Gets the lowest price during the session.
    /// </summary>
    public decimal Low { get; }

    /// <summary>
    /// Gets the closing price for the session.
    /// </summary>
    public decimal Close { get; }

    /// <summary>
    /// Gets the total trading volume for the session.
    /// </summary>
    public long Volume { get; }

    /// <summary>
    /// Gets the data source identifier (e.g., "stooq", "alpaca").
    /// </summary>
    public string Source { get; }

    /// <summary>
    /// Gets the sequence number for ordering events.
    /// </summary>
    public long SequenceNumber { get; }

    /// <summary>
    /// Gets the legacy coarse adjustment flag. New observations derive this from
    /// <see cref="PriceBasis"/>. A retained legacy flag alone does not establish the precise
    /// basis and must not be used to admit raw accounting or corporate-action replay inputs.
    /// </summary>
    public bool? IsAdjusted { get; }

    /// <summary>
    /// Gets the declared basis of the complete OHLC set. Legacy records without this field
    /// remain unknown, including records previously labeled raw by an ambiguous conversion.
    /// Unknown is omitted to preserve legacy serialized evidence.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [JsonConverter(typeof(HistoricalPriceBasisJsonConverter))]
    public HistoricalPriceBasis PriceBasis { get; }

    /// <summary>Optional provider window evidence. SessionDate remains the daily storage identity.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HistoricalAggregateWindow? AggregateWindow { get; init; }

    /// <summary>
    /// Initializes a new instance of the <see cref="HistoricalBar"/> record.
    /// </summary>
    /// <param name="Symbol">The ticker symbol.</param>
    /// <param name="SessionDate">The trading session date.</param>
    /// <param name="Open">The opening price.</param>
    /// <param name="High">The highest price.</param>
    /// <param name="Low">The lowest price.</param>
    /// <param name="Close">The closing price.</param>
    /// <param name="Volume">The total volume.</param>
    /// <param name="Source">The data source identifier.</param>
    /// <param name="SequenceNumber">The sequence number for ordering.</param>
    /// <param name="IsAdjusted">The adjustment regime; null when unknown.</param>
    /// <param name="PriceBasis">The explicitly declared OHLC price basis; unknown for legacy data.</param>
    public HistoricalBar(
        string Symbol,
        DateOnly SessionDate,
        decimal Open,
        decimal High,
        decimal Low,
        decimal Close,
        long Volume,
        string Source = "stooq",
        long SequenceNumber = 0,
        bool? IsAdjusted = null,
        HistoricalPriceBasis PriceBasis = HistoricalPriceBasis.Unknown)
    {
        if (string.IsNullOrWhiteSpace(Symbol))
            throw new ArgumentException("Symbol is required", nameof(Symbol));

        if (Open <= 0 || High <= 0 || Low <= 0 || Close <= 0)
            throw new ArgumentOutOfRangeException(nameof(Open), "OHLC values must be greater than zero.");

        if (Low > High)
            throw new ArgumentOutOfRangeException(nameof(Low), "Low cannot exceed high.");

        if (Open > High || Close > High)
            throw new ArgumentOutOfRangeException(nameof(High), "Open/Close cannot exceed high.");

        if (Open < Low || Close < Low)
            throw new ArgumentOutOfRangeException(nameof(Low), "Open/Close cannot be below low.");

        if (Volume < 0)
            throw new ArgumentOutOfRangeException(nameof(Volume), "Volume cannot be negative.");

        if (!Enum.IsDefined(PriceBasis))
            throw new ArgumentOutOfRangeException(nameof(PriceBasis), "Unsupported historical price basis.");

        bool? declaredAdjustment = PriceBasis switch
        {
            HistoricalPriceBasis.Unknown => null,
            HistoricalPriceBasis.Raw => false,
            _ => true
        };
        if (declaredAdjustment.HasValue && IsAdjusted.HasValue && declaredAdjustment != IsAdjusted)
            throw new ArgumentException("The legacy adjustment flag contradicts the declared price basis.", nameof(IsAdjusted));

        this.Symbol = Symbol;
        this.SessionDate = SessionDate;
        this.Open = Open;
        this.High = High;
        this.Low = Low;
        this.Close = Close;
        this.Volume = Volume;
        this.Source = Source;
        this.SequenceNumber = SequenceNumber;
        this.IsAdjusted = declaredAdjustment ?? IsAdjusted;
        this.PriceBasis = PriceBasis;
    }

    /// <summary>
    /// Returns midnight UTC (00:00:00, offset zero) at the start of <see cref="SessionDate"/>. This is a
    /// date label for ordering and keying daily bars, not the time the bar's prices were observed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The value depends only on <see cref="SessionDate"/>: it carries no exchange time zone, session
    /// calendar or close time, and it is the same for every provider. For a regular US equity session
    /// (09:30-16:00 America/New_York) it is 13.5 hours before the open and 20 hours before the close while
    /// New York observes daylight time (UTC-4), and 14.5 and 21 hours while it observes standard time
    /// (UTC-5). Sessions that begin before 00:00 UTC of their own date (for example Sydney or Auckland)
    /// have already started at this instant, so it does not precede every session it labels.
    /// </para>
    /// <para>
    /// Look-ahead hazard: when daily bars are mixed with intraday events on one timeline, ordering by this
    /// value places the bar's open, high, low and close before every intraday event of the same session
    /// that occurs after 00:00 UTC (all of a US or European session), so a consumer at an intraday time
    /// would see that day's final values before they existed. Use the session close (from the trading
    /// calendar) or a retained receipt time when daily bars must be compared with intraday timestamps or
    /// judged for freshness.
    /// </para>
    /// </remarks>
    public DateTimeOffset ToTimestampUtc()
        => new DateTimeOffset(SessionDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));

    /// <summary>
    /// Gets the trading range (High minus Low) for this bar.
    /// </summary>
    public decimal Range => High - Low;

    /// <summary>
    /// Gets the body size (absolute difference between Open and Close).
    /// This represents the size of the candlestick body.
    /// </summary>
    public decimal BodySize => Math.Abs(Close - Open);

    /// <summary>
    /// Returns true if the bar is bullish (Close greater than Open).
    /// Also known as a "green candle" in candlestick charting.
    /// </summary>
    public bool IsBullish => Close > Open;

    /// <summary>
    /// Returns true if the bar is bearish (Close less than Open).
    /// Also known as a "red candle" in candlestick charting.
    /// </summary>
    public bool IsBearish => Close < Open;

    /// <summary>
    /// Gets the percentage change from Open to Close.
    /// Positive values indicate price increase, negative values indicate decrease.
    /// </summary>
    public decimal ChangePercent => Open != 0 ? (Close - Open) / Open * 100m : 0m;

    /// <summary>
    /// Gets the typical price, calculated as (High + Low + Close) / 3.
    /// This is a common technical analysis value used in many indicators.
    /// </summary>
    public decimal TypicalPrice => (High + Low + Close) / 3m;

    /// <summary>
    /// Gets the approximate dollar volume (Close price multiplied by Volume).
    /// Useful for liquidity analysis and position sizing.
    /// </summary>
    public decimal Notional => Close * Volume;
}
