using System;
using System.Linq;
using Meridian.Core.Diagnostics;
using DataGranularityExtensions = Meridian.Infrastructure.Adapters.Core.DataGranularityExtensions;

namespace Meridian.Ui.Services;

/// <summary>
/// Interprets the response to the submitted request. The host's most recent run,
/// aggregate row count and list of requested symbols are not coverage evidence.
/// </summary>
public static class BackfillResultEvidence
{
    // Apply before any provider diagnostics reach notifications or durable recovery files.
    internal static string? SafeDiagnostic(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : RuntimeDiagnosticRedactor.SanitizeText(text);

    /// <summary>A Pass per symbol can coexist with unknown session coverage when no calendar was resolved.</summary>
    public static bool HasPassedHostChecks(BackfillResultDto result)
    {
        if (!result.Success || result.Symbols is not { Length: > 0 } || result.Symbols.Any(string.IsNullOrWhiteSpace))
            return false;
        var symbols = result.Symbols.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var progress = new BackfillProgress
        {
            TotalSymbols = symbols.Length,
            SymbolProgress = symbols.Select(s => new SymbolBackfillProgress { Symbol = s }).ToArray()
        };
        Apply(progress, result, null);
        return progress.Status == BackfillJobStatus.Completed;
    }

    internal static void Apply(BackfillProgress progress, BackfillResultDto result, BackfillCheckpoint? checkpoint)
    {
        var rows = progress.SymbolProgress ?? [];
        if (checkpoint is not null &&
            (result.Success || result.BarsWritten != 0 || result.SymbolValidationSignals is { Length: > 0 }) &&
            !MatchesScope(result, checkpoint, rows))
        {
            const string mismatch = "The response did not confirm the submitted provider, dates and symbols. Check host coverage before retrying.";
            progress.Status = BackfillJobStatus.Failed;
            progress.CompletedAt = DateTime.UtcNow;
            progress.ErrorMessage = mismatch;
            foreach (var row in rows)
            {
                row.Status = SymbolBackfillStatus.Pending;
                row.ErrorMessage = mismatch;
            }
            return;
        }

        var signals = (result.SymbolValidationSignals ?? []).Where(s => s is not null && !string.IsNullOrWhiteSpace(s.Symbol))
            .ToLookup(s => s.Symbol, StringComparer.OrdinalIgnoreCase);
        var skipped = (result.SkippedSymbols ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retained = (result.BatchReceipts ?? [])
            .Where(r => !result.Success && checkpoint is not null && r is not null && MatchesRequest(r, checkpoint))
            .DistinctBy(r => r.RevisionId).ToLookup(r => r.Instrument, StringComparer.OrdinalIgnoreCase);
        var finished = result.CompletedUtc?.UtcDateTime ?? DateTime.UtcNow;

        foreach (var row in rows)
        {
            var matches = signals[row.Symbol].Take(2).ToArray();
            var signal = matches.Length == 1 ? matches[0] : null;
            row.Provider = result.Provider;
            // A failed run may include Pass signals issued before the final flush.
            // For mixed outcomes only advance rows backed by matching storage receipts.
            // A signal counts retained rows, including any already durable before this run.
            if (signal is { Status: "Pass", BarsWritten: > 0 and <= int.MaxValue, CheckpointBarsWritten: null } &&
                !skipped.Contains(row.Symbol) &&
                (result.Success || retained[row.Symbol].Sum(r => (long)r.RowCount) == signal.BarsWritten))
            {
                row.Status = SymbolBackfillStatus.Completed;
                row.BarsDownloaded = (int)signal.BarsWritten;
                row.CompletedAt = finished;
                row.Progress = 100;
            }
            else if (signal is { Status: "Pass", BarsWritten: 0, CheckpointBarsWritten: > 0 } && skipped.Contains(row.Symbol))
            {
                row.Status = SymbolBackfillStatus.Skipped;
                row.CompletedAt = finished;
                row.Progress = 100;
            }
            else
            {
                row.Status = signal?.Status == "Fail" ? SymbolBackfillStatus.Failed : SymbolBackfillStatus.Pending;
                row.ErrorMessage = signal?.Status is "Fail" or "Warn" && !string.IsNullOrWhiteSpace(signal.Reason)
                    ? SafeDiagnostic(signal.Reason) : "Coverage unconfirmed. Review retained data before retrying.";
            }
        }

        progress.DownloadedBars = result.BarsWritten;
        progress.CompletedSymbols = rows.Count(r => r.Status is SymbolBackfillStatus.Completed or SymbolBackfillStatus.Skipped);
        progress.FailedSymbols = rows.Count(r => r.Status == SymbolBackfillStatus.Failed);
        progress.CompletedAt = finished;
        progress.Status = result.Success && progress.CompletedSymbols == progress.TotalSymbols
            ? BackfillJobStatus.Completed : BackfillJobStatus.Failed;
        if (progress.Status == BackfillJobStatus.Failed)
            progress.ErrorMessage = SafeDiagnostic(result.Error) ?? $"Coverage unconfirmed for {progress.TotalSymbols - progress.CompletedSymbols} of {progress.TotalSymbols} symbols. Review the symbol details.";
    }

    private static bool MatchesScope(BackfillResultDto result, BackfillCheckpoint checkpoint, SymbolBackfillProgress[] rows) =>
        result.BarsWritten >= 0 &&
        string.Equals(result.Provider, checkpoint.Provider, StringComparison.OrdinalIgnoreCase) &&
        result.From == DateOnly.FromDateTime(checkpoint.FromDate) &&
        result.To == DateOnly.FromDateTime(checkpoint.ToDate) &&
        result.Symbols is { Length: > 0 } symbols && symbols.Length == rows.Length &&
        rows.Select(s => s.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(symbols);

    private static bool MatchesRequest(BackfillBatchReceipt receipt, BackfillCheckpoint checkpoint) =>
        !string.IsNullOrWhiteSpace(receipt.Instrument) && !string.IsNullOrWhiteSpace(receipt.RevisionId) &&
        receipt.RowCount > 0 && string.Equals(receipt.RequestedProvider, checkpoint.Provider, StringComparison.OrdinalIgnoreCase) &&
        DataGranularityExtensions.TryParseValue(receipt.Granularity, out var received) &&
        DataGranularityExtensions.TryParseValue(checkpoint.Granularity, out var requested) && received == requested &&
        receipt.From is { } from && receipt.To is { } to && from <= to &&
        from >= DateOnly.FromDateTime(checkpoint.FromDate) && to <= DateOnly.FromDateTime(checkpoint.ToDate);
}
