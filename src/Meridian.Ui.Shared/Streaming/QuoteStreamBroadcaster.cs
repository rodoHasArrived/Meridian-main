using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Meridian.Contracts.Api;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Streaming;

/// <summary>
/// Event-driven quote fan-out. A thin quote-typed configuration of <see cref="StreamBroadcaster{T}"/>:
/// woken by the collector via <see cref="NotifyQuoteChanged"/>, it rebuilds each active topic's
/// snapshot on the shared coalescing loop (latest-wins) and pushes it to every subscriber of that
/// topic. One snapshot build is shared across all subscribers of a topic, and the market-data storage
/// hot path is untouched: <see cref="NotifyQuoteChanged"/> only sets a wake signal.
/// </summary>
public sealed class QuoteStreamBroadcaster : IQuoteStreamBroadcaster, IAsyncDisposable
{
    private readonly StreamBroadcaster<QuotesSnapshotResponse> _engine;

    public QuoteStreamBroadcaster(IServiceProvider services, StreamConnectionRegistry registry, QuoteStreamOptions options)
        : this(services, registry, options, static (provider, topic) =>
            LiveDataEndpoints.TryBuildQuotesSnapshotResponse(provider, topic.SymbolFilter, topic.DetailSymbol))
    {
    }

    /// <summary>Test seam: inject a quotes-only snapshot builder so tests don't need the full DI graph.</summary>
    internal QuoteStreamBroadcaster(
        IServiceProvider services,
        StreamConnectionRegistry registry,
        QuoteStreamOptions options,
        Func<IServiceProvider, string?, QuotesSnapshotResponse?> snapshotFactory)
        : this(services, registry, options, (provider, topic) => snapshotFactory(provider, topic.SymbolFilter))
    {
        ArgumentNullException.ThrowIfNull(snapshotFactory);
    }

    /// <summary>Test seam: inject a builder that reads the whole topic, including its detail symbol.</summary>
    internal QuoteStreamBroadcaster(
        IServiceProvider services,
        StreamConnectionRegistry registry,
        QuoteStreamOptions options,
        Func<IServiceProvider, StreamTopic, QuotesSnapshotResponse?> snapshotFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(snapshotFactory);

        _engine = new StreamBroadcaster<QuotesSnapshotResponse>(
            registry,
            topic => snapshotFactory(services, topic),
            QuotesSnapshotResponseComparer.Instance,
            options.CoalesceIntervalMs,
            options.SubscriberChannelCapacity,
            // A detail topic exists per symbol set and selected symbol, and its last payload holds
            // that symbol's trades and book. Drop it when the last subscriber leaves.
            evictEmptyTopics: true,
            logger: services.GetService<ILoggerFactory>()?.CreateLogger<QuoteStreamBroadcaster>());
    }

    /// <inheritdoc />
    public void NotifyQuoteChanged(string symbol) => _engine.WakeAll();

    /// <inheritdoc />
    public void NotifyTradeChanged(string symbol) => _engine.WakeAll();

    /// <inheritdoc />
    public void NotifyDepthChanged(string symbol) => _engine.WakeAll();

    /// <inheritdoc />
    public QuoteStreamSubscription? TrySubscribe(StreamTopic topic, string sessionId)
    {
        var subscription = _engine.TrySubscribe(topic, sessionId);
        return subscription is null
            ? null
            : new QuoteStreamSubscription(subscription.Reader, subscription.DisposeAsync);
    }

    /// <summary>Test hook: drive one coalesced fan-out round without waiting for the loop timer.</summary>
    internal void PublishPending() => _engine.PublishPending();

    public ValueTask DisposeAsync() => _engine.DisposeAsync();

    /// <summary>Test hook: number of live topic states.</summary>
    internal int ActiveTopicCount => _engine.ActiveTopicCount;

    /// <summary>
    /// Coalesce comparison for quote snapshots: two snapshots are equal when their quote rows and
    /// their selected-symbol detail are equal, so a change to only an envelope timestamp does not
    /// force a push (parity with the prior per-connection <c>QuoteRowsEqual</c> diff).
    /// </summary>
    private sealed class QuotesSnapshotResponseComparer : IEqualityComparer<QuotesSnapshotResponse>
    {
        public static readonly QuotesSnapshotResponseComparer Instance = new();

        public bool Equals(QuotesSnapshotResponse? x, QuotesSnapshotResponse? y)
        {
            var previous = x?.Quotes;
            var current = y?.Quotes;
            if (previous is null || current is null)
            {
                return previous is null && current is null;
            }

            if (previous.Count != current.Count)
            {
                return false;
            }

            for (var i = 0; i < current.Count; i++)
            {
                // Null-safe element comparison (records are reference types).
                if (!EqualityComparer<QuotesSnapshotItem>.Default.Equals(current[i], previous[i]))
                {
                    return false;
                }
            }

            return DetailEquals(x!.Detail, y!.Detail);
        }

        // The list members compare by reference inside a record, so their items are compared here.
        private static bool DetailEquals(MarketDetailSnapshot? previous, MarketDetailSnapshot? current)
        {
            if (previous is null || current is null)
            {
                return previous is null && current is null;
            }

            return string.Equals(previous.Symbol, current.Symbol, StringComparison.Ordinal)
                && Equals(previous.Quote.Quote, current.Quote.Quote)
                && BookEquals(previous.OrderBook, current.OrderBook)
                && previous.Trades.Trades.SequenceEqual(current.Trades.Trades);
        }

        private static bool BookEquals(OrderBookResponse previous, OrderBookResponse current)
        {
            // An absent book is stamped with the read time, which is not a change to the book.
            var hasBook = previous.Bids.Count + previous.Asks.Count > 0;
            return (!hasBook || previous.Timestamp == current.Timestamp)
                && previous.SequenceNumber == current.SequenceNumber
                && previous.IsStale == current.IsStale
                && string.Equals(previous.MarketState, current.MarketState, StringComparison.Ordinal)
                && string.Equals(previous.StreamId, current.StreamId, StringComparison.Ordinal)
                && string.Equals(previous.Venue, current.Venue, StringComparison.Ordinal)
                && previous.Bids.SequenceEqual(current.Bids)
                && previous.Asks.SequenceEqual(current.Asks);
        }

        public int GetHashCode(QuotesSnapshotResponse obj) => obj.Quotes?.Count ?? 0;
    }
}
