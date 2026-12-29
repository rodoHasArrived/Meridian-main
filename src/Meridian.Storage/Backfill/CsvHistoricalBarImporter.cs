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

/// <summary>A parsed CSV bar file together with what a preview must disclose about it.</summary>
/// <param name="Bars">Bars sorted by session date.</param>
/// <param name="PriceBasis">The effective basis: the caller's declaration, or the file's when the caller declared none.</param>
/// <param name="BasisDeclaredByFile">True when the file carried a price-basis column.</param>
/// <param name="OhlcDefaultedFromCloseSessions">Sessions whose open, high or low were absent and taken from the close.</param>
/// <param name="FileSymbol">The single symbol the file names, when it has a symbol column.</param>
/// <param name="IgnoredColumns">Header columns that were not read.</param>
public sealed record CsvHistoricalBarParseResult(
    IReadOnlyList<HistoricalBar> Bars,
    HistoricalPriceBasis PriceBasis,
    bool BasisDeclaredByFile,
    int OhlcDefaultedFromCloseSessions,
    string? FileSymbol,
    IReadOnlyList<string> IgnoredColumns);

/// <summary>
/// Imports user-supplied daily OHLCV history from a CSV file into the local JSONL store as
/// replayable market events, so backtests can run on it.
/// </summary>
/// <remarks>
/// <para>
/// The file needs a header row. Columns are matched by name, case-insensitively, in any order:
/// <c>date</c> and <c>close</c> are required; <c>open</c>, <c>high</c>, <c>low</c> default to the
/// close when absent or blank; <c>volume</c> defaults to zero. Sessions whose open, high or low were
/// taken from the close are counted in <see cref="CsvHistoricalBarParseResult.OhlcDefaultedFromCloseSessions"/>
/// so previews can disclose them. Other columns are ignored, with two checks:
/// </para>
/// <para>
/// A <c>PriceBasis</c> column (as written by Meridian's analysis export) is a declaration by the
/// file. Every value must name the same supported basis; it is adopted when the caller declared
/// none, and a caller declaration that disagrees with it rejects the file rather than relabelling
/// adjusted prices as raw (or the reverse). A <c>symbol</c> or <c>ticker</c> column holding more
/// than one value rejects the file, because one symbol's store cannot hold another's sessions.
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
        HistoricalPriceBasis priceBasis = HistoricalPriceBasis.Unknown) =>
        ParseDetailed(reader, symbol, source, priceBasis).Bars;

    /// <summary>
    /// Parses CSV text into bars sorted by session date, with the disclosures a preview needs:
    /// the effective price basis, sessions whose missing prices were taken from the close, the
    /// symbol the file names (when it has a symbol column) and the columns that were not read.
    /// </summary>
    /// <exception cref="FormatException">The file is empty, lacks a required column, contains an
    /// invalid row, names more than one symbol, or declares a price basis that disagrees with
    /// <paramref name="priceBasis"/>.</exception>
    public static CsvHistoricalBarParseResult ParseDetailed(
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
        var basisColumn = FindColumn(columns, "pricebasis");
        var symbolColumn = FindColumn(columns, "symbol", "ticker");
        int?[] readColumns = [dateColumn, closeColumn, openColumn, highColumn, lowColumn, volumeColumn, basisColumn, symbolColumn];
        var headerNames = SplitLine(header, delimiter);
        var ignoredColumns = headerNames
            .Select((name, index) => (name, index))
            .Where(column => !readColumns.Contains(column.index) && column.name.Length > 0)
            .Select(column => column.name)
            .ToArray();

        var rows = new List<(DateOnly Date, decimal Open, decimal High, decimal Low, decimal Close, long Volume, int Line)>();
        var seen = new Dictionary<DateOnly, int>();
        HistoricalPriceBasis? fileBasis = null;
        string? fileSymbol = null;
        var defaultedSessions = 0;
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
            var parsedOpen = ParsePrice(Field(fields, openColumn), "open", lineNumber);
            var parsedHigh = ParsePrice(Field(fields, highColumn), "high", lineNumber);
            var parsedLow = ParsePrice(Field(fields, lowColumn), "low", lineNumber);
            var open = parsedOpen ?? close;
            var high = parsedHigh ?? Math.Max(open, close);
            var low = parsedLow ?? Math.Min(open, close);
            if (parsedOpen is null || parsedHigh is null || parsedLow is null)
                defaultedSessions++;
            var volume = ParseVolume(Field(fields, volumeColumn), lineNumber);
            fileBasis = ReadRowBasis(Field(fields, basisColumn), fileBasis, lineNumber);
            fileSymbol = ReadRowSymbol(Field(fields, symbolColumn), fileSymbol, lineNumber);

            if (seen.TryGetValue(date, out var firstLine))
                throw new FormatException($"Line {lineNumber}: duplicate date {date:yyyy-MM-dd} (first seen on line {firstLine}).");
            seen[date] = lineNumber;
            rows.Add((date, open, high, low, close, volume, lineNumber));
        }

        if (rows.Count == 0)
            throw new FormatException("The CSV file has a header but no data rows.");

        if (fileBasis is { } declaredByFile && declaredByFile != priceBasis)
        {
            if (priceBasis != HistoricalPriceBasis.Unknown)
            {
                throw new FormatException(
                    $"The file declares price basis {declaredByFile} but the import declared {priceBasis}. " +
                    "Prices cannot be relabelled; declare the file's basis or correct the file.");
            }

            priceBasis = declaredByFile;
        }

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

        return new CsvHistoricalBarParseResult(bars, priceBasis, fileBasis is not null, defaultedSessions, fileSymbol, ignoredColumns);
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
                "A second full set would replay every session twice: use --import-bars-preview and " +
                "--import-bars-append to add only the sessions the store does not hold yet.");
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

    private static HistoricalPriceBasis? ReadRowBasis(string? text, HistoricalPriceBasis? current, int lineNumber)
    {
        if (text is null)
            return current;

        var normalized = text.Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
        if (!HistoricalPriceBasisValues.TryParse(normalized, out var basis))
            throw new FormatException($"Line {lineNumber}: price basis '{text}' is not a supported basis.");
        if (current is { } established && established != basis)
            throw new FormatException($"Line {lineNumber}: price basis {basis} differs from {established} on earlier rows; one file holds one series.");
        return basis;
    }

    private static string? ReadRowSymbol(string? text, string? current, int lineNumber)
    {
        if (text is null)
            return current;

        var normalized = text.Trim().ToUpperInvariant();
        if (current is not null && !string.Equals(current, normalized, StringComparison.Ordinal))
            throw new FormatException($"Line {lineNumber}: symbol '{text}' differs from '{current}' on earlier rows; import one symbol per file.");
        return normalized;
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
        // Check the source before numeric conversion. A tiny fractional tail can
        // disappear when a decimal parser rounds to the nearest whole unit.
        var point = text.IndexOf('.');
        if (!text.Contains('\0') &&
            (point < 0 || text.AsSpan(point + 1).IndexOfAnyInRange('1', '9') < 0) &&
            long.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) && value >= 0)
        {
            return value;
        }

        throw new FormatException($"Line {lineNumber}: volume '{text}' is not a non-negative whole number.");
    }
}
