using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Platform.Results;
using Meridian.Storage.Backfill;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Services;
using Serilog;

namespace Meridian.Application.Commands;

/// <summary>
/// Handles <c>--import-bars-csv</c>: loads user-supplied daily OHLCV history from a CSV file into
/// the local store so backtests can replay symbols no configured provider covers.
/// </summary>
internal sealed class BarImportCommand(AppConfig cfg, ILogger log, StorageCatalogService? catalog = null) : ICliCommand
{
    private const string Flag = "--import-bars-csv";
    private const string Example = "--import-bars-csv ./pcg-pa.csv --import-bars-symbol PCG-PA --import-bars-price-basis raw";

    public IReadOnlyList<string> Triggers { get; } = [Flag];

    public bool CanHandle(string[] args) => CliArguments.MatchesAnyFlag(args, Triggers);

    public async Task<CliResult> ExecuteAsync(string[] args, CancellationToken ct = default)
    {
        var csvPath = CliArguments.RequireValue(args, Flag, Example);
        if (csvPath is null)
            return CliResult.Fail(ErrorCode.RequiredFieldMissing);

        var symbol = CliArguments.RequireValue(args, "--import-bars-symbol", Example);
        if (symbol is null)
            return CliResult.Fail(ErrorCode.RequiredFieldMissing);

        if (!TryParsePriceBasis(CliArguments.GetValue(args, "--import-bars-price-basis"), out var priceBasis))
        {
            Console.Error.WriteLine("Error: --import-bars-price-basis must be raw, split-adjusted, dividend-adjusted, fully-adjusted, or unknown");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }

        if (!File.Exists(csvPath))
        {
            Console.Error.WriteLine($"Error: CSV file not found: {csvPath}");
            return CliResult.Fail(ErrorCode.FileNotFound);
        }

        var dataRoot = CliArguments.GetValue(args, "--import-bars-data-root") ?? cfg.DataRoot;
        var source = CliArguments.GetValue(args, "--import-bars-source") ?? "csv-import";

        try
        {
            var result = await CsvHistoricalBarImporter
                .ImportAsync(csvPath, dataRoot, symbol, source, priceBasis, ct)
                .ConfigureAwait(false);

            log.Information(
                "Imported {BarCount} daily bars for {Symbol} from {FirstSession} to {LastSession} into {Path}",
                result.BarCount, result.Symbol, result.FirstSession, result.LastSession, result.Path);
            Console.WriteLine(
                $"Imported {result.BarCount} daily bars for {result.Symbol} " +
                $"({result.FirstSession:yyyy-MM-dd} to {result.LastSession:yyyy-MM-dd}, " +
                $"{result.ZeroVolumeDays} zero-volume days, price basis {priceBasis}).");
            Console.WriteLine($"Stored at: {result.Path}");
            await RefreshCatalogAsync(dataRoot, ct).ConfigureAwait(false);
            return CliResult.Ok();
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }
    }

    /// <summary>
    /// Backtests discover symbols from the storage catalog when it has entries, so bars imported
    /// into the configured store are indexed straight away. A failed refresh is reported but does
    /// not undo the import: the bars are on disk and the next catalog rebuild will find them.
    /// </summary>
    private async Task RefreshCatalogAsync(string dataRoot, CancellationToken ct)
    {
        if (catalog is null ||
            !string.Equals(Path.GetFullPath(dataRoot), Path.GetFullPath(cfg.DataRoot), StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await catalog.InitializeAsync(ct).ConfigureAwait(false);
            var rebuild = await catalog
                .RebuildCatalogAsync(new CatalogRebuildOptions { Recursive = true }, ct: ct)
                .ConfigureAwait(false);
            if (!rebuild.Success)
                Console.Error.WriteLine($"Warning: the storage catalog was not refreshed: {rebuild.Errors.FirstOrDefault()}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log.Warning(ex, "Storage catalog refresh after bar import failed for {DataRoot}", dataRoot);
            Console.Error.WriteLine($"Warning: the storage catalog was not refreshed: {ex.Message}");
        }
    }

    internal static bool TryParsePriceBasis(string? text, out HistoricalPriceBasis priceBasis)
    {
        priceBasis = HistoricalPriceBasis.Unknown;
        if (string.IsNullOrWhiteSpace(text))
            return true;

        var normalized = text.Trim().Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
        return !int.TryParse(normalized, out _) && Enum.TryParse(normalized, ignoreCase: true, out priceBasis);
    }
}
