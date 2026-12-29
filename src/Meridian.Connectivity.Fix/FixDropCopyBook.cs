using Meridian.Execution.Sdk;

namespace Meridian.Connectivity.Fix;

/// <summary>Outcome of applying one admitted record to the drop-copy book.</summary>
public enum FixBookOutcome
{
    Applied,
    /// <summary>Same ExecID and same economics: a redelivery, ignored idempotently.</summary>
    Duplicate,
    /// <summary>Same ExecID, different economics: quarantined, the first version stands.</summary>
    ConflictingDuplicate,
    /// <summary>Correct/cancel referencing an execution that is not currently effective.</summary>
    ReferenceNotEffective
}

/// <summary>A message that was received but not applied, with the reason.</summary>
public sealed record FixQuarantineEntry(
    DateTimeOffset ReceivedAtUtc,
    string? ExecId,
    ulong MsgSeqNum,
    string Reason);

/// <summary>
/// In-memory projection of admitted execution reports. Applies trade, correct and cancel
/// semantics by ExecID so that redelivery (resend after reconnect, journal replay after restart)
/// cannot double count, and so a bust or correction is applied once to the execution it names.
/// Thread-safe.
/// </summary>
public sealed class FixDropCopyBook
{
    private const int MaxRetainedQuarantine = 1000;

    private readonly object _gate = new();
    private readonly Dictionary<string, FixExecutionRecord> _seen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FixExecutionRecord> _effectiveFills = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FixExecutionRecord> _latestByOrder = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _firstSeenByOrder = new(StringComparer.Ordinal);
    private readonly Queue<FixQuarantineEntry> _quarantine = new();
    private long _quarantinedTotal;
    private long _duplicates;
    private long _applied;

    public FixBookOutcome Apply(FixExecutionRecord record, DateTimeOffset receivedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_gate)
        {
            if (_seen.TryGetValue(record.ExecId, out var prior))
            {
                if (prior.EconomicFingerprint == record.EconomicFingerprint)
                {
                    _duplicates++;
                    return FixBookOutcome.Duplicate;
                }
                QuarantineLocked(receivedAtUtc, record.ExecId, record.MsgSeqNum,
                    "ExecID was already received with different content; the first version stands.");
                return FixBookOutcome.ConflictingDuplicate;
            }

            if (record.Kind is FixExecutionKind.TradeCorrect or FixExecutionKind.TradeCancel)
            {
                if (record.ExecRefId is null || !_effectiveFills.TryGetValue(record.ExecRefId, out var target))
                {
                    QuarantineLocked(receivedAtUtc, record.ExecId, record.MsgSeqNum,
                        $"ExecRefID '{record.ExecRefId}' does not name an effective execution.");
                    return FixBookOutcome.ReferenceNotEffective;
                }
                if (!string.Equals(target.OrderId, record.OrderId, StringComparison.Ordinal) ||
                    !string.Equals(target.Symbol, record.Symbol, StringComparison.Ordinal) ||
                    target.Side != record.Side)
                {
                    QuarantineLocked(receivedAtUtc, record.ExecId, record.MsgSeqNum,
                        $"ExecRefID '{record.ExecRefId}' belongs to a different order, symbol or side.");
                    return FixBookOutcome.ReferenceNotEffective;
                }
                _effectiveFills.Remove(record.ExecRefId);
            }

            _seen[record.ExecId] = record;
            if (record.Kind is FixExecutionKind.Trade or FixExecutionKind.TradeCorrect)
                _effectiveFills[record.ExecId] = record;

            if (!_firstSeenByOrder.TryGetValue(record.OrderId, out var first) || record.TransactTimeUtc < first)
                _firstSeenByOrder[record.OrderId] = record.TransactTimeUtc;
            if (!_latestByOrder.TryGetValue(record.OrderId, out var latest) ||
                record.TransactTimeUtc > latest.TransactTimeUtc ||
                (record.TransactTimeUtc == latest.TransactTimeUtc && record.MsgSeqNum >= latest.MsgSeqNum))
                _latestByOrder[record.OrderId] = record;

            _applied++;
            return FixBookOutcome.Applied;
        }
    }

    public void Quarantine(DateTimeOffset receivedAtUtc, string? execId, ulong msgSeqNum, string reason)
    {
        lock (_gate)
        {
            QuarantineLocked(receivedAtUtc, execId, msgSeqNum, reason);
        }
    }

    public FixDropCopyBookCounts GetCounts()
    {
        lock (_gate)
        {
            return new FixDropCopyBookCounts(_applied, _duplicates, _quarantinedTotal, _effectiveFills.Count,
                _latestByOrder.Count, _quarantine.ToArray());
        }
    }

    /// <summary>Effective fills with TransactTime in [since, untilExclusive).</summary>
    public IReadOnlyList<BrokerageFillSnapshotDto> GetFills(DateTimeOffset? since, DateTimeOffset? untilExclusive)
    {
        lock (_gate)
        {
            return _effectiveFills.Values
                .Where(r => InWindow(r.TransactTimeUtc, since, untilExclusive))
                .OrderBy(r => r.TransactTimeUtc)
                .ThenBy(r => r.ExecId, StringComparer.Ordinal)
                .Select(r => new BrokerageFillSnapshotDto(
                    FillId: r.ExecId,
                    OrderId: r.OrderId,
                    Symbol: r.Symbol,
                    Side: r.Side,
                    Quantity: r.LastQty!.Value,
                    Price: r.LastPx!.Value,
                    FilledAt: r.TransactTimeUtc,
                    Venue: r.Venue,
                    Commission: r.Commission))
                .ToArray();
        }
    }

    /// <summary>
    /// Latest known state of each order active in the window. Orders whose state, type or
    /// quantities cannot be mapped without guessing are omitted and counted.
    /// </summary>
    public (IReadOnlyList<BrokerageOrderSnapshotDto> Orders, int Omitted) GetOrders(
        DateTimeOffset? since, DateTimeOffset? untilExclusive)
    {
        lock (_gate)
        {
            var orders = new List<BrokerageOrderSnapshotDto>();
            var omitted = 0;
            foreach (var (orderId, latest) in _latestByOrder.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var created = _firstSeenByOrder[orderId];
                if (untilExclusive is { } until && created >= until)
                    continue;
                if (since is { } from && latest.TransactTimeUtc < from)
                    continue;
                var status = MapStatus(latest.OrdStatus);
                var type = MapType(latest.OrdType);
                if (status is null || type is null || latest.OrderQty is null || latest.CumQty is null)
                {
                    omitted++;
                    continue;
                }
                orders.Add(new BrokerageOrderSnapshotDto(
                    OrderId: orderId,
                    ClientOrderId: latest.ClOrdId,
                    Symbol: latest.Symbol,
                    Side: latest.Side,
                    Type: type.Value,
                    Status: status.Value,
                    Quantity: latest.OrderQty.Value,
                    FilledQuantity: latest.CumQty.Value,
                    LimitPrice: type is OrderType.Limit or OrderType.StopLimit ? latest.Price : null,
                    StopPrice: null,
                    CreatedAt: created,
                    UpdatedAt: latest.TransactTimeUtc));
            }
            return (orders, omitted);
        }
    }

    private void QuarantineLocked(DateTimeOffset receivedAtUtc, string? execId, ulong msgSeqNum, string reason)
    {
        _quarantinedTotal++;
        _quarantine.Enqueue(new FixQuarantineEntry(receivedAtUtc, execId, msgSeqNum, reason));
        while (_quarantine.Count > MaxRetainedQuarantine)
            _quarantine.Dequeue();
    }

    private static bool InWindow(DateTimeOffset at, DateTimeOffset? since, DateTimeOffset? untilExclusive)
        => (since is null || at >= since.Value) && (untilExclusive is null || at < untilExclusive.Value);

    private static OrderStatus? MapStatus(char ordStatus) => ordStatus switch
    {
        '0' => OrderStatus.Accepted,
        '1' => OrderStatus.PartiallyFilled,
        '2' => OrderStatus.Filled,
        '4' => OrderStatus.Cancelled,
        '5' => OrderStatus.Accepted,
        '6' => OrderStatus.PendingCancel,
        '8' => OrderStatus.Rejected,
        'A' => OrderStatus.PendingNew,
        'C' => OrderStatus.Expired,
        _ => null
    };

    private static OrderType? MapType(char? ordType) => ordType switch
    {
        '1' => OrderType.Market,
        '2' => OrderType.Limit,
        '3' => OrderType.StopMarket,
        '4' => OrderType.StopLimit,
        _ => null
    };
}

public sealed record FixDropCopyBookCounts(
    long Applied,
    long Duplicates,
    long Quarantined,
    int EffectiveFills,
    int Orders,
    IReadOnlyList<FixQuarantineEntry> RecentQuarantine);
