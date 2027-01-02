using System.Collections.Concurrent;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

namespace Meridian.Domain.Collectors;

public sealed partial class TradeDataCollector
{
    // One current trading date per symbol and feed. Historical corrections always go
    // to the archive, but cannot reset live state to a previously completed session.
    private readonly ConcurrentDictionary<(SymbolId Symbol, string Source, string Feed), Session> _sessions = new();

    private sealed class Print(Trade original, int ordinal)
    {
        public Trade Original { get; } = original;
        public int Ordinal { get; } = ordinal;
        public Trade? Effective { get; set; }
    }

    private sealed class Session
    {
        public DateOnly Date;
        public Dictionary<(string? Venue, string? Tape, string Id, string? ReportScope), Print> Originals = [];
        private Dictionary<string, List<Print>>? _utpReports;
        private HashSet<string>? _utpWarnings;
        public TradeLifecycle Lifecycle = new();
        private readonly SortedSet<Print> _active = new(Comparer<Print>.Create((a, b) =>
        {
            var time = a.Original.Timestamp.CompareTo(b.Original.Timestamp);
            if (time == 0)
                time = (a.Original.Origin?.NanosecondRemainder ?? 0).CompareTo(b.Original.Origin?.NanosecondRemainder ?? 0);
            return time != 0 ? time : a.Ordinal.CompareTo(b.Ordinal);
        }));
        private readonly SortedSet<decimal> _levels = [];
        private readonly Dictionary<decimal, int> _priceCounts = [];
        private decimal _volume;
        private decimal _notional;

        public bool Select(DateOnly date)
        {
            if (date > Date)
            {
                Date = date;
                Originals = [];
                _utpReports = null;
                _utpWarnings = null;
                Lifecycle = new();
                _active.Clear();
                _levels.Clear();
                _priceCounts.Clear();
                _volume = _notional = 0;
            }
            return date == Date;
        }

        // Maintain session totals and price extremes incrementally. Original execution
        // time and admission ordinal define open/last even across exchange-local ID ties.
        public bool Update(Print print, Trade? effective)
        {
            if (print.Effective == effective)
                return false;
            if (print.Effective is { } previous)
            {
                _active.Remove(print);
                if (--_priceCounts[previous.Price] == 0)
                {
                    _priceCounts.Remove(previous.Price);
                    _levels.Remove(previous.Price);
                }
                _volume -= previous.Quantity;
                _notional -= previous.Price * previous.Quantity;
            }
            print.Effective = effective;
            if (effective is not null)
            {
                _active.Add(print);
                if (_priceCounts.TryAdd(effective.Price, 1))
                    _levels.Add(effective.Price);
                else
                    _priceCounts[effective.Price]++;
                _volume += effective.Quantity;
                _notional += effective.Price * effective.Quantity;
            }
            return true;
        }

        public IEnumerable<Trade> Recent(DateTimeOffset from)
        {
            var count = 0;
            foreach (var print in _active.Reverse())
            {
                var trade = print.Effective!;
                if (count++ >= MaxRecentTrades && trade.Timestamp < from)
                    yield break;
                yield return trade;
            }
        }

        public void RestoreStats(SymbolId symbol, SessionStatsCollector? stats)
        {
            if (stats is null)
                return;
            if (_active.Count == 0)
            {
                stats.TryRemove(symbol.Value);
                return;
            }

            var first = _active.Min!.Effective!;
            var last = _active.Max!.Effective!;
            stats.Replace(symbol, new SessionStats(symbol.Value, Date, first.Price, _levels.Max, _levels.Min,
                last.Price, _volume, _notional / _volume, _active.Count, first.Timestamp, last.Timestamp), _notional);
        }

        public void IndexReport(string id, Print print)
        {
            _utpReports ??= new(StringComparer.Ordinal);
            if (!_utpReports.TryGetValue(id, out var reports))
                _utpReports.Add(id, reports = []);
            reports.Add(print);
        }

        public bool HasScopeConflict(Trade trade) =>
            _utpReports?.TryGetValue(trade.Origin!.TradeId!, out var reports) == true &&
            reports.Any(p => p.Original.Timestamp == trade.Timestamp &&
                (p.Original.Origin!.ReportingFacilityCode is null) != (trade.Origin.ReportingFacilityCode is null) &&
                (p.Original.Origin.NanosecondRemainder is not { } prior ||
                    trade.Origin.NanosecondRemainder is not { } current || prior == current));

        public bool FirstAmbiguity(string id) => (_utpWarnings ??= new(StringComparer.Ordinal)).Add(id);

        public IEnumerable<Print> Affected(string source, TradeAmendment change)
        {
            var usesFacility = TradeOrigin.UsesUtpFacility(change.Feed, change.Venue, change.Tape);
            foreach (var id in Lifecycle.AffectedIds(source, change).Distinct(StringComparer.Ordinal))
            {
                if (usesFacility)
                {
                    if (_utpReports?.TryGetValue(id, out var reports) == true)
                        foreach (var report in reports)
                            yield return report;
                }
                else if (Originals.TryGetValue((change.Venue, change.Tape, id, null), out var print))
                    yield return print;
            }
        }
    }

    // Serialize admission and updates to the public symbol view, including handoffs.
    // The immutable evidence and each provider's amendment index remain independent.
    private readonly ConcurrentDictionary<SymbolId, ActiveView> _active = new();
    private sealed class ActiveView
    {
        public (string Source, string? Feed)? Owner;
        public DateOnly? TradingDate;
        public DateTimeOffset Last;
        public byte? LastRemainder;
        public SymbolTradeState? State;
        public bool IsOlder(Trade trade) =>
            trade.Timestamp < Last || trade.Timestamp == Last && trade.Origin?.NanosecondRemainder < LastRemainder;
    }

    private bool SelectView(ActiveView view, SymbolId symbol, Trade trade, string source)
    {
        var requested = (source, trade.Origin?.Feed);
        // Raw publication has already succeeded. A previous session's late print
        // stays on the tape without replacing this session's book or rolling state.
        if (view.Owner == requested && trade.Origin?.TradingDate < view.TradingDate)
            return false;
        if (view.Owner is { } owner && owner != requested)
        {
            if (view.IsOlder(trade))
                return false;
            if (owner is (MarketDataSources.Polygon, "stocks:live" or "stocks:delayed"))
            {
                // A delayed copy at the live clock is evidence for that route.
                // It cannot take over the live session on an illiquid symbol.
                if (owner.Feed == "stocks:live" && requested is (MarketDataSources.Polygon, "stocks:delayed") &&
                    trade.Timestamp == view.Last)
                    return false;
                view.State?.ResetOrderFlow();
            }
            _recentTrades.TryRemove(symbol, out _);
            _sessionStats?.TryRemove(symbol.Value);
        }
        view.Owner = requested;
        view.TradingDate = trade.Origin?.TradingDate;
        if (!view.IsOlder(trade))
        {
            view.Last = trade.Timestamp;
            view.LastRemainder = trade.Origin?.NanosecondRemainder;
        }
        return true;
    }

    private bool RecordAmendableTrade(SymbolId symbol, Trade trade, string source, ActiveView view)
    {
        var retained = trade;
        trade = TradeSession.Project(source, trade);
        var native = trade.Origin!;
        var session = _sessions.GetOrAdd((symbol, source, native.Feed), static _ => new());
        var scope = native.UtpPrintScope(trade.Venue, trade.Timestamp);
        var key = (trade.Venue, native.Tape, native.TradeId!, scope);
        if (scope is not null && session.Date == native.TradingDate && session.HasScopeConflict(trade))
        {
            RejectObservation(source, "overlapping-utp-facility", trade.Symbol);
            return true;
        }
        if (session.Date == native.TradingDate && session.Originals.TryGetValue(key, out var previous))
        {
            if (previous.Original.Price != trade.Price || previous.Original.Quantity != trade.Quantity ||
                previous.Original.Timestamp != trade.Timestamp ||
                scope is not null && native.NanosecondRemainder is { } ns &&
                previous.Original.Origin!.NanosecondRemainder is { } previousNs && previousNs != ns)
                RejectObservation(source, "conflicting-native-id", trade.Symbol);
            return true;
        }
        if (!PublishOriginal(retained, source))
            return false;
        if (!session.Select(native.TradingDate))
            return true;

        var returning = view.Owner != (source, native.Feed) && session.Originals.Count != 0;
        var print = new Print(trade, session.Originals.Count);
        session.Originals.Add(key, print);
        if (scope is not null)
            session.IndexReport(native.TradeId!, print);
        var resolution = session.Lifecycle.Resolve(source, trade);
        if (scope is not null && native.ReportingFacilityCode is null &&
            resolution.Status == TradeDisposition.Unresolved && session.FirstAmbiguity(native.TradeId!))
            RejectObservation(source, "unresolved-utp-facility", trade.Symbol);
        session.Update(print, resolution.Effective);
        if (!SelectView(view, symbol, trade, source))
            return true;
        if (returning || view.IsOlder(trade) || resolution.Status != TradeDisposition.Active)
            Rebuild(session, source, symbol, native.Feed, trade.Timestamp, retained.NativeIdentity());
        else
        {
            var stream = new StreamKey(symbol, source, native.Feed, null, null, session.Date);
            PublishEffectiveTrade(trade, source, _stateBySymbol.GetOrAdd(stream, _ => new SymbolTradeState(_rollingWindows)), session.Date);
        }
        return true;
    }

    public TradeDisposition OnAmendment(string source, TradeAmendment change)
    {
        var symbol = new SymbolId(change.Symbol);
        var view = _active.GetOrAdd(symbol, static _ => new());
        lock (view)
        {
            var session = _sessions.GetOrAdd((symbol, source, change.Feed), static _ => new());
            var date = TradeSession.Project(source, change).TradingDate;
            if (session.Date == date && session.Lifecycle.Contains(source, change))
                return session.Lifecycle.Resolve(source, change,
                    session.Affected(source, change).Select(entry => entry.Original)).Status;

            var item = new MarketEvent(change.Timestamp, change.Symbol, MarketEventType.TradeAmendment,
                change, Source: source).StampReceiveTime();
            if (!_publisher.TryPublish(item))
            {
                RejectObservation(source, "unpublished-amendment", change.Symbol);
                return TradeDisposition.Unresolved;
            }
            if (!session.Select(date))
                return TradeDisposition.Unresolved;
            session.Lifecycle.Add(source, change, item.ReceivedAtUtc);
            var affected = session.Affected(source, change).ToArray();
            if (TradeOrigin.UsesUtpFacility(change.Feed, change.Venue, change.Tape) &&
                (change.ReportingFacilityCode is null || affected.Any(p => p.Original.Origin?.ReportingFacilityCode is null)))
            {
                if (session.FirstAmbiguity(change.OriginalId))
                    RejectObservation(source, "unresolved-utp-facility", change.Symbol);
                if (change.CorrectedId is { } child)
                    session.FirstAmbiguity(child);
            }
            var changed = false;
            foreach (var entry in affected)
                changed |= session.Update(entry, session.Lifecycle.Resolve(source, entry.Original).Effective);
            var result = session.Lifecycle.Resolve(source, change, affected.Select(entry => entry.Original));
            if (changed && view.Owner == (source, change.Feed))
            {
                Rebuild(session, source, symbol, change.Feed, change.Timestamp, change.Identity());
                NotifyTradeChanged(change.Symbol);
            }
            return result.Status;
        }
    }

    // The session index already reflects the change. Only rebuild the recent display
    // and the rolling horizon, never the entire trading day on the receive path.
    private void Rebuild(Session session, string source, SymbolId symbol, string feed, DateTimeOffset asOf, string causeId)
    {
        var view = _active[symbol];
        if (view.Last > asOf)
            asOf = view.Last;
        var state = new SymbolTradeState(_rollingWindows);
        var ring = new RecentTradeRing(MaxRecentTrades);
        var from = asOf - _rollingWindows.Max();
        foreach (var trade in session.Recent(from).Reverse())
        {
            if (trade.Timestamp >= from)
                state.RegisterTrade(trade);
            ring.Add(trade);
        }
        _stateBySymbol[new StreamKey(symbol, source, feed, null, null, session.Date)] = state;
        _recentTrades[symbol] = ring;
        session.RestoreStats(symbol, _sessionStats);
        view.State = state;
        var stats = state.BuildOrderFlowStats(asOf, symbol.Value, 0, feed, null);
        PublishOrderFlow(stats, source, causeId);
    }

    public bool PublishBar(Meridian.Domain.Models.AggregateBar bar, DateTimeOffset timestamp) =>
        _publisher.TryPublish(MarketEvent.AggregateBar(timestamp, bar.Symbol, bar, bar.Source).StampReceiveTime());

    /// <summary>
    /// A valid bar declined by the publisher leaves a possible coverage gap.
    /// Identify the affected interval without logging prices or raw frames.
    /// The notice is best effort. Never block the receive loop on a full queue.
    /// </summary>
    public void RecordUnpublishedBar(Meridian.Domain.Models.AggregateBar bar) =>
        RejectObservation(bar.Source, FormattableString.Invariant(
            $"unpublished {bar.Timeframe} aggregate starting {bar.StartTime.UtcDateTime:O}"), bar.Symbol);

    /// <summary>Keep a receipt for pre-commit messages without exposing an executable tick or raw frame.</summary>
    public void RecordUncommitted(string source, string? symbol, string observation)
    {
        var now = DateTimeOffset.UtcNow;
        var ticker = !string.IsNullOrWhiteSpace(symbol) && IsValidSymbolFormat(symbol, out _) ? symbol : "SYSTEM";
        var digest = Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(observation);
        var receipt = new IntegrityEvent(now, ticker, IntegritySeverity.Warning,
            $"Uncommitted feed observation sha256={digest}. Coverage uncertain.", 1012, 0, source);
        _publisher.TryPublish(MarketEvent.Integrity(now, ticker, receipt, source).StampReceiveTime());
    }

    /// <summary>Safe rejection evidence. Never retain a raw frame or exception text.</summary>
    public void RejectObservation(string source, string kind, string? symbol)
    {
        var now = DateTimeOffset.UtcNow;
        var safeSymbol = !string.IsNullOrWhiteSpace(symbol) && IsValidSymbolFormat(symbol, out _) ? symbol : "SYSTEM";
        var failure = new IntegrityEvent(now, safeSymbol, IntegritySeverity.Error,
            $"Rejected {kind} observation. Coverage uncertain.", 1011, 0, source);
        _publisher.TryPublish(MarketEvent.Integrity(now, safeSymbol, failure, source).StampReceiveTime());
    }
}
