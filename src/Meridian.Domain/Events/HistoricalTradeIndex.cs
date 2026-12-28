using Meridian.Contracts.Domain.Models;

namespace Meridian.Domain.Events;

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
