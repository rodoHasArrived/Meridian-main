using Meridian.Domain.Collectors;
using Meridian.Domain.Models;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Per-adapter reconnect window for prints without a continuity guarantee. Bounded memory protects
/// collector statistics before durable deduplication. Failed sends remain retryable.
/// </summary>
internal sealed class StreamTradeWindow
{
    private const int Capacity = 2048;
    private readonly Lock _gate = new();
    private readonly HashSet<Key> _recent = [];
    private readonly Queue<Key> _order = new();

    private readonly record struct Key(string Symbol, string? Id, string? Venue, string? Tape,
        decimal Price, decimal Size, DateTimeOffset Timestamp, long Sequence, string? ReportScope,
        byte? FacilityClock);

    public void Publish(TradeDataCollector collector, MarketTradeUpdate trade)
    {
        // OPRA and XT may omit both an ID and a sequence. Identical prints can then
        // be independent events. The locally stamped arrival survives durable replay.
        if (trade.ArrivalId is not null)
        {
            collector.TryOnTrade(trade);
            return;
        }
        var key = new Key(trade.Symbol, trade.Origin?.TradeId, trade.Venue, trade.Origin?.Tape,
            trade.Price, trade.ExactSize ?? trade.Size, trade.Timestamp, trade.SequenceNumber,
            trade.Origin?.UtpPrintScope(trade.Venue, trade.Timestamp),
            trade.Origin?.ReportingFacilityCode is null ? null : trade.Origin.NanosecondRemainder);
        lock (_gate)
        {
            if (_recent.Contains(key) || !collector.TryOnTrade(trade))
                return;
            _recent.Add(key);
            _order.Enqueue(key);
            if (_order.Count > Capacity)
                _recent.Remove(_order.Dequeue());
        }
    }
}
