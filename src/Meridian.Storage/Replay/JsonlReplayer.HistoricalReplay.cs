using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

namespace Meridian.Storage.Replay;

public sealed partial class JsonlReplayer
{
    /// <summary>
    /// Event-time ordering puts every copy of an execution together, including
    /// invalidations across files and pages. Raw replay bypasses this selection.
    /// </summary>
    private sealed class HistoricalReplay
    {
        private readonly Dictionary<(string Source, string Symbol), HistoricalTradeIndex> _series = [];
        private readonly List<(MarketEvent Item, HistoricalTradeIndex Index, int Group)> _candidates = [];
        private readonly HashSet<HistoricalTradeIndex> _changed = [];
        private DateOnly _utcDate;

        public void Select(List<MarketEvent> window, HashSet<MarketEvent> selected, CancellationToken ct)
        {
            var day = DateOnly.FromDateTime(window[0].Timestamp.UtcDateTime);
            if (_utcDate != day)
            {
                foreach (var series in _series.Values)
                    series.AdvanceToUtcDate(day);
                _utcDate = day;
            }

            foreach (var item in window)
            {
                if (item.Payload is not HistoricalTrade trade)
                    continue;
                if (trade.Timestamp != item.Timestamp)
                    throw new InvalidDataException("Historical trade timestamps disagree.");
                var key = (item.Source.ToUpperInvariant(), item.EffectiveSymbol.ToUpperInvariant());
                if (!_series.TryGetValue(key, out var index))
                    _series.Add(key, index = new());
                if (index.Add(item.Source, trade, out var group))
                {
                    _candidates.Add((item, index, group));
                    _changed.Add(index);
                }
            }
            foreach (var index in _changed)
                index.Verify(ct);
            foreach (var (item, index, group) in _candidates)
                if (index.IsActive(group))
                    selected.Add(item);
            _changed.Clear();
            _candidates.Clear();
        }
    }
}
