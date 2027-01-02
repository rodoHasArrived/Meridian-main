using System.Diagnostics;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Events;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;

namespace Meridian.Domain.Events;

/// <remarks>
/// <see cref="Source"/> carries the real provider identity of the event. The factory
/// methods below require it explicitly — there is deliberately no per-vendor default, so a
/// publish path can never silently attribute one provider's data to another. The record's
/// own positional default is the honest <see cref="MarketDataSources.Unknown"/> sentinel,
/// kept only for direct construction/deserialization compatibility.
/// </remarks>
public sealed record MarketEvent(
    DateTimeOffset Timestamp,
    string Symbol,
    MarketEventType Type,
    Contracts.Domain.Events.MarketEventPayload Payload,
    long Sequence = 0,
    string Source = MarketDataSources.Unknown,
    byte SchemaVersion = 1,
    MarketEventTier Tier = MarketEventTier.Raw,
    DateTimeOffset? ExchangeTimestamp = null,
    DateTimeOffset ReceivedAtUtc = default,
    long ReceivedAtMonotonic = 0,
    // Canonicalization fields
    string? CanonicalSymbol = null,
    byte CanonicalizationVersion = 0,
    string? CanonicalVenue = null,
    // Security Master cross-reference (null until canonicalization; populated by EventCanonicalizer).
    Guid? SecurityId = null,
    // End-to-end trace context captured at pipeline ingress.
    string? TraceId = null,
    string? ParentSpanId = null
)
{
    /// <summary>Content address of the retained backfill response that supplied this bar.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BackfillRevisionId { get; init; }

    public static MarketEvent Trade(DateTimeOffset ts, string symbol, Trade trade, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.Trade, trade, seq == 0 ? trade.SequenceNumber : seq, source);

    public static MarketEvent L2Snapshot(DateTimeOffset ts, string symbol, LOBSnapshot snap, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.L2Snapshot, snap, seq == 0 ? snap.SequenceNumber : seq, source);

    public static MarketEvent BboQuote(DateTimeOffset ts, string symbol, BboQuotePayload quote, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.BboQuote, quote, seq == 0 ? quote.SequenceNumber : seq, source);

    public static MarketEvent L2SnapshotPayload(DateTimeOffset ts, string symbol, L2SnapshotPayload payload, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.L2Snapshot, payload, seq == 0 ? payload.SequenceNumber : seq, source);

    public static MarketEvent OrderFlow(DateTimeOffset ts, string symbol, OrderFlowStatistics stats, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.OrderFlow, stats, seq == 0 ? stats.SequenceNumber : seq, source);

    public static MarketEvent Integrity(DateTimeOffset ts, string symbol, IntegrityEvent integrity, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.Integrity, integrity, seq == 0 ? integrity.SequenceNumber : seq, source);

    public static MarketEvent DepthIntegrity(DateTimeOffset ts, string symbol, DepthIntegrityEvent integrity, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.Integrity, integrity, seq == 0 ? integrity.SequenceNumber : seq, source);


    public static MarketEvent ResyncRequested(DateTimeOffset ts, string symbol, string reason, string source, string? streamId = null, string? venue = null, long seq = 0)
    {
        var payload = new IntegrityEvent(
            Timestamp: ts,
            Symbol: symbol,
            Severity: IntegritySeverity.Error,
            Description: $"Resync requested: {reason}",
            ErrorCode: 1007,
            SequenceNumber: seq,
            StreamId: streamId,
            Venue: venue);

        return new(ts, symbol, MarketEventType.Integrity, payload, seq, source);
    }
    public static MarketEvent Heartbeat(DateTimeOffset ts, string source)
        => new(ts, "SYSTEM", MarketEventType.Heartbeat, new Contracts.Domain.Events.MarketEventPayload.HeartbeatPayload(), Sequence: 0, Source: source);

    public static MarketEvent HistoricalBar(DateTimeOffset ts, string symbol, HistoricalBar bar, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.HistoricalBar, bar, seq == 0 ? bar.SequenceNumber : seq, source);

    public static MarketEvent AggregateBar(DateTimeOffset ts, string symbol, Domain.Models.AggregateBar bar, string source, long seq = 0)
    {
        var payload = new Contracts.Domain.Models.AggregateBarPayload(
            Symbol: bar.Symbol,
            StartTime: bar.StartTime,
            EndTime: bar.EndTime,
            Open: bar.Open,
            High: bar.High,
            Low: bar.Low,
            Close: bar.Close,
            Volume: bar.Volume,
            Vwap: bar.Vwap,
            TradeCount: bar.TradeCount,
            Timeframe: (Contracts.Domain.Models.AggregateTimeframe)bar.Timeframe,
            Source: bar.Source,
            SequenceNumber: seq == 0 ? bar.SequenceNumber : seq
        )
        {
            ExactVolume = bar.ExactVolume,
            VolumeStatus = bar.VolumeStatus,
            QuoteActivity = bar.QuoteActivity,
            EndTimeDerived = bar.EndTimeDerived,
            VwapUnavailable = bar.VwapUnavailable,
            TradeCountUnavailable = bar.TradeCountUnavailable,
            AccumulatedVolume = bar.AccumulatedVolume,
            ExactAccumulatedVolume = bar.ExactAccumulatedVolume,
            Feed = bar.Feed,
            IsPartial = bar.IsPartial,
            ProviderRevision = bar.ProviderRevision
        };
        return new(ts, symbol, MarketEventType.AggregateBar, payload, seq == 0 ? bar.SequenceNumber : seq, source);
    }

    public static MarketEvent OptionQuote(DateTimeOffset ts, string symbol, Contracts.Domain.Models.OptionQuote quote, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.OptionQuote, quote, seq == 0 ? quote.SequenceNumber : seq, source);

    public static MarketEvent OptionTrade(DateTimeOffset ts, string symbol, Contracts.Domain.Models.OptionTrade trade, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.OptionTrade, trade, seq == 0 ? trade.SequenceNumber : seq, source);

    public static MarketEvent OptionGreeks(DateTimeOffset ts, string symbol, GreeksSnapshot greeks, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.OptionGreeks, greeks, seq == 0 ? greeks.SequenceNumber : seq, source);

    public static MarketEvent OptionChain(DateTimeOffset ts, string underlyingSymbol, OptionChainSnapshot chain, string source, long seq = 0)
        => new(ts, underlyingSymbol, MarketEventType.OptionChain, chain, seq == 0 ? chain.SequenceNumber : seq, source);

    public static MarketEvent OpenInterest(DateTimeOffset ts, string symbol, OpenInterestUpdate oi, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.OpenInterest, oi, seq == 0 ? oi.SequenceNumber : seq, source);

    public static MarketEvent OrderAdd(DateTimeOffset ts, string symbol, Contracts.Domain.Models.OrderAdd order, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.OrderAdd, order, seq == 0 ? order.SequenceNumber : seq, source);

    public static MarketEvent OrderModify(DateTimeOffset ts, string symbol, Contracts.Domain.Models.OrderModify modify, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.OrderModify, modify, seq == 0 ? modify.SequenceNumber : seq, source);

    public static MarketEvent OrderCancel(DateTimeOffset ts, string symbol, Contracts.Domain.Models.OrderCancel cancel, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.OrderCancel, cancel, seq == 0 ? cancel.SequenceNumber : seq, source);

    public static MarketEvent OrderExecute(DateTimeOffset ts, string symbol, Contracts.Domain.Models.OrderExecute execute, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.OrderExecute, execute, seq == 0 ? execute.SequenceNumber : seq, source);

    public static MarketEvent OrderReplace(DateTimeOffset ts, string symbol, Contracts.Domain.Models.OrderReplace replace, string source, long seq = 0)
        => new(ts, symbol, MarketEventType.OrderReplace, replace, seq == 0 ? replace.SequenceNumber : seq, source);

    /// <summary>
    /// Stamps the event with wall-clock and monotonic receive timestamps.
    /// Call this at the earliest point when the event enters the system. Inside a
    /// <see cref="ReceiveTimeScope"/> the time is when the provider's message arrived.
    /// </summary>
    public MarketEvent StampReceiveTime(DateTimeOffset? exchangeTs = null)
    {
        var (receivedAt, monotonic) = ReceiveTimeScope.Stamp();
        return this with
        {
            ReceivedAtUtc = receivedAt,
            ReceivedAtMonotonic = monotonic,
            ExchangeTimestamp = exchangeTs ?? ExchangeTimestamp
        };
    }

    /// <summary>
    /// Returns the effective symbol for downstream consumers: <see cref="CanonicalSymbol"/>
    /// when available, otherwise the raw <see cref="Symbol"/>.
    /// Use this property in storage paths, dedup keys, metrics labels, and quality monitoring
    /// to ensure consistent behavior regardless of canonicalization state.
    /// </summary>
    public string EffectiveSymbol => CanonicalSymbol ?? Symbol;

    /// <summary>
    /// Stamps the event with trace context captured at ingress so downstream sinks,
    /// logs, and dead-letter flows can correlate records without relying on ambient Activity state.
    /// </summary>
    public MarketEvent StampTraceContext(ActivityContext parentContext)
        => parentContext.TraceId == default
            ? this
            : this with
            {
                TraceId = parentContext.TraceId.ToString(),
                ParentSpanId = parentContext.SpanId.ToString()
            };

    /// <summary>
    /// Computes the estimated end-to-end latency in milliseconds using monotonic clock,
    /// or falls back to wall-clock difference if monotonic data is unavailable.
    /// </summary>
    public double? EstimatedLatencyMs
    {
        get
        {
            if (ReceivedAtMonotonic > 0 && ExchangeTimestamp.HasValue)
            {
                // Wall-clock difference as best-effort (cross-machine clocks are unreliable)
                return (ReceivedAtUtc - ExchangeTimestamp.Value).TotalMilliseconds;
            }
            return null;
        }
    }
}
