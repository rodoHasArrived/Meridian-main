using Meridian.Contracts.Domain.Events;

namespace Meridian.Contracts.Domain.Models;

/// <summary>
/// An immutable historical trade observation.
/// Represents a single executed trade at a specific exchange.
/// </summary>
public sealed record HistoricalTrade : MarketEventPayload
{
    /// <summary>
    /// Gets the ticker symbol for the security.
    /// </summary>
    public string Symbol { get; }

    /// <summary>
    /// Gets the timestamp when the trade was executed.
    /// </summary>
    public DateTimeOffset Timestamp { get; }

    /// <summary>
    /// Gets the exchange code where the trade occurred.
    /// </summary>
    public string Exchange { get; }

    /// <summary>
    /// Gets the execution price of the trade.
    /// </summary>
    public decimal Price { get; }

    /// <summary>
    /// Gets the number of shares traded.
    /// </summary>
    public long Size { get; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactSize { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public decimal Quantity => ExactSize ?? Size;

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TradeOrigin? Origin { get; init; }

    /// <summary>Off-exchange reporting from the retained origin and participant, or null when unresolved.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool? IsOffExchange => Origin?.ResolveOffExchange(Source, Exchange);

    /// <summary>Source nanoseconds after the last complete 100 ns tick.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public byte NanosecondRemainder { get; init; }

    /// <summary>Use the nanoseconds in the original SIP time when it is available.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public byte SourceNanosecondRemainder => Origin?.SipNanoseconds is { } ns ? (byte)(ns % 100) : NanosecondRemainder;

    /// <summary>Alpaca's u field. A canceled or incorrect observation remains part of the raw history.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ProviderUpdate { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsInvalidated => ProviderUpdate switch
    {
        "canceled" or "incorrect" => true,
        null or "corrected" => false,
        _ => throw new InvalidDataException("Unsupported historical trade update.")
    };

    /// <summary>
    /// Identifies a retained arrival when the trade has no scoped native ID. Replaying a saved
    /// row preserves this value. Another retrieval cannot prove it is the same print.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ArrivalId { get; init; }

    /// <summary>
    /// Gets the identifier for this trade. Whether it is the provider's own transaction identity
    /// or a placeholder assigned during one retrieval is stated by <see cref="TradeIdSource"/>.
    /// </summary>
    public string TradeId { get; }

    /// <summary>
    /// Gets where <see cref="TradeId"/> came from. Only <see cref="HistoricalTradeIdSource.ProviderNative"/>
    /// identifies a market transaction; a retrieval-local placeholder must not be used to match
    /// or deduplicate trades across retrievals. Records written before this was recorded read as
    /// <see cref="HistoricalTradeIdSource.Unspecified"/>.
    /// </summary>
    public HistoricalTradeIdSource TradeIdSource { get; }

    /// <summary>
    /// Gets the trade condition codes.
    /// </summary>
    public string[]? Conditions { get; }

    /// <summary>
    /// Gets the tape identifier (A, B, or C).
    /// </summary>
    public string? Tape { get; }

    /// <summary>
    /// Gets the data source identifier (e.g., "alpaca").
    /// </summary>
    public string Source { get; }

    /// <summary>
    /// Gets the sequence number for ordering events.
    /// </summary>
    public long SequenceNumber { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="HistoricalTrade"/> record.
    /// </summary>
    /// <param name="Symbol">The ticker symbol.</param>
    /// <param name="Timestamp">The trade timestamp.</param>
    /// <param name="Exchange">The exchange code.</param>
    /// <param name="Price">The execution price.</param>
    /// <param name="Size">The trade size.</param>
    /// <param name="TradeId">The unique trade identifier.</param>
    /// <param name="Conditions">The trade conditions.</param>
    /// <param name="Tape">The tape identifier.</param>
    /// <param name="Source">The data source identifier.</param>
    /// <param name="SequenceNumber">The sequence number for ordering.</param>
    /// <param name="TradeIdSource">Where the trade identifier came from.</param>
    /// <param name="ExactSize">Source-reported decimal quantity, if available.</param>
    public HistoricalTrade(
        string Symbol,
        DateTimeOffset Timestamp,
        string Exchange,
        decimal Price,
        long Size,
        string TradeId,
        string[]? Conditions = null,
        string? Tape = null,
        string Source = "alpaca",
        long SequenceNumber = 0,
        HistoricalTradeIdSource TradeIdSource = HistoricalTradeIdSource.Unspecified,
        decimal? ExactSize = null)
    {
        if (string.IsNullOrWhiteSpace(Symbol))
            throw new ArgumentException("Symbol is required", nameof(Symbol));

        if (Price <= 0)
            throw new ArgumentOutOfRangeException(nameof(Price), "Price must be greater than zero.");

        if (Size < 0 || (ExactSize ?? Size) <= 0)
            throw new ArgumentOutOfRangeException(nameof(Size), "Size must be greater than zero.");

        if (string.IsNullOrWhiteSpace(TradeId))
            throw new ArgumentException("Trade ID is required", nameof(TradeId));

        this.Symbol = Symbol;
        this.Timestamp = Timestamp;
        this.Exchange = Exchange;
        this.Price = Price;
        this.Size = Size;
        this.ExactSize = ExactSize;
        this.TradeId = TradeId;
        this.Conditions = Conditions;
        this.Tape = Tape;
        this.Source = Source;
        this.SequenceNumber = SequenceNumber;
        this.TradeIdSource = TradeIdSource;
    }

    /// <summary>
    /// Notional value of the trade (Price * Size).
    /// </summary>
    public decimal NotionalValue => Price * Quantity;
}

/// <summary>
/// Where a <see cref="HistoricalTrade.TradeId"/> came from.
/// </summary>
public enum HistoricalTradeIdSource
{
    /// <summary>Not recorded (for example, a trade retained before the source was tracked).</summary>
    Unspecified = 0,

    /// <summary>The provider's own identifier for the transaction.</summary>
    ProviderNative = 1,

    /// <summary>
    /// A placeholder assigned during one retrieval because the provider sent no identifier. It is
    /// unique only within that retrieval and is not evidence that two trades are the same transaction.
    /// </summary>
    RetrievalLocal = 2
}
