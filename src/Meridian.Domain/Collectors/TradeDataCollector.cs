using System.Collections.Concurrent;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Domain.Models;
using Meridian.Domain.Telemetry;

namespace Meridian.Domain.Collectors;

/// <summary>
/// Captures tick-by-tick trades, maintains rolling order-flow statistics,
/// and emits unified MarketEvents with strongly-typed payloads.
/// </summary>
public sealed partial class TradeDataCollector
{
    private readonly IMarketEventPublisher _publisher;
    private readonly IQuoteUpdateNotifier _updates;
    private readonly IQuoteStateStore? _quotes;
    private readonly SessionStatsCollector? _sessionStats;

    /// <summary>
    /// Typed key that combines symbol, stream, and venue for per-stream continuity tracking.
    /// Using strongly-typed components prevents accidental construction from unrelated strings.
    /// Venue is normalized to uppercase to preserve case-insensitive semantics across sources.
    /// </summary>
    private readonly record struct StreamKey
    {
        public SymbolId Symbol { get; }
        public string? StreamId { get; }
        public string? Venue { get; }
        public DateOnly? SequenceSessionDate { get; }

        public StreamKey(
            SymbolId symbol,
            string? streamId,
            string? venue,
            DateOnly? sequenceSessionDate = null)
        {
            Symbol = symbol;
            StreamId = streamId;
            Venue = venue is null ? null : venue.ToUpperInvariant();
            SequenceSessionDate = sequenceSessionDate;
        }
    }
    // Per-stream rolling state. Providers can explicitly override the state scope when their
    // published trade identity or venue is narrower than the documented sequence domain.
    private readonly ConcurrentDictionary<StreamKey, SymbolTradeState> _stateBySymbol = new();

    // Per-symbol recent trade ring buffer (capped at MaxRecentTrades)
    private readonly ConcurrentDictionary<SymbolId, RecentTradeRing> _recentTrades = new();

    /// <summary>
    /// Maximum allowed length for a symbol. Covers most instrument types including options and futures.
    /// </summary>
    private const int MaxSymbolLength = 50;

    /// <summary>
    /// Maximum number of recent trades to retain per symbol for API access.
    /// </summary>
    private const int MaxRecentTrades = 200;
    private static readonly TimeSpan QuoteFreshnessThreshold = TimeSpan.FromMilliseconds(250);

    private readonly TimeSpan[] _rollingWindows =
    [
        // This queue backs the published ten-second statistic only. Dequeuing it
        // when a shorter interval expired used to strand volume in the ten-second sum.
        OrderFlowStatistics.Window
    ];

    public TradeDataCollector(
        IMarketEventPublisher publisher,
        IQuoteStateStore? quotes = null,
        SessionStatsCollector? sessionStats = null,
        IQuoteUpdateNotifier? updates = null)
    {
        _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
        _quotes = quotes;
        _sessionStats = sessionStats;
        _updates = updates ?? NullQuoteUpdateNotifier.Instance;
    }

    /// <summary>
    /// Validates a symbol format. Valid symbols contain only alphanumeric characters,
    /// dots, hyphens, underscores, colons, or slashes.
    /// </summary>
    /// <param name="symbol">The symbol to validate.</param>
    /// <param name="reason">When validation fails, contains the reason.</param>
    /// <returns>True if valid, false otherwise.</returns>
    private static bool IsValidSymbolFormat(string symbol, out string reason)
    {
        reason = string.Empty;

        if (symbol.Length > MaxSymbolLength)
        {
            reason = $"exceeds maximum length of {MaxSymbolLength} characters";
            return false;
        }

        foreach (char c in symbol)
        {
            if (!char.IsLetterOrDigit(c) && c != '.' && c != '-' && c != '_' && c != ':' && c != '/')
            {
                reason = $"contains invalid character '{c}'";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Entry point from router/adapter layer.
    /// Performs sequence continuity checks, emits Integrity events on anomalies,
    /// emits Trade + OrderFlow events on accepted updates.
    /// </summary>
    public void OnTrade(MarketTradeUpdate update) => TryOnTrade(update);

    /// <summary>Do not reserve a reconnect key on the adapter until the primary publisher accepts the print.</summary>
    public bool TryOnTrade(MarketTradeUpdate update)
    {
        if (update is null)
            throw new ArgumentNullException(nameof(update));
        if (string.IsNullOrWhiteSpace(update.Symbol))
            return false;

        var symbol = update.Symbol;
        using var publishActivity = MarketEventIngressTracing.StartCollectorActivity("trade-collector", "trade", symbol);

        // -------- Provenance validation --------
        // The collector is a shared singleton serving every active adapter, so provenance
        // must arrive per event. A sourceless update is rejected loudly rather than being
        // silently attributed to a default vendor; the integrity event itself carries the
        // honest UNKNOWN sentinel because no provider identity exists to stamp.
        if (MarketDataSources.IsMissing(update.Source))
        {
            var integrity = IntegrityEvent.MissingSource(
                update.Timestamp,
                symbol,
                "trade",
                update.SequenceNumber,
                update.StreamId,
                update.Venue);

            _publisher.TryPublish(MarketEvent.Integrity(update.Timestamp, symbol, integrity, MarketDataSources.Unknown));
            return false;
        }

        var source = update.Source!;

        // -------- Symbol format validation --------
        if (!IsValidSymbolFormat(symbol, out var symbolValidationReason))
        {
            var integrity = IntegrityEvent.InvalidSymbol(
                update.Timestamp,
                symbol,
                symbolValidationReason,
                update.SequenceNumber,
                update.StreamId,
                update.Venue);

            _publisher.TryPublish(MarketEvent.Integrity(update.Timestamp, symbol, integrity, source));
            return false;
        }

        // -------- SequenceNumber bounds validation --------
        var seq = update.SequenceNumber;
        if (seq < 0)
        {
            var integrity = IntegrityEvent.InvalidSequenceNumber(
                update.Timestamp,
                symbol,
                seq,
                "sequence number must be non-negative",
                update.StreamId,
                update.Venue);

            _publisher.TryPublish(MarketEvent.Integrity(update.Timestamp, symbol, integrity, source));
            return false;
        }

        var symbolId = new SymbolId(symbol);
        var view = _active.GetOrAdd(symbolId, static _ => new());
        bool admitted;
        lock (view)
            admitted = AdmitTrade(update, source, symbolId, view);
        if (admitted)
            NotifyTradeChanged(symbol);
        return admitted;
    }

    // Fan-out signal for out-of-band consumers (UI market stream). A faulty notifier must
    // never surface on the ingestion path.
    private void NotifyTradeChanged(string symbol)
    {
        try
        {
            _updates.NotifyTradeChanged(symbol);
        }
        catch (Exception)
        {
            // Best effort: ingestion must never fail on a UI-streaming concern.
        }
    }

    // Caller holds the symbol lock until publication and AcceptSequence. A
    // rejected publication must remain retryable under the same source number.
    private bool CheckSequence(SymbolTradeState state, DateTimeOffset time, string symbol,
        string source, long sequence, string? streamId, string? venue, bool contiguous)
    {
        var check = state.CheckSequence(sequence);
        if (check.IsOutOfOrder)
        {
            var integrity = IntegrityEvent.OutOfOrder(time, symbol, check.Last, sequence, streamId, venue);
            _publisher.TryPublish(MarketEvent.Integrity(time, symbol, integrity, source));
            return false;
        }
        // Sparse ticker sequences such as Polygon q can jump without a gap.
        if (check.IsGap && contiguous)
        {
            var integrity = IntegrityEvent.SequenceGap(time, symbol, check.Expected, sequence, streamId, venue);
            _publisher.TryPublish(MarketEvent.Integrity(time, symbol, integrity, source));
        }
        return true;
    }

    private bool AdmitTrade(MarketTradeUpdate update, string source, SymbolId symbolId, ActiveView view)
    {
        var symbol = update.Symbol;
        var seq = update.SequenceNumber;
        var amendable = source == MarketDataSources.Alpaca && update.Origin is { TradeId: not null } native &&
            UsEquityTradeDate.IsAlpacaStockFeed(native.Feed);
        var state = amendable ? null : _stateBySymbol.GetOrAdd(BuildSequenceStreamKey(symbolId, update),
            _ => new SymbolTradeState(_rollingWindows));

        // -------- Integrity / continuity --------
        // Rules:
        //  - A SequenceNumber of 0 means the provider does not sequence this stream
        //    (repo convention shared with MarketDepthCollector and the quality monitors):
        //    continuity checks are skipped and no sequence is fabricated.
        //  - Otherwise SequenceNumber must be strictly increasing per symbol stream.
        //  - If we detect out-of-order or gap, emit IntegrityEvent.
        //  - For gaps, we still accept the trade (configurable), but flag IsStale in stats.
        //  - For out-of-order or duplicates, we reject the trade (do not advance stats).

        if (seq > 0 && state is not null && !CheckSequence(state, update.Timestamp, symbol, source,
            seq, update.StreamId, update.Venue, update.SequenceIsContiguous))
            return false;

        // -------- Aggressor inference (optional) --------
        // If upstream cannot classify aggressor, infer from the quote prevailing at the trade:
        //  - Price >= Ask => Buy
        //  - Price <= Bid => Sell
        //  - Otherwise Unknown
        // The quote must come from the same provider as the trade (another feed's book can sit
        // at different prices) and must be at or before the trade, no older than the freshness
        // threshold: a quote stamped after the trade may already reflect it, so it is not the
        // prevailing quote. Crypto quotes can also be specific to a single venue.
        var aggressor = update.Aggressor;
        if (aggressor == AggressorSide.Unknown
            && !update.SkipQuoteInference
            && _quotes != null
            && _quotes.TryGetFromSource(symbol, source, out var bbo)
            && bbo != null
            && update.Origin?.Feed == bbo.Origin?.Feed
            && (bbo.Origin?.SizeUnit != Meridian.Contracts.Domain.Models.QuoteSizeUnit.BaseAsset ||
                update.Origin?.Exchange is { } venue && bbo.Origin.BidExchange?.Id == venue.Id && bbo.Origin.AskExchange?.Id == venue.Id))
        {
            // A fresh quote by SIP time can still be newer than the actual execution.
            // A crossed or locked book cannot distinguish the two initiating sides.
            var executedAt = update.Origin?.ParticipantTime ?? update.Timestamp;
            var quoteAge = executedAt - bbo.Timestamp;
            // At either boundary the last two digits can put the quote outside the
            // window. Never apply the report clock's remainder to a participant clock.
            var tradeNs = update.Origin?.ParticipantTime is null ? update.Origin?.NanosecondRemainder ?? 0 : 0;
            var quoteNs = bbo.Origin?.NanosecondRemainder ?? 0;
            if (executedAt <= update.Timestamp
                && (quoteAge > TimeSpan.Zero || quoteAge == TimeSpan.Zero && quoteNs <= tradeNs)
                && (quoteAge < QuoteFreshnessThreshold || quoteAge == QuoteFreshnessThreshold && quoteNs >= tradeNs)
                && (bbo.AskPrice == 0m || bbo.BidPrice < bbo.AskPrice))
            {
                if (bbo.AskPrice > 0m && update.Price >= bbo.AskPrice)
                    aggressor = AggressorSide.Buy;
                else if (bbo.BidPrice > 0m && update.Price <= bbo.BidPrice)
                    aggressor = AggressorSide.Sell;
            }
        }

        // -------- Trade record --------
        var trade = new Trade(
            Timestamp: update.Timestamp,
            Symbol: symbol,
            Price: update.Price,
            Size: update.Size,
            Aggressor: aggressor,
            SequenceNumber: seq,
            StreamId: update.StreamId,
            Venue: update.Venue,
            RawConditions: update.RawConditions)
        {
            ExactSize = update.ExactSize,
            ArrivalId = update.ArrivalId,
            Origin = update.Origin
        };

        if (state is null)
            return RecordAmendableTrade(symbolId, trade, source, view);
        if (!PublishOriginal(trade, source))
            return false;
        if (seq > 0)
            state.AcceptSequence(seq);
        if (SelectView(view, symbolId, trade, source))
            PublishEffectiveTrade(trade, source, state, update.SequenceSessionDate);
        return true;
    }

    /// <summary>Keep the announcement off the execution tape and out of order flow and marks.</summary>
    public void PublishPriceReport(string source, EquityPriceReport report)
    {
        if (!IsValidSymbolFormat(report.Symbol, out _) || MarketDataSources.IsMissing(source))
            throw new ArgumentException("Invalid equity price report source or symbol.");
        var symbol = new SymbolId(report.Symbol);
        var view = _active.GetOrAdd(symbol, static _ => new());
        lock (view)
        {
            var sequence = report.SequenceNumber ?? 0;
            SymbolTradeState? state = null;
            // Massive's stock sequence covers every trade-channel publication
            // for that ticker and trading date, across IDs and venues.
            if (source == MarketDataSources.Polygon && report.Origin is { } origin && sequence > 0)
            {
                var key = BuildStreamKey(symbol, MarketDataSources.Polygon, null, origin.TradingDate);
                state = _stateBySymbol.GetOrAdd(key, _ => new SymbolTradeState(_rollingWindows));
                if (!CheckSequence(state, report.Timestamp, report.Symbol, source, sequence,
                    report.NativeId, report.Venue, contiguous: false))
                    return;
            }
            var item = new MarketEvent(report.Timestamp, report.Symbol, MarketEventType.EquityPriceReport,
                report, sequence, source).StampReceiveTime(exchangeTs: report.Origin?.ParticipantTime ?? report.Timestamp);
            if (_publisher.TryPublish(item))
                state?.AcceptSequence(sequence);
            else
                RejectObservation(source, "unpublished-price-report", report.Symbol);
        }
    }

    private bool PublishOriginal(Trade trade, string source) =>
        _publisher.TryPublish(MarketEvent.Trade(trade.Timestamp, trade.Symbol, trade, source)
            .StampReceiveTime(exchangeTs: trade.Origin?.ParticipantTime ?? trade.Timestamp));

    private void PublishEffectiveTrade(Trade trade, string source, SymbolTradeState state, DateOnly? tradeDate)
    {
        var symbol = trade.Symbol;
        var symbolId = new SymbolId(symbol);
        var view = _active[symbolId];
        view.State = state;
        var stats = state.RegisterTradeAndBuildStats(trade, view.Last, symbol, trade.SequenceNumber, trade.StreamId, trade.Venue);
        _recentTrades.GetOrAdd(symbolId, _ => new RecentTradeRing(MaxRecentTrades)).Add(trade);
        _sessionStats?.OnTrade(symbol, trade.Price, trade.Quantity, trade.Timestamp, tradeDate);
        PublishOrderFlow(stats, source, trade.Origin is not null || trade.ExactSize.HasValue || trade.ArrivalId is not null ? trade.NativeIdentity() : null);
    }

    private void PublishOrderFlow(OrderFlowStatistics stats, string source, string? causeId)
    {
        if (causeId is not null)
            stats = stats with { CauseId = causeId };
        _publisher.TryPublish(MarketEvent.OrderFlow(stats.Timestamp, stats.Symbol, stats, source).StampReceiveTime());
    }

    /// <summary>
    /// Returns the most recent trades for a symbol (newest first), up to <paramref name="limit"/>.
    /// Returns an empty list if no trades have been recorded for the symbol.
    /// </summary>
    public IReadOnlyList<Trade> GetRecentTrades(string symbol, int limit = 50)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return Array.Empty<Trade>();
        var key = new SymbolId(symbol);
        if (!_recentTrades.TryGetValue(key, out var ring))
            return Array.Empty<Trade>();
        return ring.GetRecent(Math.Min(limit, MaxRecentTrades));
    }

    /// <summary>
    /// Read the last trade and its session under the same lock as a feed handoff.
    /// A quote can already have moved to a different feed while the tape has not.
    /// </summary>
    public (Trade? Last, SessionStats? Session) GetQuoteContext(BboQuotePayload quote, SessionStatsCollector? fallback = null)
    {
        ArgumentNullException.ThrowIfNull(quote);
        var sessions = _sessionStats ?? fallback;
        if (!_active.TryGetValue(new SymbolId(quote.Symbol), out var view))
            return (null, quote.Origin is null ? sessions?.TryGet(quote.Symbol) : null);

        lock (view)
        {
            var feed = quote.Origin?.Feed;
            if (view.Owner?.Feed != feed)
                return default;
            var last = GetRecentTrades(quote.Symbol, 1).FirstOrDefault();
            if (last?.Origin?.Feed != feed)
                return default;
            var session = sessions?.TryGet(quote.Symbol);
            // A quote can be the first observation of the next trading date.
            // Keep the timestamped last sale, but do not carry its open or VWAP
            // into the new book while waiting for the first print.
            if (session is not null && last?.Origin is { } origin &&
                (session.SessionDate != origin.TradingDate ||
                 !TradeSession.CoversQuote(view.Owner?.Source, origin, quote.Timestamp)))
                session = null;
            return (last, session);
        }
    }

    /// <summary>
    /// Returns the current rolling order-flow statistics for a symbol, or null if no trades recorded.
    /// </summary>
    public OrderFlowStatistics? GetOrderFlowSnapshot(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return null;
        var symbolId = new SymbolId(symbol);
        if (!_active.TryGetValue(symbolId, out var view))
            return null;
        lock (view)
        {
            return view.State?.BuildOrderFlowStats(DateTimeOffset.UtcNow, symbol,
                view.State.GetLastSequenceNumber(), streamId: view.Owner?.Feed, venue: null);
        }
    }

    /// <summary>
    /// Returns all symbols that currently have trade data.
    /// </summary>
    public IReadOnlyList<string> GetTrackedSymbols()
        => _stateBySymbol.Keys
            .Select(k => k.Symbol.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static StreamKey BuildStreamKey(
        SymbolId symbol,
        string? streamId,
        string? venue,
        DateOnly? sequenceSessionDate = null)
        => new(symbol, streamId, venue, sequenceSessionDate);

    private static StreamKey BuildSequenceStreamKey(SymbolId symbol, MarketTradeUpdate update)
        => string.IsNullOrWhiteSpace(update.SequenceStreamId)
            ? BuildStreamKey(symbol, update.StreamId, update.Venue)
            : BuildStreamKey(
                symbol,
                update.SequenceStreamId,
                venue: null,
                update.SequenceSessionDate);

    // =========================
    // Per-symbol state
    // =========================
    private sealed class SymbolTradeState
    {
        private readonly object _sync = new();
        // A print from another venue may arrive after a newer print. Expire by
        // event time so it cannot linger behind the newer print in a FIFO queue.
        private readonly PriorityQueue<Trade, long> _tradeWindow = new();
        private readonly Dictionary<TimeSpan, RollingWindowState> _rollingByWindow;

        private long? _lastSequenceNumber;

        private int _tradeCount;

        public SymbolTradeState(IEnumerable<TimeSpan> rollingWindows)
        {
            _rollingByWindow = rollingWindows.ToDictionary(w => w, _ => new RollingWindowState());
        }

        public void AcceptSequence(long sequenceNumber)
        {
            lock (_sync)
                _lastSequenceNumber = sequenceNumber;
        }

        public SequenceCheckResult CheckSequence(long sequenceNumber)
        {
            lock (_sync)
            {
                if (_lastSequenceNumber.HasValue)
                {
                    var last = _lastSequenceNumber.Value;
                    if (sequenceNumber <= last)
                    {
                        return new SequenceCheckResult(true, false, last, last + 1);
                    }

                    var expected = last + 1;
                    if (sequenceNumber > expected)
                    {
                        return new SequenceCheckResult(false, true, last, expected);
                    }
                }

                return new SequenceCheckResult(false, false, _lastSequenceNumber ?? 0, (_lastSequenceNumber ?? 0) + 1);
            }
        }

        public long GetLastSequenceNumber()
        {
            lock (_sync)
                return _lastSequenceNumber ?? 0;
        }

        public void RegisterTrade(Trade trade)
        {
            lock (_sync)
            {
                _tradeCount++;
                _tradeWindow.Enqueue(trade, trade.Timestamp.UtcTicks);
                foreach (var rollingWindow in _rollingByWindow.Values)
                    AddToRollingWindow(rollingWindow, trade);

                TrimRollingWindows(trade.Timestamp);
            }
        }

        /// <summary>
        /// Registers a trade and builds order-flow statistics in a single lock acquisition,
        /// eliminating the double lock overhead of calling <see cref="RegisterTrade"/> followed
        /// by <see cref="BuildOrderFlowStats"/> separately.
        /// </summary>
        public OrderFlowStatistics RegisterTradeAndBuildStats(
            Trade trade,
            DateTimeOffset timestamp,
            string symbol,
            long seq,
            string? streamId,
            string? venue)
        {
            lock (_sync)
            {
                _tradeCount++;
                _tradeWindow.Enqueue(trade, trade.Timestamp.UtcTicks);
                foreach (var rollingWindow in _rollingByWindow.Values)
                    AddToRollingWindow(rollingWindow, trade);

                // A late arrival changes the totals at the current time, not the clock.
                TrimRollingWindows(timestamp);

                var activeWindow = _rollingByWindow[OrderFlowStatistics.Window];
                var total = activeWindow.BuyVolume + activeWindow.SellVolume + activeWindow.UnknownVolume;
                var imbalance = total == 0 ? 0m : (decimal)(activeWindow.BuyVolume - activeWindow.SellVolume) / total;
                var vwap = activeWindow.VwapDenominator == 0 ? 0m : activeWindow.VwapNumerator / activeWindow.VwapDenominator;

                return new OrderFlowStatistics(
                    Timestamp: timestamp,
                    Symbol: symbol,
                    BuyVolume: activeWindow.BuyVolume,
                    SellVolume: activeWindow.SellVolume,
                    UnknownVolume: activeWindow.UnknownVolume,
                    VWAP: vwap,
                    Imbalance: imbalance,
                    TradeCount: activeWindow.TradeCount,
                    SequenceNumber: seq,
                    StreamId: streamId,
                    Venue: venue);
            }
        }

        public OrderFlowStatistics BuildOrderFlowStats(
            DateTimeOffset timestamp,
            string symbol,
            long seq,
            string? streamId,
            string? venue)
        {
            lock (_sync)
            {
                TrimRollingWindows(timestamp);

                var activeWindow = _rollingByWindow[OrderFlowStatistics.Window];
                var total = activeWindow.BuyVolume + activeWindow.SellVolume + activeWindow.UnknownVolume;
                var imbalance = total == 0 ? 0m : (decimal)(activeWindow.BuyVolume - activeWindow.SellVolume) / total;
                var vwap = activeWindow.VwapDenominator == 0 ? 0m : activeWindow.VwapNumerator / activeWindow.VwapDenominator;

                return new OrderFlowStatistics(
                    Timestamp: timestamp,
                    Symbol: symbol,
                    BuyVolume: activeWindow.BuyVolume,
                    SellVolume: activeWindow.SellVolume,
                    UnknownVolume: activeWindow.UnknownVolume,
                    VWAP: vwap,
                    Imbalance: imbalance,
                    TradeCount: activeWindow.TradeCount,
                    SequenceNumber: seq,
                    StreamId: streamId,
                    Venue: venue);
            }
        }

        private void TrimRollingWindows(DateTimeOffset now)
        {
            while (_tradeWindow.Count > 0)
            {
                var oldest = _tradeWindow.Peek();
                var shouldPop = false;

                foreach (var (window, state) in _rollingByWindow)
                {
                    if (now - oldest.Timestamp <= window)
                        continue;
                    RemoveFromRollingWindow(state, oldest);
                    shouldPop = true;
                }

                if (!shouldPop)
                    break;
                _tradeWindow.Dequeue();
            }
        }

        private static void AddToRollingWindow(RollingWindowState state, Trade trade)
        {
            state.TradeCount++;
            state.VwapNumerator += trade.Price * trade.Quantity;
            state.VwapDenominator += trade.Quantity;
            switch (trade.Aggressor)
            {
                case AggressorSide.Buy:
                    state.BuyVolume += trade.Quantity;
                    break;
                case AggressorSide.Sell:
                    state.SellVolume += trade.Quantity;
                    break;
                default:
                    state.UnknownVolume += trade.Quantity;
                    break;
            }
        }

        private static void RemoveFromRollingWindow(RollingWindowState state, Trade trade)
        {
            state.TradeCount = (ushort)Math.Max(0, state.TradeCount - 1);
            state.VwapNumerator -= trade.Price * trade.Quantity;
            state.VwapDenominator = Math.Max(0, state.VwapDenominator - trade.Quantity);
            switch (trade.Aggressor)
            {
                case AggressorSide.Buy:
                    state.BuyVolume = Math.Max(0, state.BuyVolume - trade.Quantity);
                    break;
                case AggressorSide.Sell:
                    state.SellVolume = Math.Max(0, state.SellVolume - trade.Quantity);
                    break;
                default:
                    state.UnknownVolume = Math.Max(0, state.UnknownVolume - trade.Quantity);
                    break;
            }
        }

        internal readonly record struct SequenceCheckResult(bool IsOutOfOrder, bool IsGap, long Last, long Expected);

        private sealed class RollingWindowState
        {
            public decimal BuyVolume;
            public decimal SellVolume;
            public decimal UnknownVolume;
            public decimal VwapNumerator;
            public decimal VwapDenominator;
            public ushort TradeCount;
        }
    }

    // =========================
    // Recent trade ring buffer
    // =========================

    /// <summary>
    /// Thread-safe fixed-capacity ring buffer for recent trades.
    /// </summary>
    private sealed class RecentTradeRing
    {
        private readonly Trade[] _buffer;
        private readonly object _sync = new();
        private int _head;
        private int _count;

        public RecentTradeRing(int capacity) => _buffer = new Trade[capacity];

        public void Add(Trade trade)
        {
            lock (_sync)
            {
                // Chronological input appends in constant time. A late print shifts
                // at most the bounded tail. Equal times retain arrival order.
                var full = _count == _buffer.Length;
                if (full && trade.Timestamp < _buffer[_head].Timestamp)
                    return;
                var write = _head;
                for (var remaining = full ? _count - 1 : _count; remaining > 0; remaining--)
                {
                    var previous = (write + _buffer.Length - 1) % _buffer.Length;
                    if (_buffer[previous].Timestamp <= trade.Timestamp)
                        break;
                    _buffer[write] = _buffer[previous];
                    write = previous;
                }
                _buffer[write] = trade;
                _head = (_head + 1) % _buffer.Length;
                if (_count < _buffer.Length)
                    _count++;
            }
        }

        /// <summary>
        /// Returns up to <paramref name="limit"/> recent trades, newest first.
        /// </summary>
        public IReadOnlyList<Trade> GetRecent(int limit)
        {
            lock (_sync)
            {
                // A non-positive limit (e.g. ?limit=-1 from the API) returns nothing rather
                // than sizing a negative array.
                var take = Math.Clamp(limit, 0, _count);
                var result = new Trade[take];
                for (int i = 0; i < take; i++)
                {
                    // Walk backwards from head
                    var idx = (_head - 1 - i + _buffer.Length) % _buffer.Length;
                    result[i] = _buffer[idx];
                }
                return result;
            }
        }
    }
}
