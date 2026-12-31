using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

namespace Meridian.Storage.Backfill;

public static partial class HistoricalBarVersions
{
    /// <summary>
    /// One effective replay uses one set of price-scale decisions. The first session of
    /// each series is known before replay, even when files are read in reverse date order.
    /// </summary>
    internal sealed class ReplayProjection(DateOnly? from, bool requireReceipt)
    {
        private readonly Dictionary<HistoricalSeriesKey, DateOnly> _starts = [];
        private SeriesDownloads? _downloads;
        private SeriesDownloads.RejectedRestatements? _pending;

        internal bool NeedsDownloads => _starts.Count != 0;

        internal void Observe(MarketEvent row)
        {
            if (row.Payload is not HistoricalBar bar)
                return;
            if (bar.AggregateWindow is null or { Session: "daily" } && row.Timestamp != bar.ToTimestampUtc())
                throw new InvalidDataException("A daily bar cannot be ordered outside its declared session.");

            if (RequiresSeriesEvidence(row) && HistoricalSeriesKey.Of(row) is { } key &&
                (!_starts.TryGetValue(key, out var first) || bar.SessionDate < first))
                _starts[key] = from ?? bar.SessionDate;
        }

        internal void Use(SeriesDownloads downloads)
        {
            _downloads = downloads;
            _pending = new(downloads);
        }

        // The general selector keeps all copies bearing different acquisition evidence.
        // A financial event stream must emit just one of those copies per observation.
        internal IReadOnlyList<MarketEvent> Current(IReadOnlyList<MarketEvent> bars)
        {
            if (bars.Count == 1 && !RequiresSeriesEvidence(bars[0]))
                return bars;

            var distinct = bars.Count < 2 ? bars : FirstReceipts(bars);
            var eligible = Select(distinct, null, key => _downloads?.Find(key, _starts[key]), _downloads, _pending);
            if (requireReceipt && eligible.Any(static item => item.ReceivedAtUtc == default))
                eligible = eligible.Where(static item => item.ReceivedAtUtc != default).ToArray();
            if (eligible.Count < 2)
                return eligible;

            var chosen = new List<MarketEvent>();
            ILookup<BarKey, MarketEvent>? byKey = null;
            foreach (var group in eligible.GroupBy(Key))
            {
                var first = group.First();
                if (group.Count() == 1)
                {
                    chosen.Add(first);
                    continue;
                }

                var content = ContentOf(first);
                if (group.Any(item => ContentOf(item) != content))
                    throw new InvalidDataException("Conflicting historical bars have no unique effective revision.");

                // A distinct publication can return to a previous value. Its effective
                // receipt must follow the intervening raw correction.
                var after = group.Key.Series.Basis == HistoricalPriceBasis.Raw
                    ? (byKey ??= distinct.ToLookup(Key))[group.Key].Where(item => ContentOf(item) != content)
                        .Max(static item => (DateTimeOffset?)item.ReceivedAtUtc)
                    : null;
                chosen.Add(group.First(item => after is null || item.ReceivedAtUtc > after));
            }
            return chosen;
        }

        private IReadOnlyList<MarketEvent> FirstReceipts(IReadOnlyList<MarketEvent> bars)
        {
            var result = new List<MarketEvent>(bars.Count);
            foreach (var group in bars.GroupBy(Key))
            {
                if (group.Count() == 1)
                {
                    result.Add(group.First());
                    continue;
                }

                Guid? instrument = null;
                var publications = new Dictionary<string, MarketEvent>(StringComparer.Ordinal);
                foreach (var item in group.OrderBy(static row => row.ReceivedAtUtc)
                    .ThenBy(static row => row.BackfillRevisionId, StringComparer.Ordinal)
                    .ThenBy(static row => row.Sequence))
                {
                    if (item.SecurityId is { } security && (instrument ??= security) != security)
                        throw new InvalidDataException("Historical bar versions disagree on the security.");
                    if (!string.IsNullOrWhiteSpace(item.BackfillRevisionId) && !publications.TryAdd(item.BackfillRevisionId, item))
                    {
                        var first = publications[item.BackfillRevisionId];
                        if (ContentOf(first) != ContentOf(item))
                            throw new InvalidDataException("A retained historical bar revision has conflicting values.");
                        if (!requireReceipt || first.ReceivedAtUtc != default || item.ReceivedAtUtc == default)
                            continue;
                        publications[item.BackfillRevisionId] = item;
                    }
                    result.Add(item);
                }
            }
            return result;
        }

        private static BarKey Key(MarketEvent item) => KeyOf(item) ?? throw new InvalidDataException("Expected a historical bar.");
    }
}
