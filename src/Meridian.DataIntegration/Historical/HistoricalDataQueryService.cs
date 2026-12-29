using Meridian.Contracts.Integrity;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Domain.Models;
using Meridian.Storage.Policies;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.DataIntegration.Historical;

/// <summary>
/// Service for querying historical market data from storage.
/// Implements QW-15: Query Endpoint for Historical Data.
/// </summary>
public sealed partial class HistoricalDataQueryService
{
    private readonly ILogger<HistoricalDataQueryService> _log;
    private readonly string _dataRoot;
    private readonly Func<string, Stream> _openRead;
    private readonly TimeProvider _timeProvider;
    private readonly string? _projectionDirectory;
    private readonly bool _useArchive = true;
    private readonly Lazy<TradeMinuteCache> _minuteCache = new(static () => new());

    public HistoricalDataQueryService(
        string dataRoot,
        ILogger<HistoricalDataQueryService>? log = null)
        : this(dataRoot, log, Environment.GetEnvironmentVariable("MERIDIAN_CHART_PROJECTION_DIRECTORY"))
    {
        _useArchive = string.IsNullOrWhiteSpace(_projectionDirectory);
    }

    public HistoricalDataQueryService(string dataRoot, ILogger<HistoricalDataQueryService>? log, string? projectionDirectory)
        // The live sink keeps the current day's file open for writing, which File.OpenRead refuses on Windows.
        : this(dataRoot, log, static path => new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
    {
        // Explicit null requests a memory-only reader. Configured projections must
        // verify the source digest even when length and modification time match.
        _projectionDirectory = projectionDirectory;
        _useArchive = false;
    }

    internal HistoricalDataQueryService(
        string dataRoot, ILogger<HistoricalDataQueryService>? log, Func<string, Stream> openRead, TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _dataRoot = dataRoot;
        _openRead = openRead;
        _log = log ?? NullLogger<HistoricalDataQueryService>.Instance;
    }

    /// <summary>
    /// Queries historical data for a symbol within a date range.
    /// </summary>
    public async Task<HistoricalDataQueryResult> QueryAsync(
        HistoricalDataQuery query,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var result = new HistoricalDataQueryResult
        {
            Symbol = query.Symbol,
            From = query.From,
            To = query.To,
            DataType = query.DataType
        };

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var files = FindDataFiles(query);
        ct.ThrowIfCancellationRequested();

        if (files.Count == 0)
        {
            result.Message = $"No data files found for {query.Symbol}";
            return result;
        }

        var records = new List<HistoricalDataRecord>();
        var failures = new List<HistoricalFileFailure>();
        var filesProcessed = 0;
        var skip = Math.Max(query.Skip ?? 0, 0);
        var limit = Math.Max(query.Limit ?? int.MaxValue, 0);

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();

            if (records.Count == limit)
            {
                // Most of the files left may be other symbols' (a search for A also finds BA_Trade_...), so do
                // not read them all to look for one more record. A name does not rule a file out either:
                // files are named for the canonical symbol, and records are matched on the provider's own.
                result.HasMore = true;
                break;
            }

            var read = await ReadDataFileAsync(file, query, skip, limit - records.Count, ct);
            records.AddRange(read.Records);
            skip -= read.Skipped;
            result.HasMore = read.HasMore;
            if (read.Failure is { } failure)
            {
                _log.LogWarning(failure, "Failed to read file {File}", file);
                failures.Add(new HistoricalFileFailure(Path.GetRelativePath(_dataRoot, file), failure.Message));
            }
            else
            {
                filesProcessed++;
            }

            if (read.HasMore)
                break;
        }

        ct.ThrowIfCancellationRequested();
        stopwatch.Stop();

        result.Records = records;
        result.TotalRecords = records.Count;
        result.FilesProcessed = filesProcessed;
        result.TotalFiles = files.Count;
        result.QueryTimeMs = stopwatch.ElapsedMilliseconds;
        result.Success = failures.Count == 0;
        result.IsPartial = failures.Count > 0 && records.Count > 0;
        result.FileFailures = failures;
        result.Message = failures.Count == 0
            ? $"Found {records.Count} records in {filesProcessed} files"
            : $"Historical query incomplete: {failures.Count} of {files.Count} file(s) failed; {records.Count} records recovered.";

        return result;
    }

    /// <summary>
    /// Gets available symbols in the data store.
    /// </summary>
    public IReadOnlyList<string> GetAvailableSymbols()
    {
        var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!Directory.Exists(_dataRoot))
            return Array.Empty<string>();

        // Search for symbol directories (BySymbol convention)
        foreach (var dir in Directory.GetDirectories(_dataRoot))
        {
            var dirName = JsonlStoragePolicy.DisplaySymbol(Path.GetFileName(dir));
            if (IsLikelySymbolName(dirName) &&
                Directory.EnumerateFiles(dir, "*.jsonl*", SearchOption.AllDirectories).Any())
            {
                symbols.Add(dirName.ToUpperInvariant());
            }
        }

        // Also search for files with symbol in name (Flat convention)
        foreach (var file in Directory.GetFiles(_dataRoot, "*.jsonl*", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileNameWithoutExtension(file);
            if (fileName.EndsWith(".jsonl"))
                fileName = Path.GetFileNameWithoutExtension(fileName);

            var parts = fileName.Split('_');
            var candidate = JsonlStoragePolicy.DisplaySymbol(parts[0]);
            if (IsLikelySymbolName(candidate))
            {
                symbols.Add(candidate.ToUpperInvariant());
            }
        }

        return symbols.OrderBy(s => s).ToList();
    }

    /// <summary>
    /// Gets date range for available data for a symbol.
    /// </summary>
    public HistoricalDataDateRange GetDateRange(string symbol) => GetDateRange(symbol, useEncodedSymbolPath: false);

    /// <summary>Looks up a pair under its encoded storage name and returns its literal identifier.</summary>
    public HistoricalDataDateRange GetDateRange(string symbol, bool useEncodedSymbolPath)
    {
        var files = FindDataFilesForSymbol(LookupSymbol(symbol, useEncodedSymbolPath));
        if (files.Count == 0)
        {
            return new HistoricalDataDateRange
            {
                Symbol = symbol,
                HasData = false
            };
        }

        DateOnly? earliest = null;
        DateOnly? latest = null;

        foreach (var file in files)
        {
            var date = ExtractDateFromPath(Path.GetRelativePath(_dataRoot, file));
            if (date.HasValue)
            {
                if (!earliest.HasValue || date < earliest)
                    earliest = date;
                if (!latest.HasValue || date > latest)
                    latest = date;
            }
        }

        return new HistoricalDataDateRange
        {
            Symbol = symbol,
            HasData = earliest.HasValue,
            EarliestDate = earliest,
            LatestDate = latest,
            FileCount = files.Count
        };
    }

    /// <summary>
    /// Aggregates stored trade events into OHLCV bars at the requested interval.
    /// Reads historical jsonl files for the symbol, extracts trade payloads, and buckets them by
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

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // Locate the writer's encoded directory without treating a pair separator as
        // path syntax. Match the original provider identifier inside every record.
        var fileSymbol = LookupSymbol(query.Symbol, query.UseEncodedSymbolPath);
        var candidates = FindDataFilesForSymbol(fileSymbol);
        var snapshot = _useArchive ? ClosedChartSnapshot.Create(_dataRoot, candidates, query, _timeProvider) : null;
        if (snapshot?.Read(query) is { } cached)
        {
            ct.ThrowIfCancellationRequested();
            cached.QueryTimeMs = stopwatch.ElapsedMilliseconds;
            return cached;
        }

        return await AggregateBarsAsync(query, fileSymbol, candidates, snapshot, stopwatch, ct).ConfigureAwait(false);
    }

    private async Task<HistoricalBarsResult> AggregateBarsAsync(
        HistoricalBarsQuery query, string fileSymbol, List<string> candidates, ClosedChartSnapshot? snapshot,
        System.Diagnostics.Stopwatch stopwatch, CancellationToken ct, bool allowEarlyStop = true)
    {
        // Older envelopes can be dated by receipt or local session. Include the
        // neighboring partitions, then filter the executions to the exact UTC dates.
        var fileQuery = new HistoricalDataQuery(
            Symbol: fileSymbol,
            From: query.From is { } first && first > DateOnly.MinValue ? first.AddDays(-1) : query.From,
            To: query.To is { } last && last < DateOnly.MaxValue ? last.AddDays(1) : query.To,
            DataType: query.DataType);

        // Only trades make bars. Files the layout names as another event type are not opened.
        var files = FindDataFiles(fileQuery, candidates)
            .Where(file =>
            {
                var relative = Path.GetRelativePath(_dataRoot, file);
                // Enumerate amendment partitions exactly once during native replay,
                // even for Flat layouts or an empty amendment file.
                return !HoldsOtherEventType(relative, fileSymbol) && !IsAmendmentPartition(relative);
            })
            .ToList();
        var bars = new SortedDictionary<DateTimeOffset, BarAccumulator>();
        var nativeFiles = new List<string>();
        TradePage? page = null;
        var adjacentPartitions = new HashSet<string>(StringComparer.Ordinal);
        var filesProcessed = 0;
        var failures = new List<HistoricalFileFailure>();
        var maxBars = query.MaxBars ?? 5000;
        var bucketTicks = TimeSpan.FromMinutes(query.IntervalMinutes).Ticks;
        var fromBoundary = query.From.HasValue
            ? new DateTimeOffset(query.From.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            : (DateTimeOffset?)null;
        var toBoundary = query.To is { } end && end < DateOnly.MaxValue
            ? new DateTimeOffset(end.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            : (DateTimeOffset?)null;

        // Oldest first, undated files before any dated one, so reading can stop once every bar that will
        // be returned is complete.
        var skipped = 0;
        var ordered = files
            .Select(file => (File: file, Date: ExtractDateFromPath(Path.GetRelativePath(_dataRoot, file))))
            .OrderBy(static item => item.Date ?? DateOnly.MinValue)
            .ToList();
        // Bound prefetch and fold in file order, including partial results from damaged gzip files.
        var width = Math.Clamp(Environment.ProcessorCount, 1, 4);
        DateOnly? lastCheck = null;
        for (var index = 0; index < ordered.Count && skipped == 0; index += width)
        {
            ct.ThrowIfCancellationRequested();
            var batch = ordered.GetRange(index, Math.Min(width, ordered.Count - index));
            var reads = await Task.WhenAll(batch.Select(async item =>
            {
                IReadOnlyList<TradeMinute> minutes = [];
                try
                {
                    var local = await TryReadTradeMinutesAsync(item.File, item.Date, query.Symbol,
                        value => minutes = value, ct).ConfigureAwait(false);
                    return (Minutes: minutes, NeedsReplay: !local, Failure: (Exception?)null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    return (Minutes: minutes, NeedsReplay: false, Failure: (Exception?)ex);
                }
            })).ConfigureAwait(false);

            for (var offset = 0; offset < reads.Length; offset++)
            {
                var (file, date) = batch[offset];
                if (allowEarlyStop && date is { } day && maxBars > 0 && day != lastCheck)
                {
                    lastCheck = day;
                    var complete = page is null
                        ? PageIsClosed(day)
                        : await page.IsCompleteAsync(day, bars.Keys, adjacentPartitions, ct).ConfigureAwait(false);
                    if (complete)
                    {
                        skipped = ordered.Count - index - offset;
                        break;
                    }
                }

                // Only native trades can have an envelope on a neighboring date.
                // Fold the prefetched legacy minutes in file order. Replay native
                // partitions together so amendments and overlapping feeds are visible.
                var adjacent = date < query.From || date > query.To;
                var (minutes, needsReplay, failure) = reads[offset];
                if (needsReplay)
                {
                    nativeFiles.Add(file);
                    page ??= new TradePage(this, AmendmentsInRange(candidates, fileQuery), query, bucketTicks, maxBars);
                    page.Add(file, date);
                    if (adjacent)
                        adjacentPartitions.Add(Path.GetRelativePath(_dataRoot, file));
                    continue;
                }
                try
                {
                    if (!adjacent)
                        AddMinutes(minutes, bars, bucketTicks, fromBoundary, toBoundary);
                    if (failure is null)
                        filesProcessed++;
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                if (failure is not null)
                {
                    _log.LogWarning(failure, "Failed to aggregate bars from file {File}", file);
                    failures.Add(new HistoricalFileFailure(Path.GetRelativePath(_dataRoot, file), failure.Message));
                }
            }
        }

        if (nativeFiles.Count > 0)
        {
            try
            {
                var until = skipped == 0 ? null : lastCheck;
                var selection = until is { } next ? query with { To = next.AddDays(-2) } : query;
                foreach (var change in AmendmentsInRange(FindDataFilesForSymbol(fileSymbol), fileQuery))
                {
                    files.Add(change.File);
                    if (until is null || change.Date is null || change.Date < until)
                        nativeFiles.Add(change.File);
                }
                var minutes = await ReadEffectiveMinutesAsync(nativeFiles, adjacentPartitions, selection, bucketTicks,
                    bars.ContainsKey, ct)
                    .ConfigureAwait(false);
                AddMinutes(minutes, bars, bucketTicks, fromBoundary, toBoundary);
                filesProcessed += nativeFiles.Count;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.LogWarning("Could not resolve retained trades across {FileCount} partitions ({FailureType})",
                    nativeFiles.Count, ex.GetType().Name);
                // Never fall back to an uncorrected total when a trade or amendment failed.
                bars.Clear();
                failures.Add(new HistoricalFileFailure("(trade projection)",
                    "Trade history is incomplete or contains incompatible feeds or amendments."));
            }
        }

        bool PageIsClosed(DateOnly day) => bars.Count >= maxBars &&
            IsClosedBefore(day, bars.Keys.ElementAt(maxBars - 1), bucketTicks);

        ct.ThrowIfCancellationRequested();
        // A correction may have arrived while reading the page. If a preview
        // overestimated its size, consult the remaining history exactly once.
        if (skipped > 0 && failures.Count == 0 && lastCheck is { } frontier && !PageIsClosed(frontier))
            return await AggregateBarsAsync(query, fileSymbol, FindDataFilesForSymbol(fileSymbol),
                null, stopwatch, ct, allowEarlyStop: false).ConfigureAwait(false);
        stopwatch.Stop();
        if (skipped > 0)
        {
            _log.LogDebug("Bars query reached its limit of {MaxBars} and left {SkippedFiles} later files unread", maxBars, skipped);
        }

        var takenAccumulators = bars
            .Take(maxBars)
            .Select(kvp => kvp.Value)
            .ToList();

        var orderedBars = takenAccumulators
            .Select(accumulator => accumulator.ToPoint())
            .ToList();

        var distinctSources = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var accumulator in takenAccumulators)
        {
            distinctSources.UnionWith(accumulator.Sources);
        }

        var result = new HistoricalBarsResult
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
        // A closed trade file can still be amended. Only independent legacy
        // minutes from dated files can share a disposable closed-range view.
        if (snapshot is not null && nativeFiles.Count == 0 && result.Success && filesProcessed == files.Count && files.Count > 1 &&
            ordered.All(static item => item.Date.HasValue))
            snapshot.Write(result);
        return result;
    }

    /// <summary>
    /// Whether the <c>{symbol}/{type}/...</c> layout names an event type other than trades. Any other
    /// layout, or a folder that is not an event type, is read to find out.
    /// </summary>
    private static bool HoldsOtherEventType(string relativePath, string symbol)
    {
        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Length >= 3
            && string.Equals(parts[0], symbol, StringComparison.OrdinalIgnoreCase)
            && parts[1].Length > 0 && char.IsAsciiLetter(parts[1][0])
            && Enum.TryParse<MarketEventType>(parts[1], ignoreCase: true, out var type)
            && type is not (MarketEventType.Trade or MarketEventType.Unknown);
    }

    // What could be read before a damaged file failed still reaches the caller, before the exception does.
    private async Task<bool> TryReadTradeMinutesAsync(
        string filePath, DateOnly? date, string symbol,
        Action<IReadOnlyList<TradeMinute>> onRead, CancellationToken ct)
    {
        // The exchange's day can end up to a day after its date in UTC, and compression replaces the file
        // once the day is over. Until then its content changes too often to be worth keeping.
        var isClosed = date is { } day && day.DayNumber + 1 < DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime).DayNumber;
        var version = isClosed ? StoredFileVersion.TryRead(filePath) : null;
        if (version is { } fast && string.IsNullOrWhiteSpace(_projectionDirectory) &&
            _minuteCache.Value.Find(filePath, symbol, fast) is { } warm)
        {
            onRead(warm);
            return true;
        }

        if (_useArchive && version is { } stamp && TradeMinuteArchive.Read(filePath, symbol, stamp) is { } saved)
        {
            _minuteCache.Value.Add(filePath, symbol, stamp, saved);
            onRead(saved);
            return true;
        }

        await using var file = _openRead(filePath);
        TradeMinuteProjection? projection = null;
        if (version is { } original && !string.IsNullOrWhiteSpace(_projectionDirectory) && file.CanSeek)
        {
            projection = new TradeMinuteProjection(_projectionDirectory, filePath, symbol);
            version = original with { Digest = await Sha256Digest.ComputeAsync(file, ct).ConfigureAwait(false) };
            file.Position = 0;
        }

        if (projection is not null && version is { } known && _minuteCache.Value.Find(filePath, symbol, known) is { } cached)
        {
            onRead(cached);
            return true;
        }

        if (projection is not null && version is { Digest: { } digest } identified &&
            await projection.ReadAsync(digest, ct).ConfigureAwait(false) is { } restored &&
            StoredFileVersion.TryRead(filePath) == (identified with { Digest = null }))
        {
            _minuteCache.Value.Add(filePath, symbol, identified, restored);
            onRead(restored);
            return true;
        }

        await using var gzip = filePath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(file, CompressionMode.Decompress)
            : null;
        var scanner = new TradeMinuteScanner(symbol);
        try
        {
            await scanner.ScanAsync(gzip ?? file, ct).ConfigureAwait(false);
        }
        finally
        {
            if (!scanner.RequiresTradeProjection)
                onRead(scanner.Minutes);
        }
        if (scanner.RequiresTradeProjection)
            return false;

        // Keep the result only if the file did not change while it was read.
        if (version is { } before && StoredFileVersion.TryRead(filePath) == (before with { Digest = null }))
        {
            if (projection is not null && before.Digest is { } hash)
            {
                try
                {
                    file.Position = 0;
                    if (await Sha256Digest.ComputeAsync(file, ct).ConfigureAwait(false) != hash)
                        return true;
                }
                catch (IOException)
                {
                    return true;
                }
                await projection.SaveAsync(hash, scanner.Minutes, ct).ConfigureAwait(false);
            }
            _minuteCache.Value.Add(filePath, symbol, before, scanner.Minutes);
            if (_useArchive)
                TradeMinuteArchive.Write(filePath, symbol, before, scanner.Minutes);
        }
        return true;
    }

    private static void AddMinutes(
        IReadOnlyList<TradeMinute> minutes,
        SortedDictionary<DateTimeOffset, BarAccumulator> bars,
        long bucketTicks,
        DateTimeOffset? fromBoundary,
        DateTimeOffset? toBoundary)
    {
        // Both boundaries are midnight and a bucket is a whole number of minutes, so a minute is never split.
        var startedBars = new HashSet<DateTimeOffset>();
        foreach (var minute in minutes)
        {
            if (minute.Start < fromBoundary || minute.Start >= toBoundary)
                continue;

            var bucketStart = new DateTimeOffset(minute.Start.UtcTicks - (minute.Start.UtcTicks % bucketTicks), TimeSpan.Zero);
            if (!bars.TryGetValue(bucketStart, out var accumulator))
            {
                accumulator = new BarAccumulator(bucketStart);
                bars[bucketStart] = accumulator;
            }

            if (startedBars.Add(bucketStart))
                accumulator.StartFile();
            accumulator.Add(minute);
        }
    }

    private static bool TryReadTimestamp(JsonElement element, out DateTimeOffset value)
    {
        if (element.ValueKind == JsonValueKind.String && element.TryGetDateTimeOffset(out value))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var unixMs))
        {
            // Heuristic: > ~1e12 looks like ms, otherwise treat as seconds.
            value = unixMs > 1_000_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(unixMs)
                : DateTimeOffset.FromUnixTimeSeconds(unixMs);
            return true;
        }

        value = default;
        return false;
    }

    private sealed class BarAccumulator
    {
        private readonly HashSet<string> _sources = new(StringComparer.OrdinalIgnoreCase);
        private decimal _open;
        private decimal _high;
        private decimal _low;
        private decimal _close;
        private decimal _volume;
        private int _exactSizeTradeCount;
        private decimal _pxVolume;
        private int _tradeCount;
        private bool _initialized;
        private bool _hasUnattributedEvents;
        private int _closeOrdinal = -1;
        private bool? _isAdjusted;

        public BarAccumulator(DateTimeOffset start)
        {
            Start = start;
        }

        public DateTimeOffset Start { get; }

        /// <summary>Distinct non-null provenance labels of the events folded into this bucket.</summary>
        public IReadOnlyCollection<string> Sources => _sources;

        /// <summary>Trades of the next file follow every trade already folded in.</summary>
        public void StartFile() => _closeOrdinal = -1;

        /// <summary>Folds in the next minute of the current file, in the order of their first trades.</summary>
        public void Add(TradeMinute minute)
        {
            if (!_initialized)
            {
                _open = minute.Open;
                _high = minute.High;
                _low = minute.Low;
                _isAdjusted = minute.IsAdjusted;
                _initialized = true;
            }
            else
            {
                _high = Math.Max(_high, minute.High);
                _low = Math.Min(_low, minute.Low);
                // Regime folding: the bucket keeps a regime only while every contributing event
                // agrees on one; any disagreement or undeclared regime collapses to null (unknown).
                if (_isAdjusted != minute.IsAdjusted)
                    _isAdjusted = null;
            }

            if (minute.LastOrdinal > _closeOrdinal)
            {
                _close = minute.Close;
                _closeOrdinal = minute.LastOrdinal;
            }

            _volume += minute.Volume;
            _exactSizeTradeCount += minute.ExactSizeTradeCount;
            _pxVolume += minute.PriceVolume;
            _tradeCount += minute.TradeCount;
            _hasUnattributedEvents |= minute.HasUnattributedEvents;
            _sources.UnionWith(minute.Sources);
        }

        public HistoricalBarPoint ToPoint()
        {
            var vwap = _volume > 0 ? _pxVolume / _volume : _close;
            var source = _sources.Count switch
            {
                0 => null,
                1 when !_hasUnattributedEvents => _sources.First(),
                _ => HistoricalBarPoint.MixedSources
            };
            return new HistoricalBarPoint(Start, _open, _high, _low, _close, _volume, vwap, _tradeCount, source, _isAdjusted,
                ExactSizeTradeCount: _exactSizeTradeCount);
        }
    }

    private static string LookupSymbol(string symbol, bool useEncodedSymbolPath)
    {
        if (!useEncodedSymbolPath)
            return symbol;
        if (!JsonlStoragePolicy.IsMarketPair(symbol))
            throw new ArgumentException("Invalid market pair.", nameof(symbol));
        return JsonlStoragePolicy.SymbolPathSegment(symbol);
    }

    private List<string> FindDataFiles(HistoricalDataQuery query, List<string>? candidates = null)
    {
        var files = candidates ?? FindDataFilesForSymbol(LookupSymbol(query.Symbol, query.UseEncodedSymbolPath));

        // Filter by data type if specified
        if (!string.IsNullOrWhiteSpace(query.DataType))
        {
            files = files.Where(f =>
                f.Contains($"_{query.DataType}_", StringComparison.OrdinalIgnoreCase) ||
                f.Contains($"/{query.DataType}/", StringComparison.OrdinalIgnoreCase) ||
                f.Contains($"\\{query.DataType}\\", StringComparison.OrdinalIgnoreCase)
            ).ToList();
        }

        // Filter by date range
        if (query.From.HasValue || query.To.HasValue)
        {
            files = files.Where(f =>
            {
                var date = ExtractDateFromPath(Path.GetRelativePath(_dataRoot, f));
                if (!date.HasValue)
                    return true; // Include if can't determine date

                if (query.From.HasValue && date < query.From)
                    return false;
                if (query.To.HasValue && date > query.To)
                    return false;
                return true;
            }).ToList();
        }

        return files.OrderBy(f => f).ToList();
    }

    /// <summary>
    /// Whether <paramref name="symbol"/> can be used as a single directory or file-name component.
    /// A symbol is spliced into paths and search patterns under the data root, so path syntax
    /// (separators, a drive or stream colon, <c>.</c> and <c>..</c>) and wildcards are refused.
    /// Punctuation that is not path syntax, as in <c>BRK.B</c>, <c>ES=F</c> or <c>^VIX</c>, is allowed.
    /// </summary>
    public static bool IsSafeSymbolPathComponent(string? symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol) || symbol.Length > 64 || symbol is "." or "..")
            return false;

        foreach (var ch in symbol)
        {
            if (char.IsControl(ch) || ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                return false;
        }

        return true;
    }

    private List<string> FindDataFilesForSymbol(string symbol)
    {
        if (!IsSafeSymbolPathComponent(symbol))
            throw new ArgumentException("Symbol is not a valid historical data name.", nameof(symbol));

        var files = new List<string>();

        if (!Directory.Exists(_dataRoot))
            return files;

        // BySymbol convention: {root}/{symbol}/**/*.jsonl[.gz]
        var symbolDir = Path.Combine(_dataRoot, symbol);
        if (Directory.Exists(symbolDir))
        {
            files.AddRange(Directory.GetFiles(symbolDir, "*.jsonl", SearchOption.AllDirectories));
            files.AddRange(Directory.GetFiles(symbolDir, "*.jsonl.gz", SearchOption.AllDirectories));
        }

        // Flat convention: {root}/*{symbol}*.jsonl[.gz]
        files.AddRange(Directory.GetFiles(_dataRoot, $"*{symbol}*.jsonl", SearchOption.TopDirectoryOnly));
        files.AddRange(Directory.GetFiles(_dataRoot, $"*{symbol}*.jsonl.gz", SearchOption.TopDirectoryOnly));

        // Historical directory
        var historicalDir = Path.Combine(_dataRoot, "historical");
        if (Directory.Exists(historicalDir))
        {
            files.AddRange(Directory.GetFiles(historicalDir, $"*{symbol}*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".jsonl") || f.EndsWith(".jsonl.gz")));
        }

        var distinct = files.Distinct().ToList();
        foreach (var file in distinct)
            RequireInsideDataRootWithoutLinks(file);
        return distinct;
    }

    /// <summary>
    /// Refuses a discovered file that resolves outside the data root or is reached through a
    /// symbolic link below it. The configured root itself is trusted and may be a link.
    /// </summary>
    private void RequireInsideDataRootWithoutLinks(string file)
    {
        var root = Path.GetFullPath(_dataRoot);
        var fullPath = Path.GetFullPath(file);
        if (!IsInsideDataRoot(root, fullPath))
            throw new UnauthorizedAccessException("Historical data file is outside the configured data root.");

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var trimmedRoot = Path.TrimEndingDirectorySeparator(root);
        for (var current = fullPath;
             current is not null && !string.Equals(Path.TrimEndingDirectorySeparator(current), trimmedRoot, comparison);
             current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Retention or compression removed it after discovery. It is not a link to refuse;
                // the per-file read reports the missing file without failing the whole request.
                return;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Historical data cannot be read through a symbolic link.");
        }
    }

    /// <summary>
    /// Whether <paramref name="fullPath"/> lies strictly below <paramref name="dataRoot"/>. Both are
    /// full paths. A filesystem root such as <c>/</c> or <c>D:\\</c> keeps its trailing separator,
    /// so the separator is appended only when the root does not already end with one.
    /// </summary>
    public static bool IsInsideDataRoot(string dataRoot, string fullPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = Path.EndsInDirectorySeparator(dataRoot) ? dataRoot : dataRoot + Path.DirectorySeparatorChar;
        return fullPath.Length > prefix.Length && fullPath.StartsWith(prefix, comparison);
    }

    /// <summary>
    /// Reads up to <paramref name="room"/> matching records after passing over <paramref name="skip"/> of
    /// them, then looks for one more in this file to tell whether the page is the last. When the file fails
    /// partway, the records before that point still count and are returned, so that an offset means the same
    /// on every page.
    /// </summary>
    private async Task<(List<HistoricalDataRecord> Records, int Skipped, bool HasMore, Exception? Failure)> ReadDataFileAsync(
        string filePath,
        HistoricalDataQuery query,
        int skip,
        int room,
        CancellationToken ct)
    {
        var records = new List<HistoricalDataRecord>();
        var skipped = 0;
        Stream? stream = null;

        try
        {
            stream = _openRead(filePath);
            if (filePath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            {
                stream = new GZipStream(stream, CompressionMode.Decompress);
            }

            using var reader = new StreamReader(stream);
            string? line;
            var lineNumber = 0;

            while ((line = await reader.ReadLineAsync(ct)) != null)
            {
                lineNumber++;

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    var record = ParseRecord(line, filePath, lineNumber);
                    if (record == null || !MatchesQuery(record, query))
                        continue;
                    if (skipped < skip)
                        skipped++;
                    else if (records.Count < room)
                        records.Add(record);
                    else
                        return (records, skipped, true, null);
                }
                catch (JsonException)
                {
                    // Skip malformed lines
                }
            }
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            if (records.Count < room || skipped < skip)
                return (records, skipped, false, ex);

            // The page is complete. There is more here that cannot be read, and the next page reports it.
            _log.LogDebug(ex, "Could not read past a complete page in file {File}", filePath);
            return (records, skipped, true, null);
        }
        finally
        {
            stream?.Dispose();
        }

        return (records, skipped, false, null);
    }

    private HistoricalDataRecord? ParseRecord(string line, string filePath, int lineNumber)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;

        return new HistoricalDataRecord
        {
            SourceFile = Path.GetFileName(filePath),
            LineNumber = lineNumber,
            Timestamp = ReadRecordTimestamp(root),
            Symbol = ReadRecordSymbol(root),
            EventType = ReadEventType(root),
            RawJson = line
        };
    }

    private static DateTimeOffset ReadRecordTimestamp(JsonElement root)
    {
        if (root.TryGetProperty("timestamp", out var ts) && TryReadTimestamp(ts, out var timestamp))
        {
            return timestamp;
        }

        if (root.TryGetProperty("payload", out var payload) &&
            payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("timestamp", out var payloadTs) &&
            TryReadTimestamp(payloadTs, out timestamp))
        {
            return timestamp;
        }

        // Scheduled backfills used to store bare bars, dated only by session.
        if (root.TryGetProperty("sessionDate", out var session) && session.ValueKind == JsonValueKind.String &&
            DateOnly.TryParseExact(session.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        }

        return default;
    }

    private static string? ReadRecordSymbol(JsonElement root)
    {
        if (root.TryGetProperty("canonicalSymbol", out var canonical) && canonical.ValueKind == JsonValueKind.String)
            return canonical.GetString();

        if (root.TryGetProperty("symbol", out var sym) && sym.ValueKind == JsonValueKind.String)
        {
            return sym.GetString();
        }

        if (root.TryGetProperty("payload", out var payload) &&
            payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("symbol", out var payloadSym) &&
            payloadSym.ValueKind == JsonValueKind.String)
        {
            return payloadSym.GetString();
        }

        return null;
    }

    private static string? ReadEventType(JsonElement root)
    {
        if (root.TryGetProperty("type", out var type))
        {
            if (type.ValueKind == JsonValueKind.String)
            {
                return type.GetString();
            }

            if (type.ValueKind == JsonValueKind.Number && type.TryGetInt32(out var numericType))
            {
                if (numericType is >= byte.MinValue and <= byte.MaxValue)
                {
                    var eventType = (MarketEventType)numericType;
                    if (Enum.IsDefined(eventType))
                    {
                        return eventType.ToString();
                    }
                }

                return numericType.ToString(CultureInfo.InvariantCulture);
            }
        }

        if (root.TryGetProperty("payload", out var payload) &&
            payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("kind", out var kind) &&
            kind.ValueKind == JsonValueKind.String)
        {
            return kind.GetString();
        }

        return root.TryGetProperty("sessionDate", out _) ? nameof(MarketEventType.HistoricalBar) : null;
    }

    private static bool MatchesQuery(HistoricalDataRecord record, HistoricalDataQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.Symbol) &&
            !string.Equals(record.Symbol, query.Symbol, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (query.From.HasValue)
        {
            var recordDate = DateOnly.FromDateTime(record.Timestamp.DateTime);
            if (recordDate < query.From)
                return false;
        }

        if (query.To.HasValue)
        {
            var recordDate = DateOnly.FromDateTime(record.Timestamp.DateTime);
            if (recordDate > query.To)
                return false;
        }

        return true;
    }

    private static DateOnly? ExtractDateFromPath(string path)
    {
        // Try to find date patterns in path: YYYY-MM-DD, YYYYMMDD, etc.
        var patterns = new[]
        {
            @"(\d{4})-(\d{2})-(\d{2})",  // 2024-01-15
            @"(\d{4})(\d{2})(\d{2})",     // 20240115
        };

        foreach (var pattern in patterns)
        {
            var match = System.Text.RegularExpressions.Regex.Match(path, pattern);
            if (match.Success)
            {
                if (int.TryParse(match.Groups[1].Value, out var year) &&
                    int.TryParse(match.Groups[2].Value, out var month) &&
                    int.TryParse(match.Groups[3].Value, out var day))
                {
                    try
                    {
                        return new DateOnly(year, month, day);
                    }
                    catch
                    {
                        // Invalid date
                    }
                }
            }
        }

        return null;
    }

    private static bool IsLikelySymbolName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (JsonlStoragePolicy.IsMarketPair(value))
            return true;
        if (value.Length > 20)
            return value.Length == 21 &&
                SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.OccOptionSymbol, value, out _);

        foreach (var ch in value)
        {
            if (!char.IsUpper(ch) && !char.IsDigit(ch) && ch != '.' && ch != '-')
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Query parameters for historical data.
/// </summary>
public sealed record HistoricalDataQuery(
    string Symbol,
    DateOnly? From = null,
    DateOnly? To = null,
    string? DataType = null,
    int? Skip = null,
    int? Limit = null
)
{
    /// <summary>Use the writer's encoded path for an explicitly validated asset pair.</summary>
    public bool UseEncodedSymbolPath { get; init; }
}

/// <summary>
/// Result of a historical data query.
/// </summary>
public sealed class HistoricalDataQueryResult
{
    public bool Success { get; set; }
    /// <summary>Recovered records exist, but one or more source files failed. Success remains false.</summary>
    public bool IsPartial { get; set; }
    public List<HistoricalFileFailure> FileFailures { get; set; } = new();
    public string? Message { get; set; }
    public string? Symbol { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public string? DataType { get; set; }
    /// <summary>Records in this page, not in the whole range.</summary>
    public int TotalRecords { get; set; }
    /// <summary>
    /// More records may follow this page. Ask again with <c>Skip</c> raised by <see cref="TotalRecords"/>.
    /// When the page became full at the end of a file, the files after it are not read, so the next page
    /// can be empty. When false, no more follow.
    /// </summary>
    public bool HasMore { get; set; }
    public int FilesProcessed { get; set; }
    public int TotalFiles { get; set; }
    public long QueryTimeMs { get; set; }
    public List<HistoricalDataRecord> Records { get; set; } = new();
}

/// <summary>A failed historical source, relative to the configured data root.</summary>
public sealed record HistoricalFileFailure(string SourceFile, string Error);

/// <summary>
/// A single record from historical data.
/// </summary>
public sealed class HistoricalDataRecord
{
    public string? SourceFile { get; set; }
    public int LineNumber { get; set; }
    public DateTimeOffset Timestamp { get; set; }
    public string? Symbol { get; set; }
    public string? EventType { get; set; }
    public string? RawJson { get; set; }
}

/// <summary>
/// Date range information for available data.
/// </summary>
public sealed class HistoricalDataDateRange
{
    public string? Symbol { get; set; }
    public bool HasData { get; set; }
    public DateOnly? EarliestDate { get; set; }
    public DateOnly? LatestDate { get; set; }
    public int FileCount { get; set; }
}

/// <summary>
/// Query parameters for aggregated OHLCV bars.
/// </summary>
public sealed record HistoricalBarsQuery(
    string Symbol,
    int IntervalMinutes,
    DateOnly? From = null,
    DateOnly? To = null,
    string? DataType = null,
    int? MaxBars = null
)
{
    /// <summary>Locate a pair by its single encoded storage segment. Raw path syntax stays forbidden.</summary>
    public bool UseEncodedSymbolPath { get; init; }
}

/// <summary>
/// A single OHLCV bar.
/// <para>
/// <c>Source</c> is the provenance label of the stored events aggregated into the bucket:
/// the vendor label when every contributing event carries the same one, the documented
/// <see cref="MixedSources"/> sentinel when the bucket folds together more than one
/// provenance state (two different vendors, or labeled plus unlabeled events), and
/// <see langword="null"/> when no contributing event was labeled — provenance unknown.
/// </para>
/// <para>
/// <c>IsAdjusted</c> is the price-adjustment regime (<see cref="HistoricalBar.IsAdjusted"/>
/// semantics): <see langword="true"/>/<see langword="false"/> only when every contributing
/// event declares that same regime; any mixing or undeclared regime collapses to the honest
/// <see langword="null"/> (unknown). There is deliberately no "mixed" sentinel for the
/// regime — a bool? cannot express one honestly, so unknown and mixed share null.
/// </para>
/// </summary>
public sealed record HistoricalBarPoint(
    DateTimeOffset Start,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal Volume,
    decimal Vwap,
    int TradeCount,
    string? Source = null,
    bool? IsAdjusted = null,
    // Count only prints with explicit exact size evidence, including zero when all prints are legacy.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    int ExactSizeTradeCount = 0
)
{
    /// <summary>
    /// Sentinel <see cref="Source"/> value for a bucket whose contributing events do not share
    /// a single provenance state (multiple vendors, or labeled mixed with unlabeled events).
    /// Distinct from <see langword="null"/>, which means no contributing event was labeled.
    /// </summary>
    public const string MixedSources = "mixed";
}

/// <summary>
/// Result of a historical bars aggregation query.
/// </summary>
public sealed class HistoricalBarsResult
{
    public bool Success { get; set; }
    /// <summary>Recovered bars exist, but one or more source files failed. Success remains false.</summary>
    public bool IsPartial { get; set; }
    public List<HistoricalFileFailure> FileFailures { get; set; } = new();
    public string? Message { get; set; }
    public string? Symbol { get; set; }
    public int IntervalMinutes { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public int TotalBars { get; set; }
    public int FilesProcessed { get; set; }
    public int TotalFiles { get; set; }
    public long QueryTimeMs { get; set; }
    public List<HistoricalBarPoint> Bars { get; set; } = new();

    /// <summary>
    /// Distinct provenance labels observed across the returned bars' contributing events,
    /// sorted case-insensitively. Unlabeled events contribute nothing here — the per-bar
    /// <see cref="HistoricalBarPoint.Source"/> nulls already disclose them — so an empty
    /// list with non-empty <see cref="Bars"/> means the series is entirely unattributed.
    /// </summary>
    public List<string> Sources { get; set; } = new();
}
