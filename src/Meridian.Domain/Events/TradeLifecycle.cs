using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;

namespace Meridian.Domain.Events;

public enum TradeDisposition { Active, Corrected, Cancelled, Unresolved }

public sealed record TradeResolution(TradeDisposition Status, Trade? Effective, string? LastAmendmentId);

/// <summary>
/// Older Alpaca streams recorded the Eastern calendar date even for the new overnight
/// session. Reconcile that exact legacy shape in projections only. Retained trades,
/// amendment IDs, archival hashes and the raw replay remain unchanged.
/// </summary>
internal static class TradeSession
{
    public static bool CoversQuote(string? source, TradeOrigin last, DateTimeOffset quoteTime)
    {
        var date = (source, last.Feed) switch
        {
            (MarketDataSources.Alpaca, var feed) when UsEquityTradeDate.IsAlpacaStockFeed(feed) =>
                UsEquityTradeDate.ResolveAlpaca(quoteTime),
            (MarketDataSources.Polygon, "stocks:live" or "stocks:delayed") => UsEquityTradeDate.Resolve(quoteTime),
            (MarketDataSources.Alpaca, "opra") or (MarketDataSources.Polygon, "options:live" or "options:delayed") =>
                UsEquityTradeDate.CalendarDate(quoteTime),
            (MarketDataSources.Alpaca, "us" or "us-1" or "eu-1") or (MarketDataSources.Polygon, "crypto:live") =>
                DateOnly.FromDateTime(quoteTime.UtcDateTime),
            _ => last.TradingDate
        };
        return date == last.TradingDate;
    }

    private static bool UsesLegacyDate(string source, string feed, DateTimeOffset at, DateOnly stored) =>
        source == MarketDataSources.Alpaca && UsEquityTradeDate.IsAlpacaStockFeed(feed) &&
        stored >= UsEquityTradeDate.FirstOvernightDate.AddDays(-1) &&
        // In the affected hours UTC is already on the following date, including during DST.
        DateOnly.FromDateTime(at.UtcDateTime).DayNumber == stored.DayNumber + 1 &&
        UsEquityTradeDate.CalendarDate(at) == stored && UsEquityTradeDate.ResolveAlpaca(at) != stored;

    public static Trade Project(string source, Trade trade) =>
        trade.Origin is { TradeId: not null } origin && UsesLegacyDate(source, origin.Feed, trade.Timestamp, origin.TradingDate)
            ? trade with { Origin = origin with { TradingDate = origin.TradingDate.AddDays(1) } }
            : trade;

    public static TradeAmendment Project(string source, TradeAmendment change) =>
        UsesLegacyDate(source, change.Feed, change.Timestamp, change.TradingDate)
            ? change with { TradingDate = change.TradingDate.AddDays(1) }
            : change;
}

/// <summary>
/// Index only the amendments, scoped to a native trade namespace. A correction is an
/// edge, never a trade. Resolving from an immutable original works in either arrival order.
/// </summary>
public sealed class TradeLifecycle
{
    private readonly record struct Key(string Source, string Symbol, string Feed, DateOnly Date, string Venue, string? Tape, string Id);

    private readonly Dictionary<Key, (TradeAmendment Change, DateTimeOffset Observed)> _changes = [];
    private readonly HashSet<Key> _conflicts = [];
    private readonly Dictionary<Key, Key> _parents = new();
    // A failed admission cannot authorize a new price or enter the redelivery set.
    // Hold just the affected IDs and digests until the same change is admitted.
    private Dictionary<Key, HashSet<string>>? _deferred;

    internal bool Defer(string source, TradeAmendment change)
    {
        change = TradeSession.Project(source, change);
        var digest = change.Identity();
        if (_received.Contains(source + ":" + digest))
            return false;
        var key = new Key(source, change.Symbol, change.Feed, change.TradingDate, change.Venue, change.Tape, change.OriginalId);
        _deferred ??= [];
        Block(key);
        if (change.CorrectedId is { } child)
            Block(key with { Id = child });
        return true;

        void Block(Key target)
        {
            if (!_deferred.TryGetValue(target, out var ids))
                _deferred[target] = ids = new(StringComparer.Ordinal);
            ids.Add(digest);
        }
    }

    private void Admit(Key key, string digest)
    {
        if (_deferred is not null && _deferred.TryGetValue(key, out var ids) && ids.Remove(digest) && ids.Count == 0)
            _deferred.Remove(key);
    }
    private readonly HashSet<string> _received = new(StringComparer.Ordinal);

    public bool Contains(string source, TradeAmendment change) =>
        _received.Contains(source + ":" + TradeSession.Project(source, change).Identity());

    public bool Add(string source, TradeAmendment change, DateTimeOffset received = default)
    {
        var retained = change;
        change = TradeSession.Project(source, change);
        var key = new Key(source, change.Symbol, change.Feed, change.TradingDate,
            change.Venue, change.Tape, change.OriginalId);
        var observed = received == default ? change.Timestamp : received;
        var digest = change.Identity();
        var first = _received.Add(source + ":" + digest);
        // The same normalized correction may have two retained identities across an
        // upgrade. Pair its earliest receipt with that exact raw observation. Resolve
        // equal receipt times independently of file order.
        if (_changes.TryGetValue(key, out var existing))
        {
            var previous = existing.Change;
            if (observed < existing.Observed || observed == existing.Observed &&
                string.CompareOrdinal(retained.Identity(), previous.Identity()) < 0)
                _changes[key] = (retained, observed);
            if (!first)
                return false;
            // Both a cancel and an error retire the same print.
            if (previous.CorrectedId is not null || change.CorrectedId is not null ||
                previous.OriginalPrice != change.OriginalPrice || previous.OriginalSize != change.OriginalSize)
                _conflicts.Add(key);
        }
        else
            _changes.Add(key, (retained, observed));
        Admit(key, digest);
        if (change.CorrectedId is { } corrected)
        {
            var target = key with { Id = corrected };
            Admit(target, digest);
            if (!_parents.TryAdd(target, key) && _parents[target] != key)
                _conflicts.Add(target);
        }
        return true;
    }

    public TradeResolution Resolve(string source, Trade original) => Resolve(source, original, out _);

    internal TradeResolution Resolve(string source, Trade original, out bool deferred)
    {
        deferred = false;
        original = TradeSession.Project(source, original);
        if (original.Origin is not { TradeId: { } id } origin || original.Venue is null)
            return new(TradeDisposition.Active, original, null);
        var key = new Key(source, original.Symbol, origin.Feed, origin.TradingDate, original.Venue, origin.Tape, id);
        if (_parents.ContainsKey(key))
            return new(TradeDisposition.Unresolved, null, null);

        string? last = null;
        var current = original;
        DateTimeOffset knownAt = default;
        var traversed = 0;
        while (true)
        {
            if (_deferred?.ContainsKey(key) == true)
            {
                deferred = true;
                return new(TradeDisposition.Unresolved, null, last);
            }
            if (!_changes.TryGetValue(key, out var entry))
                break;
            var (change, observed) = entry;
            var identity = change.Identity();
            last = last is null ? identity : Sha256Digest.ComputeUtf8($"correction-chain:v1|{last}|{identity}");
            if (observed > knownAt)
                knownAt = observed;
            if (++traversed > _changes.Count || _conflicts.Contains(key) ||
                current.Price != change.OriginalPrice || current.Quantity != change.OriginalSize)
                return new(TradeDisposition.Unresolved, null, last);

            if (change.Action is "C" or "E")
                return new(TradeDisposition.Cancelled, null, last);
            if (change.Action != "correction" || change.CorrectedId is not { } corrected ||
                change.CorrectedPrice is not > 0 || change.CorrectedSize is not > 0)
                return new(TradeDisposition.Unresolved, null, last);

            key = key with { Id = corrected };
            if (_conflicts.Contains(key))
                return new(TradeDisposition.Unresolved, null, last);

            // Retain the original execution time. A changed price cannot inherit a
            // classification inferred from the earlier price without the prevailing book.
            current = new Trade(original.Timestamp, original.Symbol, change.CorrectedPrice.Value,
                change.CorrectedSize.Value, AggressorSide.Unknown, original.SequenceNumber,
                original.StreamId, original.Venue, change.CorrectedConditions)
            {
                Origin = origin with { TradeId = corrected, AmendmentId = last, AmendmentKnownAt = knownAt }
            };
        }
        return new(last is null ? TradeDisposition.Active : TradeDisposition.Corrected, current, last);
    }

    // Walk only the affected ancestry. If two parents claim the same child,
    // both branches must become unresolved, including any separately printed child.
    internal IEnumerable<string> AffectedIds(string source, TradeAmendment change)
    {
        change = TradeSession.Project(source, change);
        var first = new Key(source, change.Symbol, change.Feed, change.TradingDate,
            change.Venue, change.Tape, change.OriginalId);
        var visited = new HashSet<Key>();
        foreach (var start in change.CorrectedId is { } child
            ? new[] { first, first with { Id = child } } : new[] { first })
        {
            var key = start;
            while (visited.Add(key))
            {
                yield return key.Id;
                if (!_parents.TryGetValue(key, out key))
                    break;
            }
        }
    }

    /// <summary>Unmatched evidence remains explicitly unresolved until an original is available.</summary>
    public TradeResolution Resolve(string source, TradeAmendment change, IEnumerable<Trade> originals)
    {
        var date = TradeSession.Project(source, change).TradingDate;
        var key = new Key(source, change.Symbol, change.Feed, date, change.Venue, change.Tape, change.OriginalId);
        var traversed = 0;
        while (_parents.TryGetValue(key, out var parent))
        {
            if (++traversed > _parents.Count)
                return new(TradeDisposition.Unresolved, null, change.Identity());
            key = parent;
        }
        foreach (var original in originals)
        {
            if (original.Symbol == key.Symbol && original.Venue == key.Venue &&
                original.Origin is { } origin && origin.Feed == key.Feed && origin.Tape == key.Tape &&
                origin.TradeId == key.Id && TradeSession.Project(source, original).Origin!.TradingDate == key.Date)
                return Resolve(source, original);
        }
        return new(TradeDisposition.Unresolved, null, change.Identity());
    }
}

/// <summary>
/// Single-symbol receipt-order projection used by both live execution and simulated execution.
/// Keep only the original behind the latest mark and its amendment index. Changes to an older
/// trade cannot displace a more recent trade, including after a provider handoff.
/// </summary>
public sealed class TradeMarkProjection
{
    private TradeLifecycle _changes = new();
    private DateOnly _session;
    private Trade? _original;
    private string? _source;
    public Trade? Current { get; private set; }

    /// <summary>Withdraw only a mark affected by an unadmitted amendment. Never consume the retry.</summary>
    public bool Defer(MarketEvent item)
    {
        if (item.Payload is not TradeAmendment change || !Select(TradeSession.Project(item.Source, change).TradingDate) ||
            !_changes.Defer(item.Source, change) || _original is null || Current is null ||
            _source != item.Source || _changes.Resolve(item.Source, _original).Effective is not null)
            return false;
        Current = null;
        return true;
    }

    /// <summary>True only on a new effective print, replacement or invalidation. An amendment never signals a fill.</summary>
    public bool Apply(MarketEvent item)
    {
        if (item.Payload is TradeAmendment change)
        {
            var date = TradeSession.Project(item.Source, change).TradingDate;
            if (!Select(date) || !_changes.Add(item.Source, change, item.ReceivedAtUtc) ||
                _original is null || _source != item.Source || _original.Origin?.TradingDate != date ||
                _original.Origin.Feed != change.Feed)
                return false;
            var replacement = _changes.Resolve(item.Source, _original).Effective;
            if (Current?.Origin?.AmendmentId == replacement?.Origin?.AmendmentId &&
                (Current is null) == (replacement is null))
                return false;
            Current = replacement;
            return true;
        }

        if (item.Payload is not Trade trade)
            return false;
        trade = TradeSession.Project(item.Source, trade);
        if (_original is not null && trade.Timestamp < _original.Timestamp)
            return false;
        if (item.Source == MarketDataSources.Alpaca &&
            trade.Origin is { TradeId: not null } origin && UsEquityTradeDate.IsAlpacaStockFeed(origin.Feed) &&
            !Select(origin.TradingDate))
            return false;

        var effective = _changes.Resolve(item.Source, trade, out var deferred).Effective;
        if (effective is null && !deferred)
            return false;
        _source = item.Source;
        _original = trade;
        Current = effective;
        return true;
    }

    private bool Select(DateOnly date)
    {
        if (date > _session)
        {
            _session = date;
            _changes = new();
        }
        return date == _session;
    }
}

/// <summary>Redelivery guard for chronological projections. A raw replay always preserves every record.</summary>
public sealed class NativeTradeIndex
{
    /// <summary>
    /// Orders prints at the same execution instant for restated charts. Massive's
    /// sequence is scoped to the ticker. Alpaca IDs are venue-local, so keep the
    /// original receipt clock even when a later amendment changes the print.
    /// </summary>
    public static (long Sequence, long ReceiptTicks, long Monotonic) TimestampOrder(MarketEvent item, Trade trade)
    {
        if (trade.Origin is null)
            return (item.Sequence, 0, 0);
        var sequence = item.Source == MarketDataSources.Alpaca ? 0 :
            item.Source == MarketDataSources.Polygon ? trade.SequenceNumber : item.Sequence;
        return (sequence, item.ReceivedAtUtc.UtcTicks, item.ReceivedAtUtc == default ? 0 : item.ReceivedAtMonotonic);
    }

    private readonly record struct Namespace(string Source, string Symbol, string Feed, string? Venue,
        int? Exchange, int? Facility, string? Tape, string? TradeId, string? ArrivalId, long Sequence);
    private readonly Dictionary<DateOnly, Session> _prints = [];
    private readonly bool _verifyDuplicateContent;
    private DateOnly _latest;

    public NativeTradeIndex() : this(false) { }

    /// <summary>
    /// Restated charts must distinguish true retransmissions from conflicting
    /// originals without a correction. Other readers keep their identity-only index.
    /// </summary>
    public NativeTradeIndex(bool verifyDuplicateContent) => _verifyDuplicateContent = verifyDuplicateContent;

    private sealed class Session(bool verify)
    {
        private readonly HashSet<Namespace>? _ids = verify ? null : [];
        private readonly Dictionary<Namespace, (long Ticks, decimal Price, decimal Quantity)>? _values =
            verify ? [] : null;

        public bool Add(Namespace id, Trade trade)
        {
            if (_values is null)
                return _ids!.Add(id);
            var value = (trade.Timestamp.UtcTicks, trade.Price, trade.Quantity);
            if (_values.TryAdd(id, value))
                return true;
            if (_values[id] != value)
                throw new InvalidDataException("Conflicting original executions share a native trade identity.");
            return false;
        }
    }

    private static Namespace? NativeKey(string source, Trade trade, TradeOrigin origin)
    {
        // An unsequenced options print retains its own arrival ID. A second arrival
        // can be economically identical. Only another copy of that same ID is a replay.
        // Massive option prints can have q without i. Keep a sequence separate
        // from a native ID or arrival ID that happens to have the same digits.
        var arrival = origin.TradeId is null ? trade.ArrivalId : null;
        var sequence = origin.TradeId is null && arrival is null &&
            source == MarketDataSources.Polygon && trade.SequenceNumber > 0 ? trade.SequenceNumber : 0L;
        if (origin.TradeId is null && arrival is null && sequence == 0)
            return null;
        return new(source, trade.Symbol, origin.Feed, origin.Exchange is null ? trade.Venue : null,
            origin.Exchange?.Id, origin.ReportingFacilityId, origin.Tape, origin.TradeId, arrival, sequence);
    }

    /// <summary>
    /// Complete a legacy execution clock from a redelivery in this tick of an effective projection.
    /// The caller has already filtered receipts by the requested cutoff. Never modify a raw row.
    /// </summary>
    public static void ReconcileExecutionClocks(List<MarketEvent> tick, CancellationToken ct = default)
    {
        Dictionary<(DateOnly, Namespace, long), (byte Ns, decimal Price, decimal Quantity)>? clocks = null;
        foreach (var item in tick)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Payload is not Trade { Origin.NanosecondRemainder: { } ns } trade || trade.Timestamp != item.Timestamp)
                continue;
            var origin = TradeSession.Project(item.Source, trade).Origin!;
            if (NativeKey(item.Source, trade, origin) is not { } id)
                continue;
            var key = (origin.TradingDate, id, trade.Timestamp.UtcTicks);
            var value = (ns, trade.Price, trade.Quantity);
            if (!(clocks ??= []).TryAdd(key, value) && clocks[key] != value)
                throw new InvalidDataException("Conflicting original executions share a native trade identity.");
        }
        if (clocks is null)
            return;
        for (var i = 0; i < tick.Count; ++i)
        {
            var item = tick[i];
            if (item.Payload is not Trade { Origin: { NanosecondRemainder: null } original } trade ||
                trade.Timestamp != item.Timestamp)
                continue;
            var origin = TradeSession.Project(item.Source, trade).Origin!;
            if (NativeKey(item.Source, trade, origin) is not { } id ||
                !clocks.TryGetValue((origin.TradingDate, id, trade.Timestamp.UtcTicks), out var clock))
                continue;
            if (clock.Price != trade.Price || clock.Quantity != trade.Quantity)
                throw new InvalidDataException("Conflicting original executions share a native trade identity.");
            tick[i] = item with { Payload = trade with { Origin = original with { NanosecondRemainder = clock.Ns } } };
        }
    }

    public bool Add(string source, Trade trade)
    {
        trade = TradeSession.Project(source, trade);
        if (trade.Origin is not { } origin || NativeKey(source, trade, origin) is not { } id)
            return true;

        if (origin.TradingDate > _latest)
        {
            // Keep adjacent sessions for UTC/ET overlap without retaining the entire tape.
            _latest = origin.TradingDate;
            foreach (var day in _prints.Keys.Where(d => d.DayNumber < _latest.DayNumber - 1).ToArray())
                _prints.Remove(day);
        }
        if (!_prints.TryGetValue(origin.TradingDate, out var prints))
            _prints.Add(origin.TradingDate, prints = new Session(_verifyDuplicateContent));
        return prints.Add(id, trade);
    }
}

/// <summary>
/// Verifies historical executions for one source and symbol. Add all rows of a
/// time interval, verify, then exclude invalidated groups before publishing it.
/// A batch boundary must never split observations at the same execution instant.
/// </summary>
public sealed class HistoricalTradeIndex
{
    private readonly record struct Scope(string? Id, string? Venue, string? Tape, string? Facility)
    {
        // There are at most sixteen combinations. Compare two populations on
        // precisely the fields both supplied, even in a dense co-timestamped burst.
        public int Fields => (Id is null ? 0 : 1) | (Venue is null ? 0 : 2) |
            (Tape is null ? 0 : 4) | (Facility is null ? 0 : 8);

        public Scope Project(int fields) => new(
            (fields & 1) == 0 ? null : Id, (fields & 2) == 0 ? null : Venue,
            (fields & 4) == 0 ? null : Tape, (fields & 8) == 0 ? null : Facility);
    }

    private readonly record struct Identity(Scope Scope, string? Arrival);
    private readonly record struct Print(long Ticks, byte Remainder, decimal Price, decimal Quantity);
    private sealed record Entry(Scope Scope, Print Value, int Group);
    private readonly Dictionary<DateOnly, Dictionary<Identity, Entry>> _sessions = [];
    private readonly Dictionary<(bool Economic, DateOnly Date), string?> _feeds = [];
    private readonly List<Entry> _pending = [];
    private readonly HashSet<int> _invalidated = [];
    private bool _checkOverlap;
    private int _groups;
    private string? _source;

    /// <summary>Returns true for the first copy. Group IDs are local to this projection.</summary>
    public bool Add(string source, HistoricalTrade trade, out int group, DateOnly? outputDate = null)
    {
        var origin = trade.Origin;
        _source ??= source;
        if (!string.Equals(_source, source, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A historical series cannot combine different providers.");

        var utcDate = DateOnly.FromDateTime(trade.Timestamp.UtcDateTime);
        var date = origin?.TradingDate ?? utcDate;
        CheckFeed((true, date), origin?.Feed);
        CheckFeed((false, outputDate ?? utcDate), origin?.Feed);
        if (!_sessions.TryGetValue(date, out var session))
            _sessions.Add(date, session = []);

        var id = trade.TradeIdSource == HistoricalTradeIdSource.RetrievalLocal ? null :
            origin?.TradeId ?? (trade.TradeIdSource == HistoricalTradeIdSource.ProviderNative ? trade.TradeId : null);
        var venue = origin?.Exchange is { } exchange ? FormattableString.Invariant($"exchange:{exchange.Id}") :
            string.IsNullOrWhiteSpace(trade.Exchange) ? null : trade.Exchange;
        var tape = origin?.Tape ?? trade.Tape;
        var facility = origin?.ReportingFacilityId is { } number
            ? FormattableString.Invariant($"trf:{number}") : origin?.ReportingFacilityCode;
        var scope = new Scope(id, venue, string.IsNullOrWhiteSpace(tape) ? null : tape, facility);
        var incomplete = scope.Id is null || scope.Venue is null || scope.Tape is null ||
            (facility is null && origin?.Exchange?.IsReportingFacility == true);
        // A local counter, or a venue-local ID without its namespace, is not a match.
        var arrival = incomplete ? trade.ArrivalId ?? FormattableString.Invariant($"legacy:{_groups}") : null;
        var key = new Identity(scope, arrival);
        var value = new Print(trade.Timestamp.UtcTicks, trade.SourceNanosecondRemainder, trade.Price, trade.Quantity);
        var added = !session.TryGetValue(key, out var prior);
        if (prior is null)
        {
            prior = new Entry(scope, value, checked(_groups++));
            session.Add(key, prior);
            _pending.Add(prior);
            _checkOverlap |= incomplete || facility is not null;
        }
        else if (prior.Value != value)
            throw new InvalidDataException("Conflicting historical executions share a native trade identity.");

        group = prior.Group;
        if (trade.IsInvalidated)
            _invalidated.Add(group);
        return added;
    }

    public bool IsActive(int group) => !_invalidated.Contains(group);

    private void CheckFeed((bool, DateOnly) key, string? feed)
    {
        if (!_feeds.TryAdd(key, feed) && _feeds[key] != feed)
            throw new InvalidDataException("Historical trades from different or unknown feeds cannot be combined.");
    }

    /// <summary>For chronological UTC partitions only. Keep sessions straddling midnight.</summary>
    public void AdvanceToUtcDate(DateOnly utcDate)
    {
        foreach (var date in _sessions.Keys.Where(day => day.DayNumber < utcDate.DayNumber - 1).ToArray())
            _sessions.Remove(date);
    }

    /// <summary>Refuse ambiguous overlaps in this interval before emitting any financial rows.</summary>
    public void Verify(CancellationToken ct = default)
    {
        if (_checkOverlap && _pending.Count > 1)
        {
            foreach (var instant in _pending.GroupBy(e => (e.Value.Ticks, e.Value.Remainder)))
            {
                ct.ThrowIfCancellationRequested();
                if (instant.Count() > 1)
                    CheckScopes(instant);
            }
        }
        _checkOverlap = false;
        _pending.Clear();
    }

    private static void CheckScopes(IEnumerable<Entry> instant)
    {
        var kinds = instant.GroupBy(e => e.Scope.Fields).ToArray();
        for (var i = 0; i < kinds.Length; i++)
        {
            var scopes = kinds[i].Select(e => e.Scope).ToHashSet();
            if (scopes.Count != kinds[i].Count())
                throw new InvalidDataException("Historical executions overlap without a complete trade identity.");
            for (var j = 0; j < i; j++)
            {
                var common = kinds[i].Key & kinds[j].Key;
                var shared = scopes.Select(scope => scope.Project(common)).ToHashSet();
                if (kinds[j].Any(e => shared.Contains(e.Scope.Project(common))))
                    throw new InvalidDataException("Historical executions overlap with missing identity fields.");
            }
        }
    }
}
