using System.Collections.ObjectModel;
using Meridian.Contracts.Workstation;
using Meridian.Wpf.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// reconciliation-006: governed casework actions beyond review, resolve and dismiss — assign, waive,
/// supersede, sign-off, privileged reopen — plus the selected case's retained audit history. The
/// availability checks mirror the server's required fields so an operator sees what is missing;
/// the server remains authoritative and its refusal text is shown unchanged.
/// </summary>
public sealed partial class FundLedgerViewModel
{
    private string _caseworkReasonText = string.Empty;
    private string _caseworkAssigneeText = string.Empty;
    private string _caseworkEvidenceText = string.Empty;
    private string _caseworkApprovalActorText = string.Empty;
    private string _caseworkApprovalReferenceText = string.Empty;
    private string _caseworkSupersedingBreakIdText = string.Empty;
    private bool _caseworkPrivileged;
    private string _caseworkAuditStatusText = "Select a case and load its audit history.";

    public ObservableCollection<FundReconciliationAuditRow> ReconciliationCaseAuditRows { get; } = [];

    public string CaseworkReasonText
    {
        get => _caseworkReasonText;
        set => SetCaseworkField(ref _caseworkReasonText, value);
    }

    public string CaseworkAssigneeText
    {
        get => _caseworkAssigneeText;
        set => SetCaseworkField(ref _caseworkAssigneeText, value);
    }

    public string CaseworkEvidenceText
    {
        get => _caseworkEvidenceText;
        set => SetCaseworkField(ref _caseworkEvidenceText, value);
    }

    public string CaseworkApprovalActorText
    {
        get => _caseworkApprovalActorText;
        set => SetCaseworkField(ref _caseworkApprovalActorText, value);
    }

    public string CaseworkApprovalReferenceText
    {
        get => _caseworkApprovalReferenceText;
        set => SetCaseworkField(ref _caseworkApprovalReferenceText, value);
    }

    public string CaseworkSupersedingBreakIdText
    {
        get => _caseworkSupersedingBreakIdText;
        set => SetCaseworkField(ref _caseworkSupersedingBreakIdText, value);
    }

    public bool CaseworkPrivileged
    {
        get => _caseworkPrivileged;
        set
        {
            if (SetProperty(ref _caseworkPrivileged, value))
            {
                NotifyCaseworkStateChanged();
            }
        }
    }

    public string ReconciliationCaseAuditStatusText
    {
        get => _caseworkAuditStatusText;
        private set => SetProperty(ref _caseworkAuditStatusText, value);
    }

    private bool IsSelectedCaseActive =>
        SelectedBreakQueueItem?.LifecycleState is ReconciliationCaseLifecycleState.Open
            or ReconciliationCaseLifecycleState.InReview
            or ReconciliationCaseLifecycleState.Investigating
            or ReconciliationCaseLifecycleState.AwaitingEvidence
            or ReconciliationCaseLifecycleState.Reopened;

    private bool CanSubmitCasework =>
        SupportsSelectedBreakActions &&
        !_isReconciliationActionInFlight &&
        !string.IsNullOrWhiteSpace(ReconciliationOperatorText);

    public bool CanAssignSelectedBreak =>
        CanSubmitCasework && SelectedBreakQueueItem?.Allows("Assign") == true &&
        IsSelectedCaseActive &&
        !string.IsNullOrWhiteSpace(CaseworkAssigneeText);

    // Waive and supersede are material dispositions: a reason, retained evidence and an independent
    // approver with an approval reference, as the server requires.
    private bool HasIndependentDispositionApproval =>
        !string.IsNullOrWhiteSpace(CaseworkReasonText) &&
        !string.IsNullOrWhiteSpace(CaseworkEvidenceText) &&
        !string.IsNullOrWhiteSpace(CaseworkApprovalActorText) &&
        !string.IsNullOrWhiteSpace(CaseworkApprovalReferenceText) &&
        !string.Equals(CaseworkApprovalActorText.Trim(), ReconciliationOperatorText.Trim(), StringComparison.OrdinalIgnoreCase);

    public bool CanWaiveSelectedBreak =>
        CanSubmitCasework && SelectedBreakQueueItem?.Allows("Waive") == true &&
        IsSelectedCaseActive &&
        HasIndependentDispositionApproval;

    public bool CanSupersedeSelectedBreak =>
        CanSubmitCasework && SelectedBreakQueueItem?.Allows("Supersede") == true &&
        IsSelectedCaseActive &&
        HasIndependentDispositionApproval &&
        !string.IsNullOrWhiteSpace(CaseworkSupersedingBreakIdText) &&
        !string.Equals(CaseworkSupersedingBreakIdText.Trim(), SelectedBreakQueueItem?.BreakId, StringComparison.OrdinalIgnoreCase);

    // The resolver cannot sign off their own resolution unless privileged with a reason.
    public bool CanSignOffSelectedBreak =>
        CanSubmitCasework && SelectedBreakQueueItem?.Allows("SignOff") == true &&
        SelectedBreakQueueItem?.LifecycleState == ReconciliationCaseLifecycleState.Resolved &&
        (!string.Equals(SelectedBreakQueueItem.ResolvedBy, ReconciliationOperatorText.Trim(), StringComparison.OrdinalIgnoreCase) ||
         (CaseworkPrivileged && !string.IsNullOrWhiteSpace(CaseworkReasonText)));

    public bool CanReopenSelectedBreak =>
        CanSubmitCasework && SelectedBreakQueueItem?.Allows("Reopen") == true &&
        SelectedBreakQueueItem?.LifecycleState == ReconciliationCaseLifecycleState.SignedOff &&
        CaseworkPrivileged &&
        !string.IsNullOrWhiteSpace(CaseworkReasonText);

    public bool CanLoadSelectedBreakAudit =>
        SelectedBreakQueueItem is not null &&
        !_isReconciliationActionInFlight;

    public string CaseworkRequirementText => SelectedBreakQueueItem?.LifecycleState switch
    {
        null => "Select a case to see the casework actions available for it.",
        ReconciliationCaseLifecycleState.Resolved =>
            SelectedBreakQueueItem.PermittedCommands?.FirstOrDefault(item => item.Action == "SignOff")?.DisabledReason
            ?? "Sign-off needs an operator other than the resolver, or privileged override with a reason.",
        ReconciliationCaseLifecycleState.SignedOff =>
            "Reopen is privileged and needs a reason.",
        _ when IsSelectedCaseActive =>
            "Assign needs an assignee. Waive and supersede need a reason, evidence, and an approver other than you with an approval reference; supersede also needs the successor break id.",
        var state => $"No casework action is available from {state}."
    };

    public Task AssignSelectedBreakAsync(CancellationToken ct = default)
        => SubmitCaseworkAsync(
            CanAssignSelectedBreak,
            FundReconciliationCaseworkAction.Assign,
            "Assign needs an operator, an assignee, and an active case.",
            "Case assigned.",
            ct);

    public Task WaiveSelectedBreakAsync(CancellationToken ct = default)
        => SubmitCaseworkAsync(
            CanWaiveSelectedBreak,
            FundReconciliationCaseworkAction.Waive,
            "Waive needs a reason, evidence, and an approver other than you with an approval reference.",
            "Case waived with independent approval recorded.",
            ct);

    public Task SupersedeSelectedBreakAsync(CancellationToken ct = default)
        => SubmitCaseworkAsync(
            CanSupersedeSelectedBreak,
            FundReconciliationCaseworkAction.Supersede,
            "Supersede needs a reason, evidence, a distinct successor break id, and an approver other than you with an approval reference.",
            "Case superseded by its successor.",
            ct);

    public Task SignOffSelectedBreakAsync(CancellationToken ct = default)
        => SubmitCaseworkAsync(
            CanSignOffSelectedBreak,
            FundReconciliationCaseworkAction.SignOff,
            "Sign-off needs a resolved case and an operator other than the resolver, or privileged override with a reason.",
            "Case signed off.",
            ct);

    public Task ReopenSelectedBreakAsync(CancellationToken ct = default)
        => SubmitCaseworkAsync(
            CanReopenSelectedBreak,
            FundReconciliationCaseworkAction.Reopen,
            "Reopen needs a signed-off case, privileged override, and a reason.",
            "Case reopened.",
            ct);

    public async Task LoadSelectedBreakAuditAsync(CancellationToken ct = default)
    {
        var selected = SelectedBreakQueueItem;
        if (selected is null)
        {
            ReconciliationCaseAuditStatusText = "Select a case to load its audit history.";
            return;
        }

        ReconciliationCaseAuditStatusText = "Loading audit history...";
        var rows = await _fundReconciliationWorkbenchService.GetAuditHistoryAsync(selected, ct);
        if (!ReferenceEquals(selected, SelectedBreakQueueItem))
        {
            return;
        }

        ReconciliationCaseAuditRows.Clear();
        foreach (var row in rows)
        {
            ReconciliationCaseAuditRows.Add(row);
        }

        ReconciliationCaseAuditStatusText = rows.Count == 0
            ? "No retained audit history for this case."
            : $"{rows.Count} retained audit event(s), newest first.";
    }

    private async Task SubmitCaseworkAsync(
        bool canSubmit,
        FundReconciliationCaseworkAction action,
        string unavailableMessage,
        string successMessage,
        CancellationToken ct)
    {
        if (!canSubmit || SelectedBreakQueueItem is null)
        {
            ReconciliationActionFeedbackText = unavailableMessage;
            return;
        }

        var request = new FundReconciliationCaseworkRequest(
            action,
            ReconciliationOperatorText.Trim(),
            Reason: CaseworkReasonText,
            Assignee: CaseworkAssigneeText,
            EvidenceReference: CaseworkEvidenceText,
            ApprovalActor: CaseworkApprovalActorText,
            ApprovalReference: CaseworkApprovalReferenceText,
            SupersedingBreakId: CaseworkSupersedingBreakIdText,
            Privileged: CaseworkPrivileged);

        await ExecuteBreakQueueActionAsync(
            SelectedBreakQueueItem,
            (breakRow, token) => _fundReconciliationWorkbenchService.ApplyCaseworkAsync(breakRow, request, token),
            successMessage,
            ct);
    }

    private void SetCaseworkField(ref string field, string? value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (SetProperty(ref field, value ?? string.Empty, propertyName))
        {
            NotifyCaseworkStateChanged();
        }
    }

    private void ResetCaseworkAuditForSelection()
    {
        ReconciliationCaseAuditRows.Clear();
        ReconciliationCaseAuditStatusText = SelectedBreakQueueItem is null
            ? "Select a case and load its audit history."
            : "Load audit history to see this case's retained events.";
    }

    private void NotifyCaseworkStateChanged()
    {
        RaisePropertyChanged(nameof(CanAssignSelectedBreak));
        RaisePropertyChanged(nameof(CanWaiveSelectedBreak));
        RaisePropertyChanged(nameof(CanSupersedeSelectedBreak));
        RaisePropertyChanged(nameof(CanSignOffSelectedBreak));
        RaisePropertyChanged(nameof(CanReopenSelectedBreak));
        RaisePropertyChanged(nameof(CanLoadSelectedBreakAudit));
        RaisePropertyChanged(nameof(CaseworkRequirementText));
    }
}
