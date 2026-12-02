using System.Globalization;
using System.Text.Json;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Storage.Archival;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Cash dividends recorded for one symbol.</summary>
/// <param name="Symbol">Ticker, upper case.</param>
/// <param name="UpdatedAt">When the history was last replaced.</param>
/// <param name="UpdatedBy">Who replaced it.</param>
/// <param name="Dividends">Cash per share by ex-date, oldest first.</param>
public sealed record StrategyBuilderDividendHistory(
    string Symbol,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    IReadOnlyList<StrategyCashDistribution> Dividends);

/// <summary>One line of the list of recorded dividend histories.</summary>
/// <param name="Symbol">Ticker.</param>
/// <param name="Count">Payments on record.</param>
/// <param name="First">Earliest ex-date.</param>
/// <param name="Last">Latest ex-date.</param>
/// <param name="UpdatedAt">When the history was last replaced.</param>
/// <param name="UpdatedBy">Who replaced it.</param>
public sealed record StrategyBuilderDividendSummary(
    string Symbol,
    int Count,
    DateOnly? First,
    DateOnly? Last,
    DateTimeOffset UpdatedAt,
    string UpdatedBy);

/// <summary>A dividend history to record: CSV text, rows, or both.</summary>
/// <param name="Csv">CSV with a date column and an amount-per-share column.</param>
/// <param name="Dividends">Rows supplied directly.</param>
public sealed record StrategyBuilderDividendImportRequest(
    string? Csv = null,
    IReadOnlyList<StrategyCashDistribution>? Dividends = null);

/// <summary>Outcome of recording a dividend history.</summary>
/// <param name="History">What is now stored; null when the import was refused.</param>
/// <param name="Errors">Why it was refused, one entry per problem.</param>
public sealed record StrategyBuilderDividendImportResult(
    StrategyBuilderDividendHistory? History,
    IReadOnlyList<string> Errors);

/// <summary>
/// Keeps the cash dividends actually paid on a symbol, imported from a file, so a backtest can
/// credit real income and compute yields from what was paid when the Security Master has no
/// record of the instrument.
/// </summary>
/// <remarks>
/// Dividends are market facts, so one history per symbol is shared by everyone using the data
/// root, like stored bars. An import replaces the symbol's whole history; nothing is merged.
/// </remarks>
public sealed class StrategyBuilderDividendStore
{
    /// <summary>Most payments one symbol may hold.</summary>
    public const int MaxDividends = 2_000;

    private static readonly string[] DateFormats = ["yyyy-MM-dd", "yyyyMMdd", "M/d/yyyy", "yyyy/M/d", "d-MMM-yyyy", "MMM d, yyyy"];
    private static readonly string[] DateHeaders = ["date", "exdate", "exdividenddate", "exdivdate"];
    private static readonly string[] AmountHeaders = ["dividend", "dividends", "amount", "cashamount", "cash", "dividendpershare", "cashpershare", "amountpershare"];

    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _clock;

    /// <summary>Creates a store under <paramref name="dataRoot"/>.</summary>
    public StrategyBuilderDividendStore(string dataRoot, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _root = Path.Combine(Path.GetFullPath(dataRoot), "strategies", "builder", "dividends");
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>True when <paramref name="symbol"/> can name a stored history.</summary>
    public static bool IsValidSymbol(string? symbol) =>
        symbol is { Length: >= 1 and <= 32 }
        && symbol[0] is (>= 'A' and <= 'Z')
        && symbol.All(c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '.')
        && !symbol.Contains("..", StringComparison.Ordinal);

    /// <summary>Upper-cases and trims a symbol the way histories are keyed.</summary>
    public static string Normalise(string? symbol) => (symbol ?? "").Trim().ToUpperInvariant();

    /// <summary>
    /// Reads dividends out of CSV text. The file needs a date column and an amount column,
    /// named (Date / Ex-Date, and Dividend / Dividends / Amount) or, with no header row, in
    /// that order. Every problem is reported with its line number.
    /// </summary>
    public static (IReadOnlyList<StrategyCashDistribution> Dividends, IReadOnlyList<string> Errors) ParseCsv(string? csv)
    {
        var errors = new List<string>();
        var rows = new List<StrategyCashDistribution>();
        var lines = (csv ?? "").Split('\n');
        int dateColumn = 0, amountColumn = 1;
        var sawContent = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim().TrimStart('﻿');
            if (line.Length == 0 || line[0] == '#')
                continue;

            var cells = SplitLine(line);
            if (!sawContent)
            {
                sawContent = true;
                if (!TryParseDate(cells[0], out _))
                {
                    var names = cells.Select(HeaderKey).ToArray();
                    dateColumn = Array.FindIndex(names, name => DateHeaders.Contains(name));
                    amountColumn = Array.FindIndex(names, name => AmountHeaders.Contains(name));
                    if (dateColumn < 0 || amountColumn < 0)
                    {
                        errors.Add($"Line {i + 1}: the header needs a date column (Date or Ex-Date) and an amount column (Dividend, Dividends or Amount).");
                        return ([], errors);
                    }

                    continue;
                }
            }

            if (cells.Length <= Math.Max(dateColumn, amountColumn))
            {
                errors.Add($"Line {i + 1}: expected a date and an amount.");
                continue;
            }

            if (!TryParseDate(cells[dateColumn], out var date))
            {
                errors.Add($"Line {i + 1}: '{cells[dateColumn]}' is not a date.");
                continue;
            }

            var amountText = cells[amountColumn].Replace("$", "", StringComparison.Ordinal).Trim();
            if (!decimal.TryParse(amountText, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) || amount <= 0m)
            {
                errors.Add($"Line {i + 1}: '{cells[amountColumn]}' is not a positive amount per share.");
                continue;
            }

            rows.Add(new StrategyCashDistribution(date, amount));
        }

        if (!sawContent)
            errors.Add("The file has no rows.");
        return (rows, errors);
    }

    /// <summary>Replaces the history of <paramref name="symbol"/> with what the request holds.</summary>
    public async Task<StrategyBuilderDividendImportResult> SaveAsync(
        string symbol, StrategyBuilderDividendImportRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        symbol = Normalise(symbol);
        if (!IsValidSymbol(symbol))
            return new StrategyBuilderDividendImportResult(null, ["The symbol must start with a letter and hold only letters, digits, hyphens and dots (at most 32)."]);

        var errors = new List<string>();
        var rows = new List<StrategyCashDistribution>();
        if (!string.IsNullOrWhiteSpace(request.Csv))
        {
            var (parsed, parseErrors) = ParseCsv(request.Csv);
            rows.AddRange(parsed);
            errors.AddRange(parseErrors);
        }

        foreach (var row in request.Dividends ?? [])
        {
            if (row.AmountPerShare <= 0m)
                errors.Add($"{row.ExDate:yyyy-MM-dd}: the amount per share must be positive.");
            else
                rows.Add(row);
        }

        foreach (var duplicate in rows.GroupBy(row => row.ExDate).Where(group => group.Count() > 1))
            errors.Add($"{duplicate.Key:yyyy-MM-dd} appears {duplicate.Count()} times. Combine payments with the same ex-date into one row.");
        if (rows.Count == 0 && errors.Count == 0)
            errors.Add("No dividends were supplied.");
        if (rows.Count > MaxDividends)
            errors.Add($"A symbol can hold at most {MaxDividends} dividends; {rows.Count} were supplied.");
        if (errors.Count > 0)
            return new StrategyBuilderDividendImportResult(null, errors);

        var history = new StrategyBuilderDividendHistory(
            symbol,
            _clock.GetUtcNow(),
            string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
            [.. rows.OrderBy(row => row.ExDate)]);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_root);
            await AtomicFileWriter.WriteAsync(
                FilePath(symbol),
                JsonSerializer.Serialize(history, StrategyBuilderJsonContext.Default.StrategyBuilderDividendHistory),
                ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        return new StrategyBuilderDividendImportResult(history, []);
    }

    /// <summary>The history recorded for <paramref name="symbol"/>, or null when there is none.</summary>
    public async Task<StrategyBuilderDividendHistory?> GetAsync(string symbol, CancellationToken ct = default)
    {
        symbol = Normalise(symbol);
        return IsValidSymbol(symbol) ? await ReadAsync(FilePath(symbol), ct).ConfigureAwait(false) : null;
    }

    /// <summary>Every recorded history, by symbol.</summary>
    public async Task<IReadOnlyList<StrategyBuilderDividendSummary>> ListAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_root))
            return [];

        var summaries = new List<StrategyBuilderDividendSummary>();
        foreach (var file in Directory.EnumerateFiles(_root, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (await ReadAsync(file, ct).ConfigureAwait(false) is not { } history)
                continue;
            summaries.Add(new StrategyBuilderDividendSummary(
                history.Symbol,
                history.Dividends.Count,
                history.Dividends.Count > 0 ? history.Dividends[0].ExDate : null,
                history.Dividends.Count > 0 ? history.Dividends[^1].ExDate : null,
                history.UpdatedAt,
                history.UpdatedBy));
        }

        return [.. summaries.OrderBy(summary => summary.Symbol, StringComparer.Ordinal)];
    }

    /// <summary>Removes the history of <paramref name="symbol"/>. False when there was none.</summary>
    public async Task<bool> DeleteAsync(string symbol, CancellationToken ct = default)
    {
        symbol = Normalise(symbol);
        if (!IsValidSymbol(symbol))
            return false;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = FilePath(symbol);
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string FilePath(string symbol) => Path.Combine(_root, $"{symbol}.json");

    private static async Task<StrategyBuilderDividendHistory?> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            var history = JsonSerializer.Deserialize(
                await File.ReadAllTextAsync(path, ct).ConfigureAwait(false),
                StrategyBuilderJsonContext.Default.StrategyBuilderDividendHistory);
            return history is { Dividends: not null } && IsValidSymbol(history.Symbol) ? history : null;
        }
        catch (JsonException)
        {
            // A file this store cannot read is not a history it can vouch for.
            return null;
        }
    }

    private static string[] SplitLine(string line)
    {
        var separator = line.Contains('\t') ? '\t' : line.Contains(';') && !line.Contains(',') ? ';' : ',';
        if (separator != ',' || !line.Contains('"'))
            return [.. line.Split(separator).Select(cell => cell.Trim().Trim('"').Trim())];

        // Quoted cells may hold commas ("Mar 15, 2016").
        var cells = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in line)
        {
            if (c == '"')
                quoted = !quoted;
            else if (c == ',' && !quoted)
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
            }
            else
                current.Append(c);
        }

        cells.Add(current.ToString().Trim());
        return [.. cells];
    }

    private static string HeaderKey(string cell) =>
        new([.. cell.ToLowerInvariant().Where(char.IsLetter)]);

    private static bool TryParseDate(string text, out DateOnly date) =>
        DateOnly.TryParseExact(text.Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
