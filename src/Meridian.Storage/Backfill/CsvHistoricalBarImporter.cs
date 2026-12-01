using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Archival;
using Meridian.Storage.Policies;

namespace Meridian.Storage.Backfill;

/// <summary>Outcome of a CSV daily-bar import.</summary>
/// <param name="Symbol">Symbol the bars were stored under.</param>
/// <param name="BarCount">Number of bars written.</param>
/// <param name="FirstSession">Earliest session date imported.</param>
/// <param name="LastSession">Latest session date imported.</param>
/// <param name="ZeroVolumeDays">Imported sessions that traded no shares.</param>
/// <param name="Path">File the bars were appended to.</param>
public sealed record CsvHistoricalBarImportResult(
    string Symbol,
    int BarCount,
    DateOnly FirstSession,
    DateOnly LastSession,
    int ZeroVolumeDays,
    string Path);

/// <summary>
/// Imports user-supplied daily OHLCV history from a CSV file into the local JSONL store as
/// replayable market events, so backtests can run on it.
/// </summary>
/// <remarks>
/// <para>
/// The file needs a header row. Columns are matched by name, case-insensitively, in any order:
/// <c>date</c> and <c>close</c> are required; <c>open</c>, <c>high</c>, <c>low</c> default to the
/// close when absent or blank; <c>volume</c> defaults to zero. Other columns are ignored.
/// </para>
/// <para>
/// The import is all-or-nothing: any malformed row, duplicate date, or bar that fails OHLC
/// validation rejects the whole file before anything is written, and the error names the line.
/// Zero-volume sessions are kept, because "nothing traded" is information a strategy needs.
/// </para>
/// </remarks>
public static class CsvHistoricalBarImporter
{
    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd", "yyyy/MM/dd", "yyyyMMdd", "M/d/yyyy", "MM/dd/yyyy",
        "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ssZ"
    ];

    /// <summary>Parses CSV text into bars sorted by session date.</summary>
    /// <exception cref="FormatException">The file is empty, lacks a required column, or contains an invalid row.</exception>
    public static IReadOnlyList<HistoricalBar> Parse(
        TextReader reader,
        string symbol,
        string source = "csv-import",
        HistoricalPriceBasis priceBasis = HistoricalPriceBasis.Unknown)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        var normalizedSymbol = symbol.Trim().ToUpperInvariant();
        var header = reader.ReadLine() ?? throw new FormatException("The CSV file is empty.");
        var delimiter = header.Contains('\t') ? '\t' : header.Contains(';') && !header.Contains(',') ? ';' : ',';
        var columns = SplitLine(header, delimiter)
            .Select((name, index) => (Name: NormalizeHeader(name), index))
            .GroupBy(column => column.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().index, StringComparer.Ordinal);

        var dateColumn = FindColumn(columns, "date", "timestamp", "sessiondate", "time")
            ?? throw new FormatException("The CSV header has no 'date' column.");
        var closeColumn = FindColumn(columns, "close", "last", "price")
            ?? throw new FormatException("The CSV header has no 'close' column.");
        var openColumn = FindColumn(columns, "open");
        var highColumn = FindColumn(columns, "high");
        var lowColumn = FindColumn(columns, "low");
        var volumeColumn = FindColumn(columns, "volume", "vol");

        var rows = new List<(DateOnly Date, decimal Open, decimal High, decimal Low, decimal Close, long Volume, int Line)>();
        var seen = new Dictionary<DateOnly, int>();
        var lineNumber = 1;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var fields = SplitLine(line, delimiter);
            var date = ParseDate(Field(fields, dateColumn), lineNumber);
            var close = ParsePrice(Field(fields, closeColumn), "close", lineNumber)
                ?? throw new FormatException($"Line {lineNumber}: close is missing.");
            var open = ParsePrice(Field(fields, openColumn), "open", lineNumber) ?? close;
            var high = ParsePrice(Field(fields, highColumn), "high", lineNumber) ?? Math.Max(open, close);
            var low = ParsePrice(Field(fields, lowColumn), "low", lineNumber) ?? Math.Min(open, close);
            var volume = ParseVolume(Field(fields, volumeColumn), lineNumber);

            if (seen.TryGetValue(date, out var firstLine))
                throw new FormatException($"Line {lineNumber}: duplicate date {date:yyyy-MM-dd} (first seen on line {firstLine}).");
            seen[date] = lineNumber;
            rows.Add((date, open, high, low, close, volume, lineNumber));
        }

        if (rows.Count == 0)
            throw new FormatException("The CSV file has a header but no data rows.");

        rows.Sort((left, right) => left.Date.CompareTo(right.Date));
        var bars = new List<HistoricalBar>(rows.Count);
        var sequence = 0L;
        foreach (var row in rows)
        {
            try
            {
                bars.Add(new HistoricalBar(
                    normalizedSymbol, row.Date, row.Open, row.High, row.Low, row.Close, row.Volume,
                    source, ++sequence, PriceBasis: priceBasis));
            }
            catch (ArgumentException ex)
            {
                throw new FormatException($"Line {row.Line}: {ex.Message}", ex);
            }
        }

        return bars;
    }

    /// <summary>
    /// Parses <paramref name="csvPath"/> and appends its bars to the JSONL store under
    /// <paramref name="dataRoot"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The store already holds historical bars for the symbol. A second set would replay every
    /// session twice, so the existing files must be removed first.
    /// </exception>
    public static async Task<CsvHistoricalBarImportResult> ImportAsync(
        string csvPath,
        string dataRoot,
        string symbol,
        string source = "csv-import",
        HistoricalPriceBasis priceBasis = HistoricalPriceBasis.Unknown,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(csvPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);

        IReadOnlyList<HistoricalBar> bars;
        using (var reader = new StreamReader(csvPath))
        {
            bars = Parse(reader, symbol, source, priceBasis);
        }

        // Bars are stored as market events, the record shape replay and backtests read, under the
        // standard by-symbol layout: {root}/{symbol}/HistoricalBar/bars_csv_{firstSession}.jsonl.
        var events = bars
            .Select(bar => MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, source, bar.SequenceNumber))
            .ToArray();
        var policy = new JsonlStoragePolicy(new StorageOptions
        {
            RootPath = dataRoot,
            NamingConvention = FileNamingConvention.BySymbol,
            DatePartition = DatePartition.Daily,
            FilePrefix = "bars_csv"
        });
        var path = policy.GetPath(events[0]);
        var barDirectory = Path.GetDirectoryName(path)!;
        if (Directory.Exists(barDirectory) && Directory.EnumerateFiles(barDirectory).Any())
        {
            throw new InvalidOperationException(
                $"Historical bars for {bars[0].Symbol} already exist under '{barDirectory}'. " +
                "Remove them before importing; a second set of bars would replay every session twice.");
        }

        ct.ThrowIfCancellationRequested();
        var lines = events.Select(evt => JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        await AtomicFileWriter.AppendLinesAsync(path, lines, ct).ConfigureAwait(false);

        return new CsvHistoricalBarImportResult(
            bars[0].Symbol,
            bars.Count,
            bars[0].SessionDate,
            bars[^1].SessionDate,
            bars.Count(bar => bar.Volume == 0),
            path);
    }

    private static string NormalizeHeader(string name) =>
        new(name.Trim().Trim('"').ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static int? FindColumn(Dictionary<string, int> columns, params string[] names)
    {
        foreach (var name in names)
        {
            if (columns.TryGetValue(name, out var index))
                return index;
        }

        return null;
    }

    private static string[] SplitLine(string line, char delimiter) =>
        line.Split(delimiter).Select(field => field.Trim().Trim('"').Trim()).ToArray();

    private static string? Field(string[] fields, int? index) =>
        index is { } i && i < fields.Length && fields[i].Length > 0 ? fields[i] : null;

    private static DateOnly ParseDate(string? text, int lineNumber)
    {
        if (text is not null &&
            DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return DateOnly.FromDateTime(parsed);
        }

        throw new FormatException($"Line {lineNumber}: '{text}' is not a recognised date (expected yyyy-MM-dd or M/d/yyyy).");
    }

    private static decimal? ParsePrice(string? text, string column, int lineNumber)
    {
        if (text is null)
            return null;
        if (decimal.TryParse(text.TrimStart('$'), NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
            return value;
        throw new FormatException($"Line {lineNumber}: {column} '{text}' is not a number.");
    }

    private static long ParseVolume(string? text, int lineNumber)
    {
        if (text is null)
            return 0L;
        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) &&
            value >= 0m && value == decimal.Truncate(value))
        {
            return (long)value;
        }

        throw new FormatException($"Line {lineNumber}: volume '{text}' is not a non-negative whole number.");
    }
}
