using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Contracts.Api.Quality;
using Meridian.Ui.Services;
using Meridian.Ui.Services.DataQuality;
using Meridian.Wpf.Models;

namespace Meridian.Wpf.ViewModels;

public sealed partial class DataQualityViewModel
{
    internal sealed record RepairPlan(ApiEndpointConfiguration Endpoint, long Activation,
        IReadOnlyList<QualityGapRepairTarget> Targets, int ExcludedCount);

    private CancellationTokenSource? _gapRepair;
    private readonly HashSet<QualityGapRepairTarget> _completedBackfills = [];
    private string _gapRepairStatus = string.Empty;

    public bool IsRepairingGaps => _gapRepair is not null;
    public string GapRepairStatus
    {
        get => _gapRepairStatus;
        private set => SetProperty(ref _gapRepairStatus, value);
    }

    private void ResetGapRepairs()
    {
        var pending = _gapRepair;
        _gapRepair = null;
        pending?.Cancel();
        _completedBackfills.Clear();
        GapRepairStatus = string.Empty;
        RaisePropertyChanged(nameof(IsRepairingGaps));
    }

    public void StopGapRepairs() => _gapRepair?.Cancel();

    private GapModel ApplyBackfillReceipt(GapModel row) =>
        row.RepairTarget is { } target && _completedBackfills.Contains(target)
            ? row with { CanRepair = false, DisabledReason = "Backfill completed. Verify gap coverage before further action." }
            : row;

    // A refresh can replace the collection while the confirmation panel is open.
    // Freeze only complete, unambiguous targets. A later snapshot cannot add work.
    internal RepairPlan? ReviewGapRepairs(string? gapId = null)
    {
        if (IsRepairingGaps || _stopped)
            return null;
        if (_dashboardEndpoint is not { } endpoint || endpoint != _apiClient.Configuration)
        {
            GapRepairStatus = "Refresh data quality before reviewing repairs.";
            return null;
        }
        var rows = Gaps.Where(row => gapId is null || row.GapId == gapId).ToArray();
        var targets = rows.GroupBy(row => row.GapId, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .Where(row => row.CanRepair)
            .Select(row => row.RepairTarget)
            .OfType<QualityGapRepairTarget>()
            .ToArray();
        if (targets.Length == 0)
        {
            GapRepairStatus = "No eligible gaps. Review provider, interval and revision evidence.";
            return null;
        }
        return new RepairPlan(endpoint, _activation, Array.AsReadOnly(targets), rows.Length - targets.Length);
    }

    public Task<bool> RepairGapAsync(string gapId, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(gapId) ? Task.FromResult(false) : RepairReviewedGapsAsync(ReviewGapRepairs(gapId), ct);

    public Task<bool> RepairAllGapsAsync(CancellationToken ct = default) =>
        RepairReviewedGapsAsync(ReviewGapRepairs(), ct);

    internal async Task<bool> RepairReviewedGapsAsync(RepairPlan? plan, CancellationToken ct = default)
    {
        if (plan is null || IsRepairingGaps || _stopped || plan.Activation != _activation ||
            plan.Endpoint != _dashboardEndpoint || plan.Endpoint != _apiClient.Configuration || ct.IsCancellationRequested)
            return false;

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _gapRepair = operation;
        RaisePropertyChanged(nameof(IsRepairingGaps));
        var attempted = 0;
        var confirmed = 0;
        var reason = string.Empty;
        try
        {
            foreach (var target in plan.Targets)
            {
                if (!Current())
                    break;
                var rows = Gaps.Where(row => row.GapId == target.GapId).Take(2).ToArray();
                if (rows.Length != 1 || !rows[0].CanRepair || rows[0].RepairTarget != target)
                {
                    reason = "The reviewed gap changed. Review the current list.";
                    break;
                }

                attempted++;
                GapRepairStatus = $"Requesting {attempted} of {plan.Targets.Count} · {target.Symbol} · {target.Provider}";
                var response = await _apiClient.RequestGapRepairAsync(plan.Endpoint, target.Symbol,
                    new QualityGapRemediationRequest(target.GapId, target.DashboardVersion), operation.Token).ConfigureAwait(true);
                if (!Current())
                    break;
                if (!target.ConfirmedBy(response))
                {
                    reason = response?.StatusCode switch
                    {
                        401 or 403 => "Access denied. Check storage permissions.",
                        404 or 409 => "The gap or its revision is unavailable. Refresh before retrying.",
                        202 => "Accepted. Completion is pending. Check host coverage before retrying.",
                        _ => "No matching completion receipt. Check host coverage before retrying."
                    };
                    break;
                }
                confirmed++;
                // A provider write cannot establish that the observed gap was resolved.
                // Only the next dashboard can change the list of open gaps.
                _completedBackfills.Add(target);
                for (var index = 0; index < Gaps.Count; index++)
                {
                    if (Gaps[index].RepairTarget == target)
                        Gaps[index] = ApplyBackfillReceipt(Gaps[index]);
                }
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            // An in-flight request may have reached the service.
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Failed to read the gap repair receipt", ex);
            reason = "No confirmation. Check host coverage before retrying.";
        }
        finally
        {
            if (ReferenceEquals(_gapRepair, operation))
            {
                _gapRepair = null;
                RaisePropertyChanged(nameof(IsRepairingGaps));
                if (operation.IsCancellationRequested)
                    reason = "Stopped. Check host coverage before retrying.";
                GapRepairStatus = $"Backfills confirmed {confirmed} · Unconfirmed {attempted - confirmed} · Not attempted {plan.Targets.Count - attempted}. {reason}".TrimEnd();
                InvalidateStaleDashboard();
            }
        }

        return confirmed == plan.Targets.Count;

        bool Current() => !operation.IsCancellationRequested && ReferenceEquals(_gapRepair, operation)
            && plan.Activation == _activation && plan.Endpoint == _apiClient.Configuration;
    }
}
