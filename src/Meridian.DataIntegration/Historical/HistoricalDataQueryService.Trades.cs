using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Storage.Replay;
using Microsoft.Extensions.Logging;

namespace Meridian.DataIntegration.Historical;

public sealed partial class HistoricalDataQueryService
{
    // Corrections may land after the trade file has closed, even on the next UTC date.
    // Enumerate again on each read. A cached trade partition alone cannot prove its volume.
    private IEnumerable<(string File, DateOnly? Date)> AmendmentsInRange(
        List<string> candidates, HistoricalDataQuery fileQuery)
    {
        foreach (var file in candidates)
        {
            var relative = Path.GetRelativePath(_dataRoot, file);
            if (!IsAmendmentPartition(relative))
                continue;
            var date = ExtractDateFromPath(relative);
            if (date is { } day && (day < fileQuery.From || day > fileQuery.To))
                continue;
            yield return (file, date);
        }
    }

    private static bool IsAmendmentPartition(string relative)
    {
        const string type = nameof(MarketEventType.TradeAmendment);
        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Contains(type, StringComparer.OrdinalIgnoreCase))
            return true;
        var file = parts[^1];
        return file.Split('_', '.').Contains(type, StringComparer.OrdinalIgnoreCase);
    }

    // A partition can be dated by local session or receipt. Allow an extra
    // UTC date after the exclusive end of the bucket, including midnight.
    private static bool IsClosedBefore(DateOnly next, DateTimeOffset bucket, long ticks) =>
        next.ToDateTime(TimeOnly.MinValue).Ticks - bucket.UtcTicks - TimeSpan.TicksPerDay >= ticks;

    // Count only effective buckets when sizing a page. Probe newly closed dates
    // once, retaining the neighboring partitions for receipt-date spillover.
    // No probe supplies any prices. A single replay of the selected page still
    // verifies native IDs, feed coverage and amendments across its entire span.
    private sealed class TradePage(
        HistoricalDataQueryService owner, IEnumerable<(string File, DateOnly? Date)> amendments,
        HistoricalBarsQuery query, long ticks, int limit)
    {
        private readonly List<(string File, DateOnly? Date)> _pending = [];
        private readonly Queue<(string File, DateOnly? Date)> _changes = new(amendments.OrderBy(static a => a.Date));
        private readonly HashSet<DateTimeOffset> _buckets = [];
        private DateOnly? _from = query.From;
        private bool _failed;

        public void Add(string file, DateOnly? date) => _pending.Add((file, date));

        public async Task<bool> IsCompleteAsync(DateOnly day, ICollection<DateTimeOffset> legacy,
            IReadOnlySet<string> adjacent, CancellationToken ct)
        {
            if (_failed || day.DayNumber < 2)
                return false;
            var through = day.AddDays(-2);
            if (through < _from)
                return false;

            // Do not replay a dense tape until even a fully occupied range could fill the page.
            var start = _from;
            if (!start.HasValue && _pending[0].Date is { DayNumber: > 0 } date)
                start = date.AddDays(-1);
            var boundary = day.AddDays(-1).ToDateTime(TimeOnly.MinValue).Ticks;
            if (start is { } first && (boundary - first.ToDateTime(TimeOnly.MinValue).Ticks) / ticks + 1
                < limit - legacy.Count - _buckets.Count)
                return false;

            try
            {
                while (_changes.TryPeek(out var change) && (change.Date is null || change.Date < day))
                    _pending.Add(_changes.Dequeue());
                if (_pending.Count > 0)
                {
                    var files = _pending.Select(static item => item.File).ToList();
                    var minutes = await owner.ReadEffectiveMinutesAsync(files, adjacent,
                        query with { From = _from, To = through }, ticks, legacy.Contains, ct).ConfigureAwait(false);
                    foreach (var minute in minutes)
                        _buckets.Add(new DateTimeOffset(minute.Start.UtcTicks / ticks * ticks, TimeSpan.Zero));
                }

                _from = day.AddDays(-1);
                _pending.RemoveAll(item => item.Date < through);
                return _buckets.Count + legacy.Count >= limit &&
                    _buckets.Count(Closed) + legacy.Count(Closed) >= limit;

                bool Closed(DateTimeOffset startTime) => IsClosedBefore(day, startTime, ticks);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                _failed = true;
                owner._log.LogDebug("Deferring trade validation to full replay ({FailureType})", ex.GetType().Name);
                return false;
            }
        }
    }

    private async Task<IReadOnlyList<TradeMinute>> ReadEffectiveMinutesAsync(
        List<string> files, IReadOnlySet<string> adjacentPartitions, HistoricalBarsQuery query,
        long bucketTicks, Func<DateTimeOffset, bool> hasLegacyBucket, CancellationToken ct)
    {
        long? bucket = null;
        string? firstSource = null;
        string? firstFeed = null;
        var replay = JsonlReplayer.ForTradeProjection(_dataRoot, query.Symbol,
            files.Select(file => Path.GetRelativePath(_dataRoot, file)), query.From, query.To, adjacentPartitions,
            CheckCoverage);
        var scanner = new TradeMinuteScanner(query.Symbol);
        await foreach (var item in replay.ReadEventsAsync(ct).ConfigureAwait(false))
        {
            if (item.Payload is Trade trade)
                scanner.AddResolved(trade, item.Source);
        }
        return scanner.Minutes;

        // The replay visits in-window originals in execution order. Looking only at
        // surviving trades would let a legacy copy undo a cancellation.
        void CheckCoverage(string source, Trade trade)
        {
            var interval = trade.Timestamp.UtcTicks / bucketTicks;
            var feed = trade.Origin?.Feed;
            if (interval != bucket)
            {
                if (hasLegacyBucket(new DateTimeOffset(interval * bucketTicks, TimeSpan.Zero)))
                    throw new InvalidDataException("A chart interval mixes legacy and native trade partitions.");
                firstSource = source;
                firstFeed = feed;
                bucket = interval;
            }
            // A venue print can be in a second vendor's consolidated feed under a
            // different ID. Native IDs prove uniqueness only within their source and
            // feed. Preserve the existing mixed provenance rule for legacy-only bars.
            else if ((firstFeed is not null || feed is not null) &&
                (!string.Equals(firstSource, source, StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(firstFeed, feed, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Multiple feeds cover the same chart interval.");
        }
    }
}
