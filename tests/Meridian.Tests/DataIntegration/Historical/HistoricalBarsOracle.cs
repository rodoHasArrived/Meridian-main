using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.DataIntegration.Historical;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.DataIntegration.Historical;

/// <summary>
/// The bar reader as it was on main at a6823f540, before files were read by minute: one string and one
/// <see cref="JsonDocument"/> per line, every file read on each request, reading ends once the limit is
/// reached. Kept unchanged, less the path checks, as the reference for
/// <see cref="HistoricalBarsEquivalenceTests"/>. Do not improve it.
/// </summary>
internal sealed class HistoricalBarsOracle(string dataRoot)
{
    private readonly ILogger _log = NullLogger.Instance;
    private readonly string _dataRoot = dataRoot;
    private readonly Func<string, Stream> _openRead = static path => new FileStream(
        path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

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

        var fileQuery = new HistoricalDataQuery(
            Symbol: query.Symbol,
            From: query.From,
            To: query.To,
            DataType: query.DataType);

        var files = FindDataFiles(fileQuery);
        var bars = new SortedDictionary<DateTimeOffset, BarAccumulator>();
        var filesProcessed = 0;
        var failures = new List<HistoricalFileFailure>();
        var maxBars = query.MaxBars ?? 5000;
        var bucketTicks = TimeSpan.FromMinutes(query.IntervalMinutes).Ticks;
        var fromBoundary = query.From.HasValue
            ? new DateTimeOffset(query.From.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            : (DateTimeOffset?)null;
        var toBoundary = query.To.HasValue
            ? new DateTimeOffset(query.To.Value.ToDateTime(TimeOnly.MinValue).AddDays(1), TimeSpan.Zero)
            : (DateTimeOffset?)null;

        // Oldest first, undated files before any dated one, so reading can stop once every bar that will
        // be returned is complete.
        var skipped = 0;
        var ordered = files
            .Select(file => (File: file, Date: ExtractDateFromPath(Path.GetRelativePath(_dataRoot, file))))
            .OrderBy(static item => item.Date ?? DateOnly.MinValue)
            .ToList();
        for (var index = 0; index < ordered.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var (file, date) = ordered[index];
            if (date is { } day && bars.Count >= maxBars && maxBars > 0 && StartsAfter(day, bars.Keys.ElementAt(maxBars - 1)))
            {
                skipped = ordered.Count - index;
                break;
            }

            try
            {
                await AggregateTradesFromFileAsync(
                    file,
                    bars,
                    bucketTicks,
                    fromBoundary,
                    toBoundary,
                    query.Symbol,
                    ct).ConfigureAwait(false);
                filesProcessed++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Failed to aggregate bars from file {File}", file);
                failures.Add(new HistoricalFileFailure(Path.GetRelativePath(_dataRoot, file), ex.Message));
            }
        }

        // A file's date can be the exchange's day rather than UTC's, so leave a day between them.
        bool StartsAfter(DateOnly day, DateTimeOffset lastReturnedBar) =>
            day.ToDateTime(TimeOnly.MinValue) - lastReturnedBar.UtcDateTime
                > TimeSpan.FromDays(1) + TimeSpan.FromTicks(bucketTicks);

        ct.ThrowIfCancellationRequested();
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

    private async Task AggregateTradesFromFileAsync(
        string filePath,
        SortedDictionary<DateTimeOffset, BarAccumulator> bars,
        long bucketTicks,
        DateTimeOffset? fromBoundary,
        DateTimeOffset? toBoundary,
        string symbol,
        CancellationToken ct)
    {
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
            while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) != null)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (!TryExtractTrade(line, symbol, out var ts, out var price, out var size, out var source, out var isAdjusted))
                {
                    continue;
                }

                if (fromBoundary is { } fromTs && ts < fromTs)
                    continue;
                if (toBoundary is { } toTs && ts >= toTs)
                    continue;

                var bucketStartTicks = ts.UtcTicks - (ts.UtcTicks % bucketTicks);
                var bucketStart = new DateTimeOffset(bucketStartTicks, TimeSpan.Zero);

                if (!bars.TryGetValue(bucketStart, out var accumulator))
                {
                    accumulator = new BarAccumulator(bucketStart);
                    bars[bucketStart] = accumulator;
                }

                accumulator.Add(price, size, source, isAdjusted);
            }
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private static bool TryExtractTrade(
        string line,
        string symbol,
        out DateTimeOffset timestamp,
        out decimal price,
        out long size,
        out string? source,
        out bool? isAdjusted)
    {
        timestamp = default;
        price = 0m;
        size = 0L;
        source = null;
        isAdjusted = null;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (!IsTradeEvent(root))
            {
                return false;
            }

            if (!root.TryGetProperty("symbol", out var symbolEl) || symbolEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var lineSymbol = symbolEl.GetString();
            if (lineSymbol is null || !string.Equals(lineSymbol, symbol, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!payload.TryGetProperty("price", out var priceEl) || !TryReadDecimal(priceEl, out price) || price <= 0m)
            {
                return false;
            }

            if (!payload.TryGetProperty("size", out var sizeEl) || !TryReadInt64(sizeEl, out size) || size < 0)
            {
                return false;
            }

            source = ReadEventSource(root);
            isAdjusted = ReadAdjustmentRegime(payload);

            // Prefer payload timestamp (event time) if present; fall back to top-level timestamp.
            if (payload.TryGetProperty("timestamp", out var payloadTs) && TryReadTimestamp(payloadTs, out timestamp))
            {
                return true;
            }

            if (root.TryGetProperty("timestamp", out var topTs) && TryReadTimestamp(topTs, out timestamp))
            {
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsTradeEvent(JsonElement root)
    {
        if (root.TryGetProperty("type", out var typeEl))
        {
            switch (typeEl.ValueKind)
            {
                case JsonValueKind.Number:
                    if (typeEl.TryGetInt32(out var typeNum) && typeNum == 3)
                        return true;
                    break;
                case JsonValueKind.String:
                    if (string.Equals(typeEl.GetString(), "Trade", StringComparison.OrdinalIgnoreCase))
                        return true;
                    break;
            }
        }

        if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
        {
            if (payload.TryGetProperty("kind", out var kindEl) && kindEl.ValueKind == JsonValueKind.String)
            {
                return string.Equals(kindEl.GetString(), "trade", StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    /// <summary>
    /// Reads the stored provenance label from the event envelope's top-level <c>source</c>
    /// property. Missing, blank, and the at-rest <see cref="MarketDataSources.Unknown"/>
    /// sentinel all collapse to <see langword="null"/>: the read model has exactly one
    /// representation of "provenance unknown".
    /// </summary>
    private static string? ReadEventSource(JsonElement root)
    {
        if (!root.TryGetProperty("source", out var sourceEl) || sourceEl.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var source = sourceEl.GetString();
        if (string.IsNullOrWhiteSpace(source) ||
            string.Equals(source, MarketDataSources.Unknown, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return source;
    }

    /// <summary>
    /// Reads the price-adjustment regime declared by the stored payload's <c>isAdjusted</c>
    /// property when one is present (<see cref="HistoricalBar.IsAdjusted"/> semantics: true =
    /// split/dividend adjusted, false = raw exchange prices). Payloads that do not declare a
    /// regime — including every plain trade print today — propagate the honest
    /// <see langword="null"/> (unknown).
    /// </summary>
    private static bool? ReadAdjustmentRegime(JsonElement payload)
    {
        if (!payload.TryGetProperty("isAdjusted", out var adjustedEl))
        {
            return null;
        }

        return adjustedEl.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static bool TryReadDecimal(JsonElement element, out decimal value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetDecimal(out value);
            case JsonValueKind.String:
                return decimal.TryParse(element.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
            default:
                value = 0m;
                return false;
        }
    }

    private static bool TryReadInt64(JsonElement element, out long value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetInt64(out value);
            case JsonValueKind.String:
                return long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            default:
                value = 0L;
                return false;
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
        private long _volume;
        private decimal _pxVolume;
        private int _tradeCount;
        private bool _initialized;
        private bool _hasUnattributedEvents;
        private bool _adjustmentInitialized;
        private bool? _isAdjusted;

        public BarAccumulator(DateTimeOffset start)
        {
            Start = start;
        }

        public DateTimeOffset Start { get; }

        /// <summary>Distinct non-null provenance labels of the events folded into this bucket.</summary>
        public IReadOnlyCollection<string> Sources => _sources;

        public void Add(decimal price, long size, string? source, bool? isAdjusted)
        {
            if (!_initialized)
            {
                _open = price;
                _high = price;
                _low = price;
                _initialized = true;
            }
            else
            {
                if (price > _high)
                    _high = price;
                if (price < _low)
                    _low = price;
            }

            _close = price;
            if (size > 0)
            {
                _volume += size;
                _pxVolume += price * size;
            }
            _tradeCount++;

            if (source is null)
            {
                _hasUnattributedEvents = true;
            }
            else
            {
                _sources.Add(source);
            }

            // Regime folding: the bucket keeps a regime only while every contributing event
            // agrees on one; any disagreement or undeclared regime collapses to null (unknown).
            if (!_adjustmentInitialized)
            {
                _isAdjusted = isAdjusted;
                _adjustmentInitialized = true;
            }
            else if (_isAdjusted != isAdjusted)
            {
                _isAdjusted = null;
            }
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
            return new HistoricalBarPoint(Start, _open, _high, _low, _close, _volume, vwap, _tradeCount, source, _isAdjusted);
        }
    }

    private List<string> FindDataFiles(HistoricalDataQuery query)
    {
        var files = FindDataFilesForSymbol(query.Symbol);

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

    private List<string> FindDataFilesForSymbol(string symbol)
    {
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
        return distinct;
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
}
