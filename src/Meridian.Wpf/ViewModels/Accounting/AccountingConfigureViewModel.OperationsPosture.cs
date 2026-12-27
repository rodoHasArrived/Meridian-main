using System.IO;
using Meridian.Contracts.Workstation;
using Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels.Accounting;

public sealed partial class AccountingConfigureViewModel
{
    private string? _queueUnavailable;

    private void AttachConfigurationScopeChanges()
    {
        System.Windows.WeakEventManager<FundContextService, EventArgs>.AddHandler(
            _fundContextService, nameof(FundContextService.CurrentFundChanged), OnConfigurationScopeChanged);
        if (_authenticationSession is null)
            return;

        System.Windows.WeakEventManager<DesktopAuthenticationSession, EventArgs>.AddHandler(
            _authenticationSession, nameof(DesktopAuthenticationSession.SignedOut), OnConfigurationScopeChanged);
        System.Windows.WeakEventManager<DesktopAuthenticationSession, EventArgs>.AddHandler(
            _authenticationSession, nameof(DesktopAuthenticationSession.SignedIn), OnConfigurationScopeChanged);
    }

    private void OnConfigurationScopeChanged(object? sender, EventArgs args)
    {
        var revision = Interlocked.Increment(ref _configurationRevision);
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(Reset);
        else
            Reset();

        void Reset()
        {
            if (revision != _configurationRevision)
                return;

            _activeFundProfile = null;
            IsLoading = false;
            ApplyLockedState();
        }
    }

    private void ResetReconciliationView(string reason)
    {
        _queueUnavailable = reason;
        _reconciliationSourceRows = [];
        ReconciliationRows.Clear();
        ReconciliationPostureText = BatchReconciliationActionText = reason;
    }

    private async Task LoadOperationsPostureAsync(CancellationToken ct)
    {
        var revision = _configurationRevision;
        var fund = _activeFundProfile;
        EvidenceRows.Clear();
        ResetReconciliationView("No reconciliation queue loaded.");
        if (_fundOperationsWorkspaceReadService is null || fund is null)
        {
            CloseReadinessText = "Operations continuity service is not registered.";
            CloseDetailText = "Close, evidence, and reconciliation posture cannot be loaded in this desktop session.";
            EvidencePostureText = "No accounting-record evidence summary loaded.";
            ReconciliationPostureText = "No reconciliation queue loaded.";
            return;
        }

        var workspace = await _fundOperationsWorkspaceReadService
            .GetWorkspaceAsync(new FundOperationsWorkspaceQuery(fund.FundProfileId, Currency: fund.BaseCurrency), ct)
            .ConfigureAwait(true);
        ct.ThrowIfCancellationRequested();
        if (revision != _configurationRevision ||
            !string.Equals(fund.FundProfileId, _fundContextService.CurrentFundProfile?.FundProfileId, StringComparison.OrdinalIgnoreCase))
            return;
        if (!string.Equals(fund.FundProfileId, workspace.FundProfileId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Reconciliation workspace does not match the active fund.");

        var governance = workspace.Governance;
        CloseReadinessText = governance?.CloseReadiness ?? "Close readiness is not available.";
        CloseDetailText = governance is null
            ? "Shared governance lifecycle projection did not return close state."
            : $"{governance.DecisionPosture} {governance.SignoffPosture}".Trim();
        EvidencePostureText = governance?.AccountingRecordSummary is null
            ? $"{governance?.EvidenceReferenceCount ?? 0} evidence reference(s) linked to the governance lifecycle."
            : governance.AccountingRecordSummary.Summary;

        if (governance?.AccountingRecordSummary is { } record)
        {
            EvidenceRows.ReplaceWith(record.EvidenceCategories.Select(category =>
                new AccountingWorkbenchRow(
                    category.Label,
                    category.IsComplete ? "Complete" : "Required",
                    category.Status,
                    category.RouteHint ?? string.Empty,
                    category.Key)));
        }

        if (workspace.Reconciliation.BreakQueue is null)
        {
            ResetReconciliationView(workspace.Reconciliation.BreakQueueUnavailableReason ?? "The reconciliation queue is unavailable.");
            return;
        }

        _queueUnavailable = null;
        ReconciliationPostureText = $"{workspace.Reconciliation.OpenBreakCount} open break(s), {workspace.Reconciliation.SecurityCoverageIssueCount} security coverage issue(s), {workspace.Reconciliation.RunCount} run(s).";
        _reconciliationSourceRows = workspace.Reconciliation.BreakQueue.Items;
        ApplyReconciliationView();
    }

    private IReadOnlyList<ReconciliationBreakQueueProjectionItemDto> _reconciliationSourceRows = [];

    private void ApplyReconciliationView()
    {
        if (_queueUnavailable is not null)
        {
            BatchReconciliationActionText = _queueUnavailable;
            return;
        }
        var rows = _reconciliationSourceRows;
        rows = SelectedReconciliationView switch
        {
            "Awaiting evidence" => rows.Where(row => row.EvidenceCount == 0 || string.IsNullOrWhiteSpace(row.EvidenceReference)).ToArray(),
            "Critical or SLA" => rows.Where(row => row.Severity == ReconciliationBreakSeverity.Critical || row.SlaState != ReconciliationCaseSlaState.OnTrack).ToArray(),
            "All" => rows,
            _ => rows.Where(row => row.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview).ToArray()
        };

        ReconciliationRows.ReplaceWith(rows.Take(100).Select(row =>
            new AccountingWorkbenchRow(
                row.BreakId,
                $"{row.Status} | {row.Severity}",
                row.Owner ?? "Unassigned",
                row.EvidenceReference ?? "Evidence required",
                row.RoutingTarget ?? string.Empty)));
        BatchReconciliationActionText = ReconciliationRows.Count == 0
            ? "No rows match this reconciliation view."
            : $"{ReconciliationRows.Count} row(s) prepared for batch owner/evidence review; mutations stay on the shared reconciliation endpoint.";
    }
}
