using Meridian.Contracts.Ledger;

namespace Meridian.Wpf.ViewModels.Accounting;

/// <summary>
/// Governed reopen of a locked close period, matching the browser close cockpit. The server
/// enforces the controller role, segregation and evidence; this surface only collects the required
/// rationale, incident, justification, approval reference, impact and evidence links.
/// </summary>
public sealed partial class AccountingCloseViewModel
{
    private IAsyncRelayCommand? _reopenClosePeriodCommand;
    private string _reopenRationale = string.Empty;
    private string _reopenIncidentId = string.Empty;
    private string _reopenJustification = string.Empty;
    private string _reopenApprovalReference = string.Empty;
    private string _reopenImpactSummary = string.Empty;
    private string _reopenEvidenceLinksText = string.Empty;
    private string _closePeriodReopenStatusText = "Load a locked close plan before reopening the accounting period.";

    /// <summary>Reopens the loaded, locked close period with the entered governance evidence.</summary>
    public IAsyncRelayCommand ReopenClosePeriodCommand
        => _reopenClosePeriodCommand ??= new AsyncRelayCommand(ReopenClosePeriodAsync, CanReopenClosePeriod);

    public string ReopenRationale
    {
        get => _reopenRationale;
        set => SetReopenField(ref _reopenRationale, value);
    }

    public string ReopenIncidentId
    {
        get => _reopenIncidentId;
        set => SetReopenField(ref _reopenIncidentId, value);
    }

    public string ReopenJustification
    {
        get => _reopenJustification;
        set => SetReopenField(ref _reopenJustification, value);
    }

    public string ReopenApprovalReference
    {
        get => _reopenApprovalReference;
        set => SetReopenField(ref _reopenApprovalReference, value);
    }

    public string ReopenImpactSummary
    {
        get => _reopenImpactSummary;
        set => SetReopenField(ref _reopenImpactSummary, value);
    }

    /// <summary>Evidence links, one per line.</summary>
    public string ReopenEvidenceLinksText
    {
        get => _reopenEvidenceLinksText;
        set => SetReopenField(ref _reopenEvidenceLinksText, value);
    }

    public string ClosePeriodReopenStatusText
    {
        get => _closePeriodReopenStatusText;
        private set => SetProperty(ref _closePeriodReopenStatusText, value ?? string.Empty);
    }

    private void SetReopenField(ref string field, string? value)
    {
        if (!SetProperty(ref field, value ?? string.Empty))
            return;
        RefreshClosePeriodReopen();
    }

    /// <summary>Called whenever a close plan is applied so reopen availability follows the lock.</summary>
    private void RefreshClosePeriodReopen()
    {
        ClosePeriodReopenStatusText = ResolveClosePeriodReopenStatus();
        ReopenClosePeriodCommand.NotifyCanExecuteChanged();
    }

    private IReadOnlyList<string> ReopenEvidenceLinks()
        => _reopenEvidenceLinksText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private string? MissingReopenField()
        => string.IsNullOrWhiteSpace(_reopenRationale) ? "a rationale"
            : string.IsNullOrWhiteSpace(_reopenIncidentId) ? "an incident ID"
            : string.IsNullOrWhiteSpace(_reopenJustification) ? "a justification"
            : string.IsNullOrWhiteSpace(_reopenApprovalReference) ? "an approval reference"
            : string.IsNullOrWhiteSpace(_reopenImpactSummary) ? "an impact summary"
            : ReopenEvidenceLinks().Count == 0 ? "at least one evidence link"
            : null;

    private string ResolveClosePeriodReopenStatus()
    {
        if (_closeManagementService is null)
            return "Close management service is not registered for this desktop session.";
        if (_closePlan is null)
            return "Load a locked close plan before reopening the accounting period.";
        if (_closeWorkflowId == Guid.Empty)
            return $"Close plan {_closePlan.PeriodId} loaded without workflow context; reopen is disabled.";
        if (!_closePlan.IsPeriodLocked)
            return $"Close plan {_closePlan.PeriodId} is open; only a locked period can be reopened.";
        if (!TryGetCloseControllerAuthority(out _, out _))
            return "Reopening the close period requires an authenticated Controller or Fund Controller session.";
        if (!TryGetCloseMutationScope(out _, out _))
            return "Reopening the close period requires authenticated tenant and company scope.";
        return MissingReopenField() is { } missing
            ? $"Enter {missing} to reopen close period {_closePlan.PeriodId}."
            : $"Close period {_closePlan.PeriodId} is ready for a governed reopen.";
    }

    private bool CanReopenClosePeriod()
        => _closeManagementService is not null
           && _closeWorkflowId != Guid.Empty
           && _closePlan is { IsPeriodLocked: true }
           && TryGetCloseControllerAuthority(out _, out _)
           && TryGetCloseMutationScope(out _, out _)
           && MissingReopenField() is null;

    private async Task ReopenClosePeriodAsync()
    {
        if (!CanReopenClosePeriod()
            || !TryGetCloseControllerAuthority(out var actor, out var controllerRole)
            || !TryGetCloseMutationScope(out var tenantId, out var companyId))
        {
            ClosePeriodReopenStatusText = ResolveClosePeriodReopenStatus();
            return;
        }

        var selectionRevision = _closeWorkflowSelectionRevision;
        var selectedWorkflowId = _closeWorkflowId;
        var periodId = _closePlan!.PeriodId;
        try
        {
            var request = new ReopenClosePeriodRequestDto(
                _closeWorkflowId,
                _closeWorkflowVersion,
                actor,
                controllerRole,
                _reopenRationale.Trim(),
                _reopenIncidentId.Trim(),
                _reopenJustification.Trim(),
                _reopenApprovalReference.Trim(),
                _reopenImpactSummary.Trim(),
                ReopenEvidenceLinks());
            var result = await _closeManagementService!
                .ReopenClosePeriodScopedAsync(request, actor, tenantId, companyId)
                .ConfigureAwait(true);

            if (!IsCurrentCloseWorkflowSelection(selectionRevision, selectedWorkflowId))
                return;

            if (result is null)
            {
                ClosePeriodReopenStatusText = $"Close workflow {selectedWorkflowId:D} was not found.";
                return;
            }

            if (result.Plan is not null)
                ApplyClosePlan(selectedWorkflowId, result.Transition?.NewVersion ?? _closeWorkflowVersion, result.Plan);

            ClosePeriodReopenStatusText = result.IsReopened
                ? $"Reopened close period {result.Plan?.PeriodId ?? periodId} with retained reopen evidence."
                : $"Close period reopen is blocked by {result.Issues.Count} issue(s): "
                    + string.Join("; ", result.Issues.Select(static issue => issue.Message));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            if (IsCurrentCloseWorkflowSelection(selectionRevision, selectedWorkflowId))
                ClosePeriodReopenStatusText = $"Close-period reopen could not be retained: {ex.Message}";
        }
    }
}
