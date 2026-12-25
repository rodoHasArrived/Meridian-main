using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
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
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly Func<string, Stream> _openRead;
    private readonly TimeProvider _time;
    private readonly HistoricalMinuteBarCache _minuteBars;

    public HistoricalDataQueryService(
        string dataRoot,
        ILogger<HistoricalDataQueryService>? log = null)
        : this(dataRoot, log, OpenShared)
    {
    }

    /// <summary>
    /// The live sink keeps the current day's file open for writing, which <see cref="File.OpenRead"/> refuses on Windows.
    /// </summary>
    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal HistoricalDataQueryService(
        string dataRoot, ILogger<HistoricalDataQueryService>? log, Func<string, Stream> openRead,
        TimeProvider? time = null, HistoricalMinuteBarCache? minuteBars = null)
    {
        _time = time ?? TimeProvider.System;
        _minuteBars = minuteBars ?? new HistoricalMinuteBarCache();
        _dataRoot = dataRoot;
        _openRead = openRead;
        _log = log ?? NullLogger<HistoricalDataQueryService>.Instance;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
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
            var dirName = Path.GetFileName(dir);
            if (IsLikelySymbolName(dirName) &&
                Directory.GetFiles(dir, "*.jsonl*", SearchOption.AllDirectories).Length > 0)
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
            if (parts.Length > 0 && IsLikelySymbolName(parts[0]))
            {
                symbols.Add(parts[0].ToUpperInvariant());
            }
        }

        return symbols.OrderBy(s => s).ToList();
    }

    /// <summary>
    /// Gets date range for available data for a symbol.
    /// </summary>
    public HistoricalDataDateRange GetDateRange(string symbol)
    {
        var files = FindDataFilesForSymbol(symbol);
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
        if (root.TryGetProperty("timestamp", out var ts) && HistoricalTradeLineReader.TryReadTimestamp(ts, out var timestamp))
        {
            return timestamp;
        }

        if (root.TryGetProperty("payload", out var payload) &&
            payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("timestamp", out var payloadTs) &&
            HistoricalTradeLineReader.TryReadTimestamp(payloadTs, out timestamp))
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
        if (string.IsNullOrWhiteSpace(value) || value.Length > 20)
        {
            return false;
        }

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
/// Query parameters for historical data. <paramref name="Skip"/> and <paramref name="Limit"/> count the
/// records that match the other parameters, over all files in order of their paths. Without a limit every
/// record is returned, so callers that serve requests set one.
/// </summary>
public sealed record HistoricalDataQuery(
    string Symbol,
    DateOnly? From = null,
    DateOnly? To = null,
    string? DataType = null,
    int? Skip = null,
    int? Limit = null
);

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
/// Query parameters for aggregated OHLCV bars. Set <paramref name="ForDisplay"/> for charts only. It lets
/// the service reuse bars it holds in memory for closed files, where a change is noticed from file system
/// metadata and not from content. Backtests, accounting and valuation must leave it off, so that every
/// file is read.
/// </summary>
public sealed record HistoricalBarsQuery(
    string Symbol,
    int IntervalMinutes,
    DateOnly? From = null,
    DateOnly? To = null,
    string? DataType = null,
    int? MaxBars = null,
    bool ForDisplay = false
);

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
    long Volume,
    decimal Vwap,
    int TradeCount,
    string? Source = null,
    bool? IsAdjusted = null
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
