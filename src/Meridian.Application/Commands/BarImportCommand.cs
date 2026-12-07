using System.Globalization;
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

    private const string PreviewFlag = "--import-bars-preview";
    private const string AppendFlag = "--import-bars-append";
    private const string PlanHashFlag = "--import-bars-plan-hash";
    private const string NewSessionsOnlyFlag = "--import-bars-new-sessions-only";
    private const string AppendExample = "--import-bars-csv ./pcg-pa.csv --import-bars-symbol PCG-PA --import-bars-price-basis raw --import-bars-append --import-bars-plan-hash <hash from --import-bars-preview>";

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
        var newSessionsOnly = CliArguments.HasFlag(args, NewSessionsOnlyFlag);

        if (CliArguments.HasFlag(args, PreviewFlag))
            return await PreviewAsync(csvPath, dataRoot, symbol, source, priceBasis, newSessionsOnly, ct).ConfigureAwait(false);

        if (CliArguments.HasFlag(args, AppendFlag))
        {
            var planHash = CliArguments.RequireValue(args, PlanHashFlag, AppendExample);
            if (planHash is null)
                return CliResult.Fail(ErrorCode.RequiredFieldMissing);
            return await AppendAsync(csvPath, dataRoot, symbol, planHash, source, priceBasis, newSessionsOnly, ct).ConfigureAwait(false);
        }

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

    private static async Task<CliResult> PreviewAsync(
        string csvPath, string dataRoot, string symbol, string source, HistoricalPriceBasis priceBasis, bool newSessionsOnly, CancellationToken ct)
    {
        try
        {
            var plan = await HistoricalBarIncrementalImport
                .PlanAsync(csvPath, dataRoot, symbol, source, priceBasis, newSessionsOnly, ct)
                .ConfigureAwait(false);
            WritePlan(plan);
            return CliResult.Ok();
        }
        catch (FormatException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }
    }

    private async Task<CliResult> AppendAsync(
        string csvPath, string dataRoot, string symbol, string planHash, string source,
        HistoricalPriceBasis priceBasis, bool newSessionsOnly, CancellationToken ct)
    {
        try
        {
            var receipt = await HistoricalBarIncrementalImport
                .ApplyAsync(csvPath, dataRoot, symbol, planHash, source, priceBasis, newSessionsOnly, ct: ct)
                .ConfigureAwait(false);
            if (receipt.WrittenSessions == 0)
            {
                Console.WriteLine($"Nothing to import: the store already holds every session in the file for {receipt.Plan.Symbol}.");
                return CliResult.Ok();
            }

            log.Information(
                "Appended {SessionCount} daily bars for {Symbol} ({FirstSession} to {LastSession}); receipt {ReceiptPath}",
                receipt.WrittenSessions, receipt.Plan.Symbol, receipt.Plan.FirstNewSession, receipt.Plan.LastNewSession, receipt.ReceiptPath);
            Console.WriteLine(
                $"Appended {receipt.WrittenSessions} new session(s) for {receipt.Plan.Symbol} " +
                $"({receipt.Plan.FirstNewSession:yyyy-MM-dd} to {receipt.Plan.LastNewSession:yyyy-MM-dd}); " +
                $"{receipt.Plan.IdenticalSessions} already held, {receipt.Plan.RevisedSessions} revised and not applied.");
            Console.WriteLine($"Stored at: {receipt.WrittenPath}");
            Console.WriteLine($"Receipt: {receipt.ReceiptPath}");
            await RefreshCatalogAsync(dataRoot, ct).ConfigureAwait(false);
            return CliResult.Ok();
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }
    }

    private static void WritePlan(HistoricalBarImportPlan plan)
    {
        Console.WriteLine($"Bar import preview for {plan.Symbol} (price basis {plan.PriceBasis}{(plan.PriceBasisDeclaredByFile ? ", declared by the file" : string.Empty)})");
        Console.WriteLine($"  Stored:    {plan.StoredSessions} session(s){FormatRange(plan.StoredFirstSession, plan.StoredLastSession)}");
        Console.WriteLine($"  Incoming:  {plan.IncomingSessions} session(s)");
        Console.WriteLine($"  New:       {plan.NewSessions}{FormatRange(plan.FirstNewSession, plan.LastNewSession)}" +
            (plan.NewSessionsInsideStoredRange > 0 ? $", {plan.NewSessionsInsideStoredRange} fill gaps in the stored range" : string.Empty));
        Console.WriteLine($"  Identical: {plan.IdenticalSessions} (skipped)");
        Console.WriteLine($"  Revised:   {plan.RevisedSessions} (never applied; stored values are kept)");
        foreach (var revision in plan.Revisions.Take(10))
        {
            Console.WriteLine(
                $"    {revision.SessionDate:yyyy-MM-dd}: stored close {revision.Stored.Close.ToString(CultureInfo.InvariantCulture)}, " +
                $"incoming {revision.Incoming.Close.ToString(CultureInfo.InvariantCulture)}");
        }

        if (plan.Revisions.Count > 10)
            Console.WriteLine($"    ... {plan.Revisions.Count - 10} more");
        if (plan.CommonRevisionCloseRatio is { } ratio)
            Console.WriteLine($"  Every revision shares close ratio {ratio.ToString(CultureInfo.InvariantCulture)}.");
        foreach (var warning in plan.Warnings)
            Console.WriteLine($"  Warning: {warning}");
        Console.WriteLine($"  Source SHA-256: {plan.SourceContentSha256}");
        Console.WriteLine($"  Plan hash:      {plan.PlanHash}");
        if (plan.CanApply)
        {
            Console.WriteLine(plan.NewSessions == 0
                ? "Nothing to import."
                : $"Apply with: --import-bars-append --import-bars-plan-hash {plan.PlanHash} (and the same file, symbol, basis and options).");
        }
        else
        {
            Console.WriteLine($"Cannot apply: {string.Join(", ", plan.Blockers)}.");
        }
    }

    private static string FormatRange(DateOnly? first, DateOnly? last) =>
        first is { } from && last is { } to ? $" ({from:yyyy-MM-dd} to {to:yyyy-MM-dd})" : string.Empty;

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
