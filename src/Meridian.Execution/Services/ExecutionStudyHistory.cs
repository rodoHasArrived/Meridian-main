using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

/// <summary>Account revision is a prefix length of the append-only account journal, before time or scope filters.</summary>
public sealed record ExecutionStudyHistory(int AccountRevision, int OmittedActivityFills,
    IReadOnlyList<string> CorrectionEventIds, IReadOnlyList<string> UnlinkedCorrections);

/// <summary>
/// The reconciliation worker stores economic time, not receipt time. As in the investigation
/// snapshot, never use an activity backfill as proof of an execution known at a historical cut.
/// A retained bust or correction can invalidate evidence. It cannot supply replacement economics.
/// </summary>
internal sealed class ExecutionStudyEvidence
{
    private readonly HashSet<string> _orders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _executions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unresolvedSymbols = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _unresolvedScope;
    private readonly ILookup<string, BrokerageFillSnapshotDto> _activityByOrder;
    internal ExecutionStudyHistory History { get; }

    internal ExecutionStudyEvidence(int revision, IReadOnlyList<ExecutionJournalEntry> entries)
    {
        _activityByOrder = entries.Where(e => e.ActivityFill is not null)
            .SelectMany(e => new[] { e.OrderId, e.ActivityFill!.OrderId }
                .Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => (Id: id!, Fill: e.ActivityFill)))
            .ToLookup(x => x.Id, x => x.Fill, StringComparer.Ordinal);
        var corrections = entries.Select(e => e.Activity).OfType<BrokerageActivityEventDto>()
            .Where(a => a.Subtype is BrokerageActivitySubtype.TradeBust or BrokerageActivitySubtype.TradeCorrection)
            .ToArray();
        var unlinked = new List<string>();
        History = new(revision, entries.Count(e => e.ActivityFill is not null),
            corrections.Select(c => c.EventId).ToArray(), unlinked.AsReadOnly());
        if (corrections.Length == 0)
            return;

        var known = entries.Where(e => e.ActivityFill is null && e.Activity is null)
            .SelectMany(OrderIds).ToHashSet(StringComparer.Ordinal);
        var ids = entries.Select(e => e.Report?.ExecutionId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var links = entries.Where(e => e.ActivityFill is not null || e.Activity is not null)
            .ToLookup(e => e.ActivityFill?.FillId ?? e.Activity!.EventId, StringComparer.Ordinal);
        foreach (var correction in corrections)
        {
            var resolved = LinkOrder(correction.OrderId);
            if (!string.IsNullOrWhiteSpace(correction.RelatedEventId))
            {
                _executions.Add(correction.RelatedEventId);
                resolved |= ids.Contains(correction.RelatedEventId);
                foreach (var e in links[correction.RelatedEventId])
                {
                    resolved |= LinkOrder(e.ActivityFill?.OrderId ?? e.Activity?.OrderId);
                    resolved |= LinkOrder(e.OrderId);
                }
            }
            if (resolved)
                continue;
            unlinked.Add(correction.EventId);
            if (string.IsNullOrWhiteSpace(correction.Symbol))
                _unresolvedScope = true;
            else
                _unresolvedSymbols.Add(correction.Symbol);
        }

        bool LinkOrder(string? id)
        {
            if (string.IsNullOrWhiteSpace(id) || !known.Contains(id))
                return false;
            _orders.Add(id);
            return true;
        }
    }

    // Underreporting fills would price missed units that actually traded. An unmatched
    // activity with no reliable arrival clock can withhold costs but never add a fill.
    internal bool UnconfirmedActivity(JournalOrder order, IReadOnlyList<ExecutionStudyFill> fills)
    {
        if (_activityByOrder.Count == 0)
            return false;
        var linked = order.Events.SelectMany(OrderIds).Distinct(StringComparer.Ordinal)
            .SelectMany(id => _activityByOrder[id]).Distinct().ToArray();
        if (linked.Length == 0)
            return false;
        if (linked.Any(a => !string.Equals(order.Symbol, a.Symbol, StringComparison.OrdinalIgnoreCase)
            || order.Side != a.Side.ToString() || a.Quantity <= 0m || a.Price <= 0m || string.IsNullOrWhiteSpace(a.FillId)))
            return true;
        var available = fills.GroupBy(f => (f.At, f.Quantity, f.Price)).ToDictionary(g => g.Key, g => g.Count());
        return linked.GroupBy(a => (a.FilledAt, a.Quantity, a.Price))
            .Any(g => available.GetValueOrDefault(g.Key) < g.Count());
    }

    internal string? Exclusion(JournalOrder order)
    {
        if (order.Events.Any(e => OrderIds(e).Any(_orders.Contains)
            || e.Report?.ExecutionId is { } id && _executions.Contains(id)))
            return "trade-correction-or-bust";
        return _unresolvedScope || _unresolvedSymbols.Contains(order.Symbol) ? "unresolved-trade-correction" : null;
    }

    private static IEnumerable<string> OrderIds(ExecutionJournalEntry e)
    {
        if (!string.IsNullOrWhiteSpace(e.OrderId))
            yield return e.OrderId;
        if (e.Report is not { } r)
            yield break;
        yield return r.OrderId;
        if (r.ClientOrderId is { } client)
            yield return client;
        if (r.GatewayOrderId is { } broker)
            yield return broker;
    }
}
