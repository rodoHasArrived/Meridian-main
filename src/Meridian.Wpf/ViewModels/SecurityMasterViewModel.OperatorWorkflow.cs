using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Ui.Services;
using Meridian.Wpf.Models;
using ISmQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;
using ISmService = Meridian.Contracts.SecurityMaster.ISecurityMasterService;
using WpfServices = Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels;

public sealed partial class SecurityMasterViewModel
{
    private bool _conflictListUnavailable;

    private void StartWorkflowPolling()
    {
        _workflowCts?.Cancel();
        _workflowCts?.Dispose();
        _workflowCts = new CancellationTokenSource();
        var token = _workflowCts.Token;

        _workflowPollingTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                await RefreshOperatorWorkflowAsync(token).ConfigureAwait(false);

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, token);
    }

    private long _workflowRefresh;

    internal async Task RefreshOperatorWorkflowAsync(CancellationToken ct = default)
    {
        // Polling, the refresh command and completion of a local import can overlap.
        // Only the latest request may publish the list or enable resolution actions.
        if (ct.IsCancellationRequested)
            return;
        var request = Interlocked.Increment(ref _workflowRefresh);
        bool IsCurrent() => request == Volatile.Read(ref _workflowRefresh) && !ct.IsCancellationRequested;
        try
        {
            var statusTask = _workflowClient.GetIngestStatusAsync(ct);
            var conflictsTask = _workflowClient.GetOpenConflictsAsync(ct);
            try
            {
                await Task.WhenAll(statusTask, conflictsTask).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && statusTask.IsCompletedSuccessfully)
            {
                _loggingService.LogError("Failed to refresh Security Master conflict list", ex);
                var retainedStatus = await statusTask.ConfigureAwait(false);
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (!IsCurrent())
                        return;
                    _conflictListUnavailable = true;
                    NotifyConflictWorkflowCommandsChanged();
                    ApplyIngestStatus(retainedStatus);
                    WorkflowStatusText += " Conflict list unavailable. Showing the last known list.";
                });
                return;
            }

            var status = await statusTask.ConfigureAwait(false);
            var conflicts = (await conflictsTask.ConfigureAwait(false))
                .OrderBy(conflict => conflict.DetectedAt)
                .ToArray();
            if (!IsCurrent())
                return;
            var lookups = await LoadMissingConflictContextsAsync(conflicts, ct).ConfigureAwait(false);
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrent())
                    return;
                foreach (var lookup in lookups)
                {
                    if (lookup.HasValue)
                        _conflictSecurityContextCache.TryAdd(lookup.Value.Key, lookup.Value.Value);
                }
                var previousSelectedConflictId = SelectedConflict?.ConflictId;
                var previousSelectedGroupSecurityId = SelectedConflictGroup?.SecurityId;
                var preferredSecurityId = SelectedSecurity?.SecurityId;

                _suppressConflictLaneSelectionSync = true;
                _suppressConflictDrivenSelectionLoad = true;

                try
                {
                    _conflictListUnavailable = false;
                    OpenConflictCount = conflicts.Length;
                    OpenConflicts.Clear();
                    foreach (var conflict in conflicts)
                    {
                        OpenConflicts.Add(conflict);
                    }

                    RebuildConflictLaneGroups();

                    var selectedGroup = ConflictGroups.FirstOrDefault(group =>
                            previousSelectedGroupSecurityId.HasValue && group.SecurityId == previousSelectedGroupSecurityId.Value)
                        ?? ConflictGroups.FirstOrDefault(group =>
                            preferredSecurityId.HasValue && group.SecurityId == preferredSecurityId.Value)
                        ?? ConflictGroups.FirstOrDefault();

                    SelectedConflictGroup = selectedGroup;
                    SelectedConflictEntry = selectedGroup?.Conflicts.FirstOrDefault(entry =>
                            previousSelectedConflictId.HasValue && entry.Conflict.ConflictId == previousSelectedConflictId.Value)
                        ?? selectedGroup?.Conflicts.FirstOrDefault();
                    SelectedConflict = SelectedConflictEntry?.Conflict;
                }
                finally
                {
                    _suppressConflictLaneSelectionSync = false;
                    _suppressConflictDrivenSelectionLoad = false;
                }

                if (SelectedSecurity is not null)
                {
                    AlignConflictLaneToSelectedSecurity();
                }

                RebuildFilteredConflicts();
                ApplyIngestStatus(status);
                NotifyConflictWorkflowCommandsChanged();
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancellation is expected when the view is torn down mid-operation; benign.
            _loggingService.LogDebug(
                "Security Master operation cancelled.",
                ("view", GetType().Name));
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Failed to refresh Security Master operator workflow status", ex);

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrent())
                    return;
                _conflictListUnavailable = true;
                NotifyConflictWorkflowCommandsChanged();
                WorkflowStatusText = "Operator workflow polling surface is unavailable.";
                WorkflowRetrievedAtText = "-";
            });
        }
    }

    private void ApplyIngestStatus(SecurityMasterIngestStatusResponse? status)
    {
        if (status is null)
        {
            WorkflowStatusText = "Ingest polling surface unavailable.";
            WorkflowRetrievedAtText = "-";
            ImportSessionSummary = "Security Master ingest status is unavailable from the workstation service.";
            return;
        }

        ApplyImportSummary(status);
        if (status.OpenConflicts is null)
            ImportSessionSummary += " Live conflict count unavailable.";
        if (status.PendingRebuildConflictChecks is > 0)
            ImportSessionSummary += $" {status.PendingRebuildConflictChecks} rebuild checks pending.";
    }

    private void ApplyImportSummary(SecurityMasterIngestStatusResponse status)
    {
        WorkflowRetrievedAtText = FormatHelpers.FormatDisplayTimestamp(status.RetrievedAtUtc);
        if (status.IsImportActive && status.ActiveImport is not null)
        {
            WorkflowStatusText = $"Active ingest {status.ActiveImport.Processed}/{status.ActiveImport.Total} via {status.ActiveImport.FileExtension}.";
            ImportSessionSummary =
                $"Active ingest: {status.ActiveImport.Processed}/{status.ActiveImport.Total} processed • {status.ActiveImport.Imported} imported • {status.ActiveImport.Skipped} skipped • {status.ActiveImport.Failed} failed.";
            return;
        }

        if (status.LastInterrupted is { } interrupted
            && (status.LastCompleted is null || interrupted.InterruptedAtUtc > status.LastCompleted.CompletedAtUtc))
        {
            WorkflowStatusText = $"Ingest interrupted {FormatHelpers.FormatDisplayTimestamp(interrupted.InterruptedAtUtc)}.";
            ImportSessionSummary = $"{interrupted.Imported} confirmed imports. Verify {interrupted.Rows.Count(r => r.Outcome == SecurityMasterImportOutcome.Unconfirmed)} unconfirmed writes before any retry."
                + (interrupted.NextUnattemptedSourceRow is { } next ? $" First unattempted source row {next}." : " All rows were attempted.");
            return;
        }

        if (status.LastCompleted?.FileError is { } fileError)
        {
            WorkflowStatusText = $"Last ingest refused {FormatHelpers.FormatDisplayTimestamp(status.LastCompleted.CompletedAtUtc)}.";
            ImportSessionSummary = $"Import file refused: {fileError}";
            return;
        }

        if (status.LastCompleted is not null)
        {
            WorkflowStatusText = $"Last ingest completed {FormatHelpers.FormatDisplayTimestamp(status.LastCompleted.CompletedAtUtc)}.";
            ImportSessionSummary =
                $"Last ingest: {status.LastCompleted.Imported} imported • {status.LastCompleted.Skipped} skipped • {status.LastCompleted.Failed} failed."
                + (status.LastCompleted.DraftsStaged > 0 ? $" {status.LastCompleted.DraftsStaged} creation drafts staged for approval." : "")
                + (status.LastCompleted.CreationsRefused > 0 ? $" {status.LastCompleted.CreationsRefused} new securities need independent approval." : "")
                + $" Conflicts attributed to import: {status.LastCompleted.ConflictsDetected?.ToString() ?? "unknown"}."
                + (status.LastCompleted.ConflictComparisonAvailable switch
                {
                    false => " Refresh conflicts without resubmitting confirmed rows.",
                    null => " Conflict comparison unavailable.",
                    true => ""
                })
                + (status.LastCompleted.UnconfirmedWrites > 0 ? $" Verify {status.LastCompleted.UnconfirmedWrites} unconfirmed writes." : "");
            return;
        }

        WorkflowStatusText = "No ingest activity has been recorded yet.";
        ImportSessionSummary = "No Security Master ingest has completed yet.";
    }
}
