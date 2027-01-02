using System.Collections.Concurrent;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage.Store;

namespace Meridian.Storage.Backfill;

public sealed partial class SeriesDownloads
{
    private sealed record PendingScale(DailyRefreshScope Scope, DateTimeOffset Since);
    private readonly ConcurrentDictionary<HistoricalSeriesKey, PendingScale?> _blocked = new();

    // Use the same economic population at replay and at acquisition. An open
    // repricing remains unsafe even when a different route writes the next day.
    private PendingScale? Blocked(HistoricalSeriesKey series) => _blocked.GetOrAdd(series,
        key => Unresolved(key, _parts.GetValueOrDefault(key.Symbol, [])));

    private static HistoricalSeriesKey Population(SeriesDownloadPart part) =>
        new(part.Symbol, part.Source, part.PriceBasis, part.IsAdjusted, part.Feed, null);

    private static bool NeedsRefresh(SeriesDownloadPart part) =>
        part.Scope is not null && (part.OpenTail || part.IncompleteSinceUtc.HasValue);

    private static PendingScale? Unresolved(HistoricalSeriesKey series, IReadOnlyList<SeriesDownloadPart> parts)
    {
        PendingScale? pending = null;
        foreach (var group in parts.Where(p => NeedsRefresh(p) && Population(p) == series)
                     .GroupBy(static p => p.Scope!.From))
        {
            var replacement = Choose((series, group.Key), parts);
            foreach (var part in group)
            {
                var scope = part.Scope!;
                if (replacement is { ClosedDailyWindows: true } && replacement.ReceivedAtUtc > part.ReceivedAtUtc &&
                    !scope.HasWeekdayAfter(replacement.Through))
                    continue;
                // A competing gap fill can finish after this refresh began
                // and before the provider's open response reaches storage.
                var since = part.StartedAtUtc ?? part.IncompleteSinceUtc ?? part.ReceivedAtUtc;
                pending = pending is null
                    ? new(scope, since)
                    : new(Combine(pending.Scope, scope),
                        pending.Since < since ? pending.Since : since);
            }
        }
        return pending;
    }

    private static DailyRefreshScope Combine(DailyRefreshScope left, DailyRefreshScope right) =>
        new(left.From < right.From ? left.From : right.From, left.To > right.To ? left.To : right.To);

    /// <summary>
    /// A synchronous local planning read, matching the coverage store. The
    /// predicate selects economic series that the requested route can serve.
    /// </summary>
    public DailyRefreshScope? PendingRefresh(
        string symbol, DateOnly? to, Func<SeriesDownloadPart, bool> serves, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentNullException.ThrowIfNull(serves);
        ct.ThrowIfCancellationRequested();
        symbol = symbol.Trim().ToUpperInvariant();
        var parts = new List<SeriesDownloadPart>();
        foreach (var file in FilesFor(symbol))
        {
            ct.ThrowIfCancellationRequested();
            ReadPart(symbol, file, File.ReadAllText(file), parts);
        }
        DailyRefreshScope? pending = null;
        foreach (var series in parts.Where(p => NeedsRefresh(p) && serves(p))
                     .Select(Population).Distinct())
        {
            if (Unresolved(series, parts) is not { } unresolved || to < unresolved.Scope.From)
                continue;
            pending = pending is null ? unresolved.Scope : Combine(pending, unresolved.Scope);
        }
        return pending;
    }

    // A non-windowed source can return a previously stored value without
    // replacing the whole series. Compare the complete row identity, including
    // volume, against the reader's selection across the retained price history.
    private async Task<bool> MatchesRetainedPricesAsync(
        IGrouping<HistoricalSeriesKey, MarketEvent> incoming, CancellationToken ct)
    {
        var archive = new JsonlMarketDataStore(Path.GetFullPath(dataRoot));
        var history = new List<MarketEvent>();
        await foreach (var stored in archive.ReadStoredDailyPricesAsync(
            incoming.Key.Symbol, DateTimeOffset.MaxValue, ct).ConfigureAwait(false))
        {
            if (HistoricalSeriesKey.Of(stored.Event) == incoming.Key)
                history.Add(stored.Event);
        }
        var effective = await HistoricalBarVersions.SelectAsync(history, new SeriesDownloads(dataRoot), ct)
            .ConfigureAwait(false);
        var dates = incoming.Select(item => ((HistoricalBar)item.Payload).SessionDate).ToHashSet();
        var expected = incoming.Select(BackfillBatchRevision.HashRow).ToHashSet(StringComparer.Ordinal);
        return expected.SetEquals(effective.Where(item => dates.Contains(((HistoricalBar)item.Payload).SessionDate))
            .Select(BackfillBatchRevision.HashRow));
    }

    // A worker or another delivery route may have retained prices without
    // creating a checkpoint for this route. Identify the economic population
    // before deciding which sessions must be refreshed together.
    private async Task<SeriesDownloadPart> CheckPriceRangeAsync(
        IGrouping<HistoricalSeriesKey, MarketEvent> series, SeriesDownloadPart part,
        DateOnly? firstOpen, DateTimeOffset started, CancellationToken ct)
    {
        var key = series.Key;
        var requested = part.Scope ?? new DailyRefreshScope(part.From, part.To);
        var prior = await ReadPartsAsync(key.Symbol, ct).ConfigureAwait(false);
        if (Unresolved(key, prior) is { Scope: var pending } && requested.To >= pending.From &&
            (requested.From > pending.From || pending.HasWeekdayAfter(requested.To)))
            return Refuse(Combine(pending, requested));

        if (firstOpen is { } opening && opening <= requested.From)
            return part with { Scope = null };
        var label = ReceiptDate(key.Source, part.ReceivedAtUtc);
        // A legacy writer may have treated the opening day's price as a
        // close. Inspect that date too, excluding explicitly open rows below.
        var last = label > requested.To ? label : requested.To;
        var until = last == DateOnly.MaxValue ? DateTimeOffset.MaxValue :
            new DateTimeOffset(last.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var archive = new JsonlMarketDataStore(Path.GetFullPath(dataRoot));
        var older = new List<MarketEvent>();
        var earliest = requested.From;
        var latest = requested.To;
        var overlap = false;
        await foreach (var stored in archive.ReadStoredDailyPricesAsync(key.Symbol, until, ct).ConfigureAwait(false))
        {
            var item = stored.Event;
            if (item.Payload is not HistoricalBar bar || bar.AggregateWindow is { IsPartial: true } ||
                HistoricalSeriesKey.Of(item) != key || item.ReceivedAtUtc > part.ReceivedAtUtc)
                continue;
            // Even a later price without a download manifest can prevent
            // replacing a prefix, including a concurrent gap-only write.
            if (bar.SessionDate > latest)
                latest = bar.SessionDate;
            if (item.ReceivedAtUtc >= started)
                continue;
            if (bar.SessionDate < earliest)
                earliest = bar.SessionDate;
            overlap |= bar.SessionDate >= requested.From && bar.SessionDate <= requested.To;
            older.Add(item);
        }

        var scope = new DailyRefreshScope(earliest, latest);
        if (firstOpen.HasValue)
            return part with { Scope = overlap ? scope : null };
        if (!part.ClosedDailyWindows)
            return part;
        var missing = UnrequestedWeekday(requested.To, label.DayNumber);
        if (part.To >= requested.To && latest > requested.To)
            return Refuse(scope);

        // An isolated observation can add a day or confirm an identical row.
        // A volume-only revision also needs to be effective before checkpointing.
        if (overlap && (earliest < requested.From || missing))
        {
            var current = await HistoricalBarVersions.SelectAsync(older,
                new SeriesDownloads(dataRoot, started.AddTicks(-1)), ct).ConfigureAwait(false);
            var incoming = series.DistinctBy(static item => ((HistoricalBar)item.Payload).SessionDate)
                .ToDictionary(static item => ((HistoricalBar)item.Payload).SessionDate);
            if (current.Any(item => incoming.TryGetValue(((HistoricalBar)item.Payload).SessionDate, out var later) &&
                    BackfillBatchRevision.HashRow(item) != BackfillBatchRevision.HashRow(later)))
                return Refuse(scope);
        }
        return part;

        SeriesDownloadPart Refuse(DailyRefreshScope range) => part with
        {
            Scope = range,
            ClosedDailyWindows = false,
            IncompleteSinceUtc = started
        };
    }
}
