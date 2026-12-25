using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Meridian.DataIntegration.Historical;

public sealed partial class HistoricalDataQueryService
{
    /// <summary>How long a file must have been left alone before its bars are kept in memory.</summary>
    internal static readonly TimeSpan ClosedFileQuietPeriod = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Aggregates stored trade events into OHLCV bars at the requested interval.
    /// Reads the symbol's historical jsonl files that can hold trades, and buckets the trades by
    /// the requested minute window aligned to UTC.
    /// </summary>
    public async Task<HistoricalBarsResult> GetBarsAsync(
        HistoricalBarsQuery query,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query.Symbol))
        {
            throw new ArgumentException("Symbol is required", nameof(query));
        }

        if (query.IntervalMinutes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(query), query.IntervalMinutes, "Interval minutes must be positive");
        }

        var stopwatch = Stopwatch.StartNew();

        // Oldest first, undated files before any dated one, so reading can stop once every bar that will
        // be returned is complete.
        var files = FindDataFiles(new HistoricalDataQuery(query.Symbol, query.From, query.To, query.DataType))
            .Select(file => (File: file, Relative: Path.GetRelativePath(_dataRoot, file)))
            .Where(static item => HistoricalTradeFile.MayHoldTrades(item.Relative))
            .Select(static item => new BarFile(item.File, item.Relative, ExtractDateFromPath(item.Relative)))
            .OrderBy(static file => file.Date ?? DateOnly.MinValue)
            .ToList();

        var request = new object();
        BarsReading? reading;
        do
        {
            reading = await ReadBarsAsync(files, query, request, ct).ConfigureAwait(false);
        }
        while (reading is null);

        ct.ThrowIfCancellationRequested();
        stopwatch.Stop();
        var (taken, failures, filesProcessed) = reading;
        var orderedBars = taken.ConvertAll(static bar => bar.ToPoint());
        var distinctSources = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bar in taken)
        {
            distinctSources.UnionWith(bar.Sources);
        }

        return new HistoricalBarsResult
        {
            Success = failures.Count == 0,
            IsPartial = failures.Count > 0 && orderedBars.Count > 0,
            FileFailures = failures,
            Symbol = query.Symbol,
            IntervalMinutes = query.IntervalMinutes,
            From = query.From,
            To = query.To,
            Bars = orderedBars,
            TotalBars = orderedBars.Count,
            FilesProcessed = filesProcessed,
            TotalFiles = files.Count,
            QueryTimeMs = stopwatch.ElapsedMilliseconds,
            Sources = distinctSources.ToList(),
            Message = failures.Count == 0
                ? $"Aggregated {orderedBars.Count} bars from {filesProcessed} file(s)"
                : $"Historical query incomplete: {failures.Count} of {files.Count} file(s) failed; {orderedBars.Count} bars recovered."
        };
    }

    private sealed record BarsReading(List<HistoricalBarAccumulator> Bars, List<HistoricalFileFailure> Failures, int FilesProcessed);

    private sealed record BarFile(string Path, string Relative, DateOnly? Date)
    {
        /// <summary>
        /// This file's minutes cannot give exactly the bars that its single trades give, so the trades are added.
        /// </summary>
        public bool ByTrade { get; set; }

        /// <summary><see cref="HistoricalMinuteBars.ReadAsText"/>, once the file has been read.</summary>
        public bool? ReadAsText { get; set; }
    }

    /// <summary>
    /// Adds up the files. A file's minutes may be held in memory. Adding single trades gives the reference
    /// result for every file, and is done only for the files that need it.
    /// </summary>
    /// <param name="files">The files to read, oldest first.</param>
    /// <param name="query">The bars wanted.</param>
    /// <param name="request">Identifies this request to the cache.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>
    /// <see langword="null"/> when more files turned out to need <see cref="BarFile.ByTrade"/>. It is now set
    /// on them, so ask again.
    /// </returns>
    private async Task<BarsReading?> ReadBarsAsync(
        List<BarFile> files, HistoricalBarsQuery query, object request, CancellationToken ct)
    {
        var bars = new SortedDictionary<DateTimeOffset, HistoricalBarAccumulator>();
        var failures = new List<HistoricalFileFailure>();
        var filesProcessed = 0;
        var maxBars = query.MaxBars ?? 5000;
        var bucketTicks = TimeSpan.FromMinutes(query.IntervalMinutes).Ticks;
        var fromTicks = query.From is { } from ? from.ToDateTime(TimeOnly.MinValue).Ticks : long.MinValue;
        var toTicks = query.To is { } to ? to.ToDateTime(TimeOnly.MinValue).AddDays(1).Ticks : long.MaxValue;
        HistoricalBarAccumulator? current = null;

        for (var index = 0; index < files.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[index];
            if (file.Date is { } day && bars.Count >= maxBars && maxBars > 0 && StartsAfter(day, bars.Keys.ElementAt(maxBars - 1)))
            {
                _log.LogDebug("Bars query reached its limit of {MaxBars} and left {SkippedFiles} later files unread", maxBars, files.Count - index);
                break;
            }

            Exception? failure = null;
            if (!file.ByTrade || file.ReadAsText is null)
            {
                var read = await ReadMinutesAsync(file, query, request, ct).ConfigureAwait(false);
                file.ReadAsText = read.ReadAsText;
                file.ByTrade |= read.IsOrderDependent;
                if (!file.ByTrade && !TryAddMinutes(read, index))
                {
                    files.ForEach(static each => each.ByTrade = true);
                    return null;
                }

                failure = read.Failure;
            }

            if (file.ByTrade)
            {
                failure = null;
                try
                {
                    await HistoricalTradeFile.ReadTradesAsync(
                        _openRead, file.Path, query.Symbol, file.ReadAsText is true, AddTrade, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
                {
                    failure = ex;
                }
            }

            if (failure is null)
            {
                filesProcessed++;
            }
            else
            {
                _log.LogWarning(failure, "Failed to aggregate bars from file {File}", file.Path);
                failures.Add(new HistoricalFileFailure(file.Relative, failure.Message));
            }
        }

        var taken = bars.Values.Take(maxBars).ToList();
        var inexact = taken.FindAll(static bar => !bar.IsExact);
        foreach (var bar in inexact)
        {
            for (var index = bar.FirstMinuteFile; index <= bar.LastMinuteFile; index++)
                files[index].ByTrade = true;
        }

        return inexact.Count > 0 ? null : new BarsReading(taken, failures, filesProcessed);

        // A file's date can be the exchange's day rather than UTC's, so leave a day between them.
        bool StartsAfter(DateOnly day, DateTimeOffset lastReturnedBar) =>
            day.ToDateTime(TimeOnly.MinValue) - lastReturnedBar.UtcDateTime
                > TimeSpan.FromDays(1) + TimeSpan.FromTicks(bucketTicks);

        HistoricalBarAccumulator? BarAt(long ticks)
        {
            if (ticks < fromTicks || ticks >= toTicks)
                return null;
            var start = new DateTimeOffset(ticks - ticks % bucketTicks, TimeSpan.Zero);
            if (current?.Start != start && !bars.TryGetValue(start, out current))
                bars.Add(start, current = new HistoricalBarAccumulator(start));
            return current;
        }

        void AddTrade(HistoricalTradePrint trade) =>
            BarAt(trade.Timestamp.UtcTicks)?.Add(trade.Price, trade.Size, trade.Source, trade.IsAdjusted);

        bool TryAddMinutes(HistoricalMinuteBars read, int fileIndex)
        {
            try
            {
                foreach (ref readonly var minute in read.Minutes.AsSpan())
                    BarAt(minute.StartTicks)?.AddMinute(minute, read.Sources, fileIndex);
                return true;
            }
            catch (OverflowException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Reads a file's minutes. A display query may take them from memory, but only for a file dated
    /// before today (UTC) that nothing has changed for a while. Every other file is read again.
    /// </summary>
    private async Task<HistoricalMinuteBars> ReadMinutesAsync(BarFile file, HistoricalBarsQuery query, object request, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (!query.ForDisplay || file.Date is null || file.Date >= DateOnly.FromDateTime(now) ||
            HistoricalFileStamp.TryRead(file.Path) is not { } stamp || now - stamp.LatestUtc < ClosedFileQuietPeriod)
        {
            return await HistoricalTradeFile.ReadMinutesAsync(_openRead, file.Path, query.Symbol, ct).ConfigureAwait(false);
        }

        return await _minuteBars.GetOrReadAsync(
            file.Path, query.Symbol, stamp, request,
            token => HistoricalTradeFile.ReadMinutesAsync(_openRead, file.Path, query.Symbol, token), ct).ConfigureAwait(false);
    }
}
