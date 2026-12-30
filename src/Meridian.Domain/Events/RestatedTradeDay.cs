using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;

namespace Meridian.Domain.Events;

/// <summary>
/// A single UTC day's research output. Archive order need not be execution
/// order. Complete clocks using only receipts already selected by the caller,
/// then check identities and resolve amendments before exposing any results.
/// </summary>
public sealed class RestatedTradeDay<T>(TradeLifecycle lifecycle, Func<Trade, T> project)
{
    private readonly record struct Row(
        DateTimeOffset Time, byte Remainder, (long Sequence, long Receipt, long Monotonic) Order, int Position, T Value);

    private readonly record struct Print(MarketEvent Event, int Position)
    {
        public (DateTimeOffset Time, DateTimeOffset Receipt, long Monotonic, int Position) Order =>
            (Event.Timestamp, Event.ReceivedAtUtc, Event.ReceivedAtUtc == default ? 0 : Event.ReceivedAtMonotonic, Position);
    }

    private readonly List<Row> _rows = [];
    private readonly NativeTradeIndex _seen = new(verifyDuplicateContent: true) { RetainAllSessions = true };
    private readonly List<Print> _pending = [];
    private bool _completed;
    private int _position;

    public void Add(MarketEvent item)
    {
        EnsureOpen();
        if (item.Payload is not Trade trade)
            throw new InvalidDataException("Unexpected observation in a trade partition.");
        if (NativeTradeIndex.IsPriceReport(item.Source, trade))
            return;

        // A more precise copy can complete the first receipt's clock. It
        // cannot change which trade arrived first at a tied execution instant.
        if (item.Source == MarketDataSources.Alpaca && trade.Origin?.TradeId is not null)
        {
            if (item.Timestamp != trade.Timestamp)
                item = item with { Timestamp = trade.Timestamp };
            _pending.Add(new(item, _position++));
            return;
        }
        Resolve(item, trade, _position++);
    }

    /// <summary>Keep flat observations that carry no native identity or amendment fields.</summary>
    public void AddUnidentified(DateTimeOffset at, T value)
    {
        EnsureOpen();
        _rows.Add(new(at, 0, default, _position++, value));
    }

    private void EnsureOpen()
    {
        if (_completed)
            throw new InvalidOperationException("This trade day has already been read.");
    }

    private void Resolve(MarketEvent item, Trade original, int position)
    {
        if (_seen.Add(item.Source, original) &&
            lifecycle.ResolveForSeries(item.Source, original).Effective is { } trade)
            _rows.Add(new(trade.Timestamp, trade.Origin?.NanosecondRemainder ?? 0,
                NativeTradeIndex.TimestampOrder(item, original), position, project(trade)));
    }

    public IEnumerable<T> InExecutionOrder(CancellationToken ct)
    {
        EnsureOpen();
        _completed = true;
        ct.ThrowIfCancellationRequested();
        _pending.Sort(static (a, b) => a.Order.CompareTo(b.Order));
        // Complete only mixed ticks. A single old row must not create a
        // second clock index for the entire trading day.
        var tick = new List<MarketEvent>();
        for (int start = 0, end; start < _pending.Count; start = end)
        {
            ct.ThrowIfCancellationRequested();
            tick.Clear();
            var precise = 0;
            for (end = start; end < _pending.Count && _pending[end].Event.Timestamp == _pending[start].Event.Timestamp; end++)
            {
                var item = _pending[end].Event;
                tick.Add(item);
                if (((Trade)item.Payload).Origin!.NanosecondRemainder.HasValue)
                    precise++;
            }
            if (precise > 0 && precise < tick.Count)
                NativeTradeIndex.ReconcileExecutionClocks(tick, ct);
            for (var i = 0; i < tick.Count; ++i)
                Resolve(tick[i], (Trade)tick[i].Payload, _pending[start + i].Position);
        }
        _pending.Clear();
        _rows.Sort(static (a, b) => (a.Time, a.Remainder, a.Order, a.Position)
            .CompareTo((b.Time, b.Remainder, b.Order, b.Position)));
        foreach (var row in _rows)
        {
            ct.ThrowIfCancellationRequested();
            yield return row.Value;
        }
    }
}
