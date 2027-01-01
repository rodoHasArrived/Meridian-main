using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Events;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.Domain.Models;

/// <summary>
/// Immutable tick-by-tick trade record.
/// </summary>
public sealed record Trade : MarketEventPayload
{
    /// <summary>
    /// Gets the timestamp when the trade was executed.
    /// </summary>
    public DateTimeOffset Timestamp { get; }

    /// <summary>
    /// Gets the ticker symbol for the security.
    /// </summary>
    public string Symbol { get; }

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
    public bool? IsOffExchange => Origin?.ResolveOffExchange(StreamId, Venue);

    /// <summary>
    /// Identifies this print's arrival when the provider gives it neither a trade ID nor a sequence.
    /// Such a feed can report several genuine prints with the same time, price and size, and nothing
    /// else tells them apart. The adapter stamps it once, so a stored copy or a write-ahead log
    /// replay keeps it. It is Meridian's own mark, not provider evidence.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ArrivalId { get; init; }

    /// <summary>
    /// Native identity within the source and symbol. Reference refreshes and inferred
    /// aggressor changes cannot turn a replayed print into a new financial observation.
    /// </summary>
    public string NativeIdentity()
    {
        // Existing keys include the UTC tick. Extend them only when the old fields
        // cannot distinguish a reported UTP facility or a finer execution clock.
        var scope = Origin is { ReportingFacilityCode: not null } or { NanosecondRemainder: > 0 }
            ? Origin.UtpPrintScope(Venue, Timestamp) : null;
        return Sha256Digest.ComputeUtf8(FormattableString.Invariant(
            $"v3|{Origin?.Feed}|{Origin?.TradingDate:yyyyMMdd}|{Origin?.TradeId?.Length}:{Origin?.TradeId}|{Origin?.Tape}|{Origin?.Exchange?.Id}|{Origin?.ReportingFacilityId}|{(Origin?.Exchange == null ? Venue : null)}|{Timestamp.UtcTicks}|{SequenceNumber}|{Price:G29}|{Size}|{ExactSize:G29}{(ArrivalId is null ? null : "|arrival:")}{ArrivalId}{(scope is null ? null : "|utp:")}{scope}"));
    }

    /// <summary>
    /// Gets the side that initiated the trade (buyer or seller).
    /// </summary>
    public AggressorSide Aggressor { get; }

    /// <summary>
    /// Gets the sequence number for ordering events.
    /// </summary>
    public long SequenceNumber { get; }

    /// <summary>
    /// Gets the stream identifier for data source tracking.
    /// </summary>
    public string? StreamId { get; }

    /// <summary>
    /// Gets the trading venue or exchange identifier.
    /// </summary>
    public string? Venue { get; }

    /// <summary>
    /// Gets the raw provider-specific condition codes exactly as received from the data source.
    /// Preserved for auditability; use <see cref="CanonicalConditions"/> for cross-provider filtering.
    /// </summary>
    public string[]? RawConditions { get; init; }

    /// <summary>
    /// Gets the canonicalized condition codes mapped from <see cref="RawConditions"/> by
    /// <c>EventCanonicalizer</c>. Null until the event has been canonicalized.
    /// </summary>
    public CanonicalTradeCondition[]? CanonicalConditions { get; init; }

    /// <summary>
    /// Validates trade data at construction time to prevent corrupt datasets.
    /// </summary>
    public Trade(
        DateTimeOffset Timestamp,
        string Symbol,
        decimal Price,
        long Size,
        AggressorSide Aggressor,
        long SequenceNumber,
        string? StreamId = null,
        string? Venue = null,
        string[]? RawConditions = null)
    {
        if (Price <= 0)
            throw new ArgumentOutOfRangeException(nameof(Price), Price, "Price must be greater than 0");

        if (Size < 0)
            throw new ArgumentOutOfRangeException(nameof(Size), Size, "Size must be greater than or equal to 0");

        if (string.IsNullOrWhiteSpace(Symbol))
            throw new ArgumentException("Symbol cannot be null or whitespace", nameof(Symbol));

        this.Timestamp = Timestamp;
        this.Symbol = Symbol;
        this.Price = Price;
        this.Size = Size;
        this.Aggressor = Aggressor;
        this.SequenceNumber = SequenceNumber;
        this.StreamId = StreamId;
        this.Venue = Venue;
        this.RawConditions = RawConditions;
    }
}
