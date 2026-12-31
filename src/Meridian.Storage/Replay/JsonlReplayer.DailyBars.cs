using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Backfill;

namespace Meridian.Storage.Replay;

public sealed partial class JsonlReplayer
{
    /// <summary>
    /// Reads and validates the stored daily bars of this replay's symbols and window once, into an
    /// immutable capture whose windows replay exactly as <see cref="ReadEventsAsync"/> would.
    /// The capture is null when the scope is not only daily bars, or holds more than
    /// <paramref name="maxBars"/> (reported as <c>LimitReached</c>); the caller must then use
    /// <see cref="ReadEventsAsync"/>. Trades, quotes and books are never captured: they are too
    /// large to hold, and their de-duplication depends on where a window starts.
    /// </summary>
    public async Task<(DailyBarCapture? Capture, bool LimitReached)> CaptureDailyBarsAsync(int maxBars, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBars);
        if (EffectiveObservations || KnownBy is not null || IncludeNonDailyBars)
            throw new InvalidOperationException("A daily-bar capture supports only the plain replay projection.");

        var files = await ResolveSourceFilesAsync(ct).ConfigureAwait(false);
        var records = new List<ReplayRecord>();
        var excluded = new Dictionary<(string Symbol, DataGranularity Granularity, DateOnly Date), long>();

        await ReplayIoAdmissions.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var fileIndex in OnePerDirectoryFirst(files))
            {
                ct.ThrowIfCancellationRequested();
                var nonDaily = BackfillBarFiles.DeclaredNonDaily(files[fileIndex]);
                await foreach (var record in ReadFileAsync(files[fileIndex], ct).ConfigureAwait(false))
                {
                    var item = record.Event;
                    if (_symbolOrder is not null && !_symbolOrder.ContainsKey(item.EffectiveSymbol))
                        continue;

                    var date = DateOnly.FromDateTime(item.Timestamp.UtcDateTime);
                    if (item.Payload is not HistoricalBar)
                    {
                        // Replay can move another event later, to its receipt. Only an aggregate can move
                        // earlier, to its own end, so any aggregate rules out a capture.
                        if (item.Payload is not AggregateBarPayload && _toUtcDate is { } to && date > to)
                            continue;
                        return (null, false);
                    }

                    if (OrderByReceipt && item.Payload is HistoricalBar { AggregateWindow.IsPartial: true })
                        continue;
                    if (!IsInWindow(item))
                        continue;
                    if (nonDaily is { } granularity)
                    {
                        var key = (item.EffectiveSymbol.ToUpperInvariant(), granularity, date);
                        excluded[key] = excluded.GetValueOrDefault(key) + 1;
                        continue;
                    }

                    if (records.Count == maxBars)
                        return (null, true);
                    records.Add(new ReplayRecord(SortKey(item, fileIndex, record.LineNumber), item));
                }
            }
        }
        finally
        {
            ReplayIoAdmissions.Release();
        }

        records.Sort(static (left, right) => left.Key.CompareTo(right.Key));
        var capture = new DailyBarCapture(
            records.Select(static record => record.Event).ToArray(),
            excluded.Select(static pair => (pair.Key.Symbol, pair.Key.Granularity, pair.Key.Date, pair.Value)).ToArray());
        LogExclusions(capture.Excluded(DateOnly.MinValue, DateOnly.MaxValue));
        return (capture, false);
    }

    /// <summary>
    /// File indexes with the first file of every directory ahead of the rest. Event types are stored
    /// in their own directories, so a scope that cannot be captured is found before its bars are read.
    /// Each record keeps its file's index, so the reading order does not affect the replay order.
    /// </summary>
    private static IEnumerable<int> OnePerDirectoryFirst(IReadOnlyList<string> files)
    {
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var rest = new List<int>(files.Count);
        for (var index = 0; index < files.Count; index++)
        {
            if (directories.Add(Path.GetDirectoryName(files[index]) ?? string.Empty))
                yield return index;
            else
                rest.Add(index);
        }

        foreach (var index in rest)
            yield return index;
    }
}

/// <summary>
/// Validated daily bars held in replay order. Events and bars are immutable, so any number of
/// readers may share one capture.
/// </summary>
public sealed class DailyBarCapture
{
    private readonly MarketEvent[] _events;
    private readonly IReadOnlyList<(string Symbol, DataGranularity Granularity, DateOnly Date, long Bars)> _excluded;

    internal DailyBarCapture(
        MarketEvent[] events,
        IReadOnlyList<(string Symbol, DataGranularity Granularity, DateOnly Date, long Bars)> excluded)
    {
        _events = events;
        _excluded = excluded;
    }

    /// <summary>Bars held.</summary>
    public int Count => _events.Length;

    /// <summary>The bars whose UTC timestamp date is in the inclusive window, in replay order.</summary>
    public IReadOnlyList<MarketEvent> Read(DateOnly fromUtcDate, DateOnly toUtcDate)
    {
        if (fromUtcDate > toUtcDate)
            return [];
        var start = FirstOnOrAfter(fromUtcDate);
        var end = toUtcDate == DateOnly.MaxValue ? _events.Length : FirstOnOrAfter(toUtcDate.AddDays(1));
        return new ArraySegment<MarketEvent>(_events, start, end - start);
    }

    /// <summary>What <see cref="JsonlReplayer.NonDailyBarsExcluded"/> reports for the same window.</summary>
    public IReadOnlyList<NonDailyBarExclusion> Excluded(DateOnly fromUtcDate, DateOnly toUtcDate) =>
        _excluded
            .Where(row => row.Date >= fromUtcDate && row.Date <= toUtcDate)
            .GroupBy(static row => (row.Symbol, row.Granularity))
            .Select(static group => new NonDailyBarExclusion(group.Key.Symbol, group.Key.Granularity, group.Sum(static row => row.Bars)))
            .OrderBy(static row => row.Symbol, StringComparer.Ordinal).ThenBy(static row => row.Granularity).ToArray();

    private int FirstOnOrAfter(DateOnly date)
    {
        var ticks = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).Ticks;
        var (low, high) = (0, _events.Length);
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_events[middle].Timestamp.UtcTicks < ticks)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }
}
