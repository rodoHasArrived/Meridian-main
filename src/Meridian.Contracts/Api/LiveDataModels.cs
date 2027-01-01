using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;

namespace Meridian.Contracts.Api;

/// <summary>
/// Response DTO for recent trade data for a symbol.
/// </summary>
[method: JsonConstructor]
public sealed record TradeDataResponse(
    string Symbol,
    DateTimeOffset Timestamp,
    decimal Price,
    decimal Size,
    string Aggressor,
    long SequenceNumber,
    string? StreamId,
    string? Venue,
    TradeOrigin? Origin = null,
    decimal? ExactSize = null,
    // Retained local identity for a print without a provider identifier or sequence.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ArrivalId = null,
    bool? IsOffExchange = null,
    string? SequenceNumberText = null
)
{
    // Both optional wire fields describe facts already present on this row. Validate
    // supplied copies once and derive them on read so a record copy cannot go stale.
    public TradeOrigin? Origin { get; init; } =
        IsOffExchange is null || IsOffExchange == Origin?.ResolveOffExchange(StreamId, Venue)
            ? Origin
            : throw new JsonException("Trade reporting status disagrees with the retained participant and origin.");

    public long SequenceNumber { get; init; } =
        SequenceNumberText is null || SequenceNumberText == SequenceNumber.ToString(CultureInfo.InvariantCulture)
            ? SequenceNumber
            : throw new JsonException("Trade sequence text disagrees with the retained sequence.");

    /// <summary>Reporting status from the participant and retained origin, independent of the execution venue.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsOffExchange => Origin?.ResolveOffExchange(StreamId, Venue);

    /// <summary>Keep the numeric contract and supply exact text beyond JavaScript's safe integer range.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SequenceNumberText => SequenceNumber is > 9_007_199_254_740_991L or < -9_007_199_254_740_991L
        ? SequenceNumber.ToString(CultureInfo.InvariantCulture) : null;

    // Preserve the original constructor and deconstruction signatures for existing clients.
    public TradeDataResponse(string Symbol, DateTimeOffset Timestamp, decimal Price, decimal Size,
        string Aggressor, long SequenceNumber, string? StreamId, string? Venue,
        TradeOrigin? Origin, decimal? ExactSize, string? ArrivalId)
        : this(Symbol, Timestamp, Price, Size, Aggressor, SequenceNumber, StreamId, Venue,
            Origin, ExactSize, ArrivalId, null, null)
    { }

    public void Deconstruct(out string Symbol, out DateTimeOffset Timestamp, out decimal Price,
        out decimal Size, out string Aggressor, out long SequenceNumber, out string? StreamId,
        out string? Venue, out TradeOrigin? Origin, out decimal? ExactSize, out string? ArrivalId)
    {
        Symbol = this.Symbol;
        Timestamp = this.Timestamp;
        Price = this.Price;
        Size = this.Size;
        Aggressor = this.Aggressor;
        SequenceNumber = this.SequenceNumber;
        StreamId = this.StreamId;
        Venue = this.Venue;
        Origin = this.Origin;
        ExactSize = this.ExactSize;
        ArrivalId = this.ArrivalId;
    }
}

/// <summary>
/// Response DTO for the trades endpoint, wrapping a list of recent trades.
/// </summary>
public sealed record TradesResponse(
    string Symbol,
    IReadOnlyList<TradeDataResponse> Trades,
    int Count,
    DateTimeOffset Timestamp
);

/// <summary>
/// Per-symbol intraday session statistics surfaced alongside live quotes so the watchlist
/// and quote screens can render day open / high / low / change without an extra round trip.
/// </summary>
public sealed record SessionStatsDto(
    string SessionDate,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Last,
    decimal Volume,
    decimal Vwap,
    long TradeCount,
    decimal Change,
    decimal? ChangePercent,
    DateTimeOffset FirstTradeAt,
    DateTimeOffset LastTradeAt
);

/// <summary>
/// Response DTO for a single quote snapshot.
/// </summary>
public sealed record QuoteDataResponse(
    string Symbol,
    DateTimeOffset Timestamp,
    decimal BidPrice,
    long BidSize,
    decimal AskPrice,
    long AskSize,
    decimal? MidPrice,
    decimal? Spread,
    long SequenceNumber,
    string? StreamId,
    string? Venue,
    SessionStatsDto? Session = null,
    QuoteOrigin? Origin = null,
    // Older responses did not distinguish local receipt order from a provider sequence.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? IsProviderSequence = null
)
{
    public bool HasBid => BidPrice > 0;
    public bool HasAsk => AskPrice > 0;
}

/// <summary>
/// Response DTO wrapping quotes for one or more symbols.
/// </summary>
public sealed record QuotesResponse(
    string Symbol,
    QuoteDataResponse? Quote,
    DateTimeOffset Timestamp
);

/// <summary>
/// One row in the multi-symbol quotes snapshot — the latest BBO plus the last trade
/// (if any) so a watchlist can render bid / ask / last / spread for every symbol from
/// a single request. <see cref="Session"/> carries the intraday day-statistics for the
/// symbol when at least one trade has been observed since the session anchor.
/// </summary>
public sealed record QuotesSnapshotItem(
    string Symbol,
    DateTimeOffset Timestamp,
    decimal BidPrice,
    long BidSize,
    decimal AskPrice,
    long AskSize,
    decimal? MidPrice,
    decimal? Spread,
    decimal? LastPrice,
    decimal? LastSize,
    DateTimeOffset? LastTradeTimestamp,
    long SequenceNumber,
    string? StreamId,
    string? Venue,
    SessionStatsDto? Session = null,
    QuoteOrigin? Origin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? IsProviderSequence = null
)
{
    public bool HasBid => BidPrice > 0;
    public bool HasAsk => AskPrice > 0;
}

/// <summary>
/// Multi-symbol quotes snapshot response. Used by the watchlist screen to refresh prices for
/// every subscribed symbol from a single endpoint. <c>Detail</c> is set only on a workstation
/// stream opened for a selected symbol; every other response leaves it null.
/// </summary>
public sealed record QuotesSnapshotResponse(
    DateTimeOffset Timestamp,
    int Count,
    IReadOnlyList<QuotesSnapshotItem> Quotes,
    MarketDetailSnapshot? Detail = null
);

/// <summary>
/// The quote, recent trades, and order book of one symbol, read together so a screen never pairs a
/// current quote with an older book. The parts are the same payloads their REST routes return.
/// </summary>
public sealed record MarketDetailSnapshot(
    string Symbol,
    DateTimeOffset Timestamp,
    QuotesResponse Quote,
    TradesResponse Trades,
    OrderBookResponse OrderBook
);

/// <summary>
/// Response DTO for an order book level.
/// </summary>
public sealed record OrderBookLevelDto(
    string Side,
    int Level,
    decimal Price,
    decimal Size,
    string? MarketMaker
);

/// <summary>
/// Response DTO for a full order book snapshot.
/// </summary>
public sealed record OrderBookResponse(
    string Symbol,
    DateTimeOffset Timestamp,
    IReadOnlyList<OrderBookLevelDto> Bids,
    IReadOnlyList<OrderBookLevelDto> Asks,
    decimal? MidPrice,
    decimal? Imbalance,
    string MarketState,
    long SequenceNumber,
    bool IsStale,
    string? StreamId,
    string? Venue
);

/// <summary>
/// Response DTO for best bid/offer data.
/// </summary>
public sealed record BboResponse(
    string Symbol,
    DateTimeOffset Timestamp,
    decimal BidPrice,
    long BidSize,
    decimal AskPrice,
    long AskSize,
    decimal? MidPrice,
    decimal? Spread,
    long SequenceNumber,
    string? StreamId,
    string? Venue,
    QuoteOrigin? Origin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? IsProviderSequence = null
)
{
    public bool HasBid => BidPrice > 0;
    public bool HasAsk => AskPrice > 0;
}

/// <summary>
/// Response DTO for order flow statistics.
/// </summary>
public sealed record OrderFlowResponse(
    string Symbol,
    DateTimeOffset Timestamp,
    decimal BuyVolume,
    decimal SellVolume,
    decimal UnknownVolume,
    decimal VWAP,
    decimal Imbalance,
    int TradeCount,
    long SequenceNumber,
    string? StreamId,
    string? Venue
);

/// <summary>
/// Per-symbol health status in the live data health response.
/// </summary>
public sealed record SymbolDataHealthDto(
    string Symbol,
    bool HasQuotes,
    bool HasDepth,
    bool IsDepthStale,
    DateTimeOffset? LastQuoteTimestamp,
    DateTimeOffset? LastOrderBookTimestamp
);

/// <summary>
/// Response DTO for live data health.
/// </summary>
public sealed record LiveDataHealthResponse(
    DateTimeOffset Timestamp,
    bool CollectorsAvailable,
    int SymbolsWithQuotes,
    int SymbolsWithDepth,
    long PipelinePublished,
    long PipelineDropped,
    long PipelineConsumed,
    int PipelineQueueSize,
    double PipelineUtilization,
    IReadOnlyList<SymbolDataHealthDto> Symbols
);
