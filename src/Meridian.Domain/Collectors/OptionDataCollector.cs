using System.Collections.Concurrent;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Domain.Telemetry;
using Meridian.Infrastructure.Contracts;

namespace Meridian.Domain.Collectors;

/// <summary>
/// Captures option quotes, trades, greeks, and chain snapshots,
/// maintains per-contract state, and emits unified MarketEvents.
/// </summary>
[ImplementsAdr("ADR-001", "Option data collector implementing domain event publication")]
[ImplementsAdr("ADR-006", "Polymorphic MarketEvent payloads for option data types")]
public sealed class OptionDataCollector
{
    private readonly IMarketEventPublisher _publisher;

    private readonly ConcurrentDictionary<OptionContractKey, OptionQuote> _latestQuotes = new();

    private readonly ConcurrentDictionary<OptionContractKey, GreeksSnapshot> _latestGreeks = new();

    private readonly ConcurrentDictionary<OptionChainKey, CachedOptionChain> _latestChains = new();

    private readonly ConcurrentDictionary<OptionContractKey, OpenInterestUpdate> _latestOpenInterest = new();

    private readonly ConcurrentDictionary<OptionContractKey, RecentOptionTradeRing> _recentTrades = new();

    private readonly ConcurrentDictionary<string, long> _quoteSeq =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Maximum number of recent option trades to retain per contract.
    /// </summary>
    private const int MaxRecentTrades = 100;

    public OptionDataCollector(IMarketEventPublisher publisher)
    {
        _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
    }

    /// <summary>
    /// Processes an incoming option quote and emits an OptionQuote market event.
    /// </summary>
    public void OnOptionQuote(OptionQuote quote)
    {
        if (quote is null)
            throw new ArgumentNullException(nameof(quote));

        using var ingressActivity = MarketEventIngressTracing.StartCollectorActivity("option-collector", "option-quote", quote.Symbol);
        var key = BuildContractKey(quote.Contract);
        _latestQuotes.AddOrUpdate(key, quote, (_, current) => LatestComparableQuote(current, quote));

        _publisher.TryPublish(MarketEvent.OptionQuote(quote.Timestamp, quote.Symbol, quote, quote.Source));
    }

    /// <summary>
    /// Processes an incoming option trade and emits an OptionTrade market event.
    /// </summary>
    public void OnOptionTrade(OptionTrade trade)
    {
        if (trade is null)
            throw new ArgumentNullException(nameof(trade));

        using var ingressActivity = MarketEventIngressTracing.StartCollectorActivity("option-collector", "option-trade", trade.Symbol);
        var key = BuildContractKey(trade.Contract);

        var ring = _recentTrades.GetOrAdd(key, _ => new RecentOptionTradeRing(MaxRecentTrades));
        ring.Add(trade);

        _publisher.TryPublish(MarketEvent.OptionTrade(trade.Timestamp, trade.Symbol, trade, trade.Source));
    }

    /// <summary>
    /// Processes an incoming greeks snapshot and emits an OptionGreeks market event.
    /// </summary>
    public void OnGreeksUpdate(GreeksSnapshot greeks)
    {
        if (greeks is null)
            throw new ArgumentNullException(nameof(greeks));

        using var ingressActivity = MarketEventIngressTracing.StartCollectorActivity("option-collector", "option-greeks", greeks.Symbol);
        var key = BuildContractKey(greeks.Contract);
        _latestGreeks[key] = greeks;

        _publisher.TryPublish(MarketEvent.OptionGreeks(greeks.Timestamp, greeks.Symbol, greeks, greeks.Source));
    }

    /// <summary>
    /// Processes an incoming option chain snapshot and emits an OptionChain market event.
    /// </summary>
    public void OnChainSnapshot(OptionChainSnapshot chain, int? strikeRange = null)
    {
        if (chain is null)
            throw new ArgumentNullException(nameof(chain));

        using var ingressActivity = MarketEventIngressTracing.StartCollectorActivity("option-collector", "option-chain", chain.UnderlyingSymbol);
        var key = BuildChainKey(chain.UnderlyingSymbol, chain.Expiration);
        _latestChains[key] = new(chain, strikeRange);

        _publisher.TryPublish(MarketEvent.OptionChain(chain.Timestamp, chain.UnderlyingSymbol, chain, chain.Source));
    }

    /// <summary>
    /// Processes an incoming open interest update and emits an OpenInterest market event.
    /// </summary>
    public void OnOpenInterestUpdate(OpenInterestUpdate update)
    {
        if (update is null)
            throw new ArgumentNullException(nameof(update));

        using var ingressActivity = MarketEventIngressTracing.StartCollectorActivity("option-collector", "option-open-interest", update.Symbol);
        var key = BuildContractKey(update.Contract);
        _latestOpenInterest[key] = update;

        _publisher.TryPublish(MarketEvent.OpenInterest(update.Timestamp, update.Symbol, update, update.Source));
    }

    /// <summary>
    /// Returns the latest option quote for a contract, or null if none recorded.
    /// </summary>
    public OptionQuote? GetLatestQuote(OptionContractSpec contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var key = BuildContractKey(contract);
        return _latestQuotes.TryGetValue(key, out var quote) ? quote : null;
    }

    /// <summary>
    /// Returns the latest greeks snapshot for a contract, or null if none recorded.
    /// </summary>
    public GreeksSnapshot? GetLatestGreeks(OptionContractSpec contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var key = BuildContractKey(contract);
        return _latestGreeks.TryGetValue(key, out var greeks) ? greeks : null;
    }

    /// <summary>
    /// Returns the latest option chain snapshot only when its requested strike range agrees.
    /// A narrow retained chain cannot establish coverage for a wider or unbounded request.
    /// </summary>
    public OptionChainSnapshot? GetLatestChain(string underlyingSymbol, DateOnly expiration, int? strikeRange = null)
    {
        var key = BuildChainKey(underlyingSymbol, expiration);
        return _latestChains.TryGetValue(key, out var chain) && chain.StrikeRange == strikeRange
            ? chain.Snapshot : null;
    }

    /// <summary>
    /// Returns all cached chain snapshots for an underlying symbol.
    /// </summary>
    public IReadOnlyList<OptionChainSnapshot> GetChainsForUnderlying(string underlyingSymbol)
    {
        if (string.IsNullOrWhiteSpace(underlyingSymbol))
            return Array.Empty<OptionChainSnapshot>();

        var result = new List<OptionChainSnapshot>();

        foreach (var kvp in _latestChains)
        {
            if (string.Equals(kvp.Key.Underlying, underlyingSymbol, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(kvp.Value.Snapshot);
            }
        }

        return result;
    }

    /// <summary>
    /// Returns the latest open interest update for a contract, or null if none recorded.
    /// </summary>
    public OpenInterestUpdate? GetLatestOpenInterest(OptionContractSpec contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var key = BuildContractKey(contract);
        return _latestOpenInterest.TryGetValue(key, out var oi) ? oi : null;
    }

    /// <summary>
    /// Returns recent option trades for a contract, newest first.
    /// </summary>
    public IReadOnlyList<OptionTrade> GetRecentTrades(OptionContractSpec contract, int limit = 50)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var key = BuildContractKey(contract);
        if (!_recentTrades.TryGetValue(key, out var ring))
            return Array.Empty<OptionTrade>();
        return ring.GetRecent(Math.Min(limit, MaxRecentTrades));
    }

    /// <summary>
    /// Returns all option quotes for a given underlying symbol.
    /// </summary>
    public IReadOnlyList<OptionQuote> GetQuotesForUnderlying(string underlyingSymbol)
    {
        if (string.IsNullOrWhiteSpace(underlyingSymbol))
            return Array.Empty<OptionQuote>();

        var result = new List<OptionQuote>();
        foreach (var kvp in _latestQuotes)
        {
            if (string.Equals(kvp.Value.Contract.UnderlyingSymbol, underlyingSymbol, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(kvp.Value);
            }
        }

        return result;
    }

    /// <summary>
    /// Returns all underlying symbols that have active option data.
    /// </summary>
    public IReadOnlyList<string> GetTrackedUnderlyings()
    {
        var underlyings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kvp in _latestQuotes)
            underlyings.Add(kvp.Value.Contract.UnderlyingSymbol);

        foreach (var kvp in _latestChains)
            underlyings.Add(kvp.Value.Snapshot.UnderlyingSymbol);

        return underlyings.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Returns a summary snapshot of all option data currently held.
    /// </summary>
    public OptionDataSummary GetSummary()
    {
        return new OptionDataSummary(
            TrackedContracts: _latestQuotes.Count,
            TrackedChains: _latestChains.Count,
            TrackedUnderlyings: GetTrackedUnderlyings().Count,
            ContractsWithGreeks: _latestGreeks.Count,
            ContractsWithOpenInterest: _latestOpenInterest.Count,
            Timestamp: DateTimeOffset.UtcNow);
    }

    private static OptionContractKey BuildContractKey(OptionContractSpec contract) => new(
        contract.UnderlyingSymbol.ToUpperInvariant(), contract.Expiration, contract.Right, contract.Strike,
        contract.Style, contract.Multiplier, contract.Exchange.ToUpperInvariant(), contract.Currency.ToUpperInvariant(),
        contract.OccSymbol?.ToUpperInvariant(), contract.InstrumentType);

    private static OptionQuote LatestComparableQuote(OptionQuote current, OptionQuote incoming)
    {
        // Provider selection remains the routing service's decision. Only observations with the
        // same declared source/feed are time-comparable; arrival cannot upgrade their source time.
        if (!string.Equals(current.Source, incoming.Source, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(current.Observation?.Quote.Feed, incoming.Observation?.Quote.Feed, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(current.Observation?.Quote.Timeframe, incoming.Observation?.Quote.Timeframe, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(current.Observation?.Provenance.FeedLabel, incoming.Observation?.Provenance.FeedLabel, StringComparison.Ordinal))
            return incoming;

        if (current.Observation?.Quote.TimestampNanoseconds is { } currentNanoseconds
            && incoming.Observation?.Quote.TimestampNanoseconds is { } incomingNanoseconds)
            return incomingNanoseconds > currentNanoseconds ? incoming : current;

        var currentTime = current.Observation is null ? current.Timestamp : current.Observation.Quote.SourceTimestamp;
        var incomingTime = incoming.Observation is null ? incoming.Timestamp : incoming.Observation.Quote.SourceTimestamp;
        // Equal source times cannot order competing values. Retain the earlier accepted cache
        // entry, while OnOptionQuote still publishes the original event for inspection.
        return currentTime is { } retained && incomingTime is { } candidate && candidate <= retained
            ? current : incoming;
    }

    private sealed record OptionContractKey(string Underlying, DateOnly Expiration, OptionRight Right,
        decimal Strike, OptionStyle Style, ushort Multiplier, string Exchange, string Currency,
        string? NativeSymbol, InstrumentType InstrumentType);

    private sealed record CachedOptionChain(OptionChainSnapshot Snapshot, int? StrikeRange);

    private sealed record OptionChainKey(string Underlying, DateOnly Expiration);

    private static OptionChainKey BuildChainKey(string underlyingSymbol, DateOnly expiration)
        => new(underlyingSymbol.ToUpperInvariant(), expiration);

    /// <summary>
    /// Thread-safe fixed-capacity ring buffer for recent option trades.
    /// </summary>
    private sealed class RecentOptionTradeRing
    {
        private readonly OptionTrade[] _buffer;
        private readonly object _sync = new();
        private int _head;
        private int _count;

        public RecentOptionTradeRing(int capacity) => _buffer = new OptionTrade[capacity];

        public void Add(OptionTrade trade)
        {
            lock (_sync)
            {
                _buffer[_head] = trade;
                _head = (_head + 1) % _buffer.Length;
                if (_count < _buffer.Length)
                    _count++;
            }
        }

        public IReadOnlyList<OptionTrade> GetRecent(int limit)
        {
            lock (_sync)
            {
                // A non-positive limit (e.g. ?limit=-1 from the API) returns nothing rather
                // than sizing a negative array.
                var take = Math.Clamp(limit, 0, _count);
                var result = new OptionTrade[take];
                for (int i = 0; i < take; i++)
                {
                    var idx = (_head - 1 - i + _buffer.Length) % _buffer.Length;
                    result[i] = _buffer[idx];
                }
                return result;
            }
        }
    }
}

/// <summary>
/// Summary of option data currently held by the collector.
/// </summary>
public sealed record OptionDataSummary(
    int TrackedContracts,
    int TrackedChains,
    int TrackedUnderlyings,
    int ContractsWithGreeks,
    int ContractsWithOpenInterest,
    DateTimeOffset Timestamp
);
