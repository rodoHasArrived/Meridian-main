using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Ui.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Bulk import of securities from a CSV or JSON file. Split out of the main view-model file so the
/// import flow -- including the actor it records every created security against -- reads in one
/// piece.
/// </summary>
public sealed partial class SecurityMasterViewModel
{
    // ── Bulk Import ──────────────────────────────────────────────────────────
    private async Task OnImportFromFile(CancellationToken ct = default)
    {
        if (!EnsureCanModifySecurityMaster())
            return;

        if (!TryAuthorizeSecurityMasterMutation("import securities", out _))
            return;

        var openDialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "CSV/JSON Files|*.csv;*.json",
            DefaultExt = ".csv",
            Title = "Import Securities"
        };

        if (openDialog.ShowDialog() != true)
            return;

        await ImportSelectedFileAsync(openDialog.FileName, ct);
    }

    internal async Task ImportSelectedFileAsync(string fileName, CancellationToken ct)
    {
        try
        {
            IsImporting = true;
            ImportTotal = 0;
            ImportProcessed = 0;
            ImportImported = 0;
            ImportFailed = 0;
            IsImportResultVisible = false;

            var fileContent = await System.IO.File.ReadAllTextAsync(fileName, ct);
            var fileExtension = System.IO.Path.GetExtension(fileName);

            // The operator may sign out or lose a valid session while choosing or reading the file.
            // Resolve both permission and actor again at the application-service boundary.
            if (!TryAuthorizeSecurityMasterMutation("import securities", out var importedBy))
                return;

            var progress = new Progress<SecurityMasterImportProgress>(p =>
            {
                if (!IsImporting)
                    return;
                ImportTotal = p.Total;
                ImportProcessed = p.Processed;
                ImportImported = p.Imported;
                ImportFailed = p.Failed;
                RaisePropertyChanged(nameof(ImportStatus));
            });

            var result = await _importService.ImportAsync(fileContent, fileExtension, importedBy, progress, ct);
            ShowImportResult(result);

            // Refresh search results
            _ = SearchAsync();
            _ = RefreshOperatorWorkflowAsync();
        }
        catch (SecurityMasterImportInterruptedException ex)
        {
            var receipt = ex.Receipt;
            ImportTotal = receipt.Total;
            var staged = receipt.Rows.Count(static row => row.Outcome == SecurityMasterImportOutcome.DraftStaged);
            ImportProcessed = receipt.Imported + receipt.Skipped + receipt.Failed + staged;
            ImportImported = receipt.Imported;
            ImportFailed = receipt.Failed;
            IsImportResultVisible = true;
            ImportResultSummary = $"Import interrupted. {receipt.Imported} confirmed imports."
                + (staged > 0 ? $" {staged} creation drafts staged for approval." : string.Empty) + " Check unconfirmed writes before retrying."
                + (receipt.NextUnattemptedSourceRow is { } next ? $" First unattempted source row {next}." : " All rows were attempted.")
                + Environment.NewLine + string.Join(Environment.NewLine, receipt.Rows.Select(RowSummary));
            _notificationService.ShowNotification("Security Master Import",
                "Import interrupted. Review the source rows before retrying.", NotificationType.Warning);
            _ = SearchAsync();
            _ = RefreshOperatorWorkflowAsync();
        }
        catch (OperationCanceledException)
        {
            _notificationService.ShowNotification("Security Master Import", "Import cancelled. Check retained row outcomes before retrying.", NotificationType.Info);
            _ = RefreshOperatorWorkflowAsync();
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Security Master import failed", ex);
            _notificationService.ShowNotification("Security Master Import", $"Import failed: {ex.Message}", NotificationType.Error);
        }
        finally
        {
            IsImporting = false;
        }
    }

    private void ShowImportResult(SecurityMasterImportResult result)
    {
        ImportTotal = result.Imported + result.Skipped + result.Failed + result.DraftsStaged;
        ImportProcessed = ImportTotal;
        ImportImported = result.Imported;
        ImportFailed = result.Failed;
        IsImportResultVisible = true;

        if (result.FileError is not null)
        {
            ImportResultSummary = $"Import file refused: {result.FileError}";
            _notificationService.ShowNotification("Security Master Import", ImportResultSummary, NotificationType.Error);
            return;
        }

        var summary = $"Imported {result.Imported} securities, skipped {result.Skipped}, failed {result.Failed}.";
        if (result.DraftsStaged > 0)
            summary += $" {result.DraftsStaged} creation drafts staged. These securities do not exist until a second person approves and publishes them.";
        if (result.DraftsPending > 0)
            summary += $" {result.DraftsPending} skipped rows already have a draft awaiting approval.";
        if (result.DraftsRejected > 0)
            summary += $" {result.DraftsRejected} skipped rows were already rejected by a reviewer and have not changed.";
        if (result.CreationsRefused > 0)
            summary += $" {result.CreationsRefused} new securities need independent approval and were not created.";
        if (result.AmendmentsRequired > 0)
            summary += $" {result.AmendmentsRequired} skipped rows differ from the mastered security and need an amendment.";
        summary += $" Conflicts attributed to import: {result.ConflictsDetected?.ToString() ?? "unknown"}.";
        if (result.UnconfirmedWrites > 0)
            summary += $" Verify {result.UnconfirmedWrites} unconfirmed writes before retrying.";
        if (result.ConflictComparisonAvailable == false)
            summary += " Refresh conflicts. Do not repeat confirmed writes.";
        var details = summary;
        if (result.Errors.Count > 0)
        {
            details += $"\r\nErrors:\r\n{string.Join("\r\n", result.Errors.Take(10))}";
            if (result.Errors.Count > 10)
                details += $"\r\n... and {result.Errors.Count - 10} more errors.";
        }

        if (result.Rows.Count > 0)
            details += Environment.NewLine + string.Join(Environment.NewLine, result.Rows.Select(RowSummary));

        ImportResultSummary = details;
        _notificationService.ShowNotification(
            "Security Master Import", summary,
            result.HasFailures || result.ConflictComparisonAvailable == false ? NotificationType.Warning
                : result.DraftsStaged > 0 ? NotificationType.Info : NotificationType.Success);
    }

    private static string RowSummary(SecurityMasterImportRowReceipt row)
        => $"Row {row.SourceRowNumber} • {row.Outcome}"
            + (row.SecurityId is { } id ? $" {id:D}" : string.Empty)
            + (row.StreamVersion is { } version ? $" v{version}"
                : !row.SecurityId.HasValue ? string.Empty
                : row.Outcome is SecurityMasterImportOutcome.AlreadyMastered or SecurityMasterImportOutcome.AmendmentRequired
                    ? " (existing security)"
                    : row.Outcome is SecurityMasterImportOutcome.DraftStaged or SecurityMasterImportOutcome.DraftPending
                        ? $" (proposed ID, draft {row.PendingRevisionId:D})" : " (requested ID)")
            + (row.ChangedFields is { Count: > 0 } changed ? $": {string.Join(", ", changed)}" : string.Empty);

    private void OnCloseImportResult()
    {
        IsImportResultVisible = false;
        ImportResultSummary = string.Empty;
    }
}
