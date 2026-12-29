using System.Collections.ObjectModel;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services.Reconciliation;
using Meridian.Wpf.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// reconciliation-006: governed casework actions beyond review, resolve and dismiss — assign, waive,
/// supersede, sign-off, privileged reopen — plus the selected case's retained audit history.
/// <para>
/// Whether a decision is allowed for this case and user — lifecycle, authority, separation of
/// duties — is the server's published <see cref="FundReconciliationBreakQueueRow.PermittedCommands"/>,
/// combined through <see cref="CaseworkActionAvailability"/>. The desktop only adds whether the form
/// holds the fields the decision needs; it no longer re-derives eligibility from lifecycle state, and
/// a case without published permissions offers no casework decision. The server re-validates every
/// submission and its refusal text is shown unchanged.
/// </para>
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

    /// <summary>Fields the last casework decision changed, comparing the reviewed case with the returned one.</summary>
    public ObservableCollection<CaseworkChange> CaseworkChangeRows { get; } = [];

    private string _caseworkChangeSummaryText = string.Empty;

    public string CaseworkChangeSummaryText
    {
        get => _caseworkChangeSummaryText;
        private set => SetProperty(ref _caseworkChangeSummaryText, value);
    }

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

    private bool CanSubmitCasework =>
        SupportsSelectedBreakActions &&
        !_isReconciliationActionInFlight &&
        !string.IsNullOrWhiteSpace(ReconciliationOperatorText);

    // Waive and supersede are material dispositions: a reason, retained evidence and an independent
    // approver with an approval reference. These are form inputs the server validates on submit.
    private string? MissingDispositionApproval()
    {
        if (string.IsNullOrWhiteSpace(CaseworkReasonText) ||
            string.IsNullOrWhiteSpace(CaseworkEvidenceText) ||
            string.IsNullOrWhiteSpace(CaseworkApprovalActorText) ||
            string.IsNullOrWhiteSpace(CaseworkApprovalReferenceText))
        {
            return "Enter a reason, evidence, an approver and an approval reference.";
        }

        return string.Equals(CaseworkApprovalActorText.Trim(), ReconciliationOperatorText.Trim(), StringComparison.OrdinalIgnoreCase)
            ? "The approver must be someone other than you."
            : null;
    }

    private CaseworkActionDecision AssignDecision => Decide("Assign",
        string.IsNullOrWhiteSpace(CaseworkAssigneeText) ? "Enter an assignee." : null);

    private CaseworkActionDecision WaiveDecision => Decide("Waive", MissingDispositionApproval());

    private CaseworkActionDecision SupersedeDecision => Decide("Supersede",
        MissingDispositionApproval()
        ?? (string.IsNullOrWhiteSpace(CaseworkSupersedingBreakIdText)
            ? "Enter the successor break id."
            : string.Equals(CaseworkSupersedingBreakIdText.Trim(), SelectedBreakQueueItem?.BreakId, StringComparison.OrdinalIgnoreCase)
                ? "A case cannot supersede itself."
                : null));

    // The server publishes whether the current user may sign off at all. When the operator named in
    // the form is the resolver, the server additionally needs the privileged override and a reason.
    private CaseworkActionDecision SignOffDecision => Decide("SignOff",
        string.Equals(SelectedBreakQueueItem?.ResolvedBy, ReconciliationOperatorText.Trim(), StringComparison.OrdinalIgnoreCase) &&
        (!CaseworkPrivileged || string.IsNullOrWhiteSpace(CaseworkReasonText))
            ? "You resolved this case: select privileged override and enter a reason, or ask another operator."
            : null);

    private CaseworkActionDecision ReopenDecision => Decide("Reopen",
        !CaseworkPrivileged || string.IsNullOrWhiteSpace(CaseworkReasonText)
            ? "Select privileged override and enter a reason."
            : null);

    private CaseworkActionDecision Decide(string action, string? missingInput)
        => CaseworkActionAvailability.Evaluate(SelectedBreakQueueItem?.PermittedCommands, action, missingInput);

    public bool CanAssignSelectedBreak => CanSubmitCasework && AssignDecision.Enabled;

    public bool CanWaiveSelectedBreak => CanSubmitCasework && WaiveDecision.Enabled;

    public bool CanSupersedeSelectedBreak => CanSubmitCasework && SupersedeDecision.Enabled;

    public bool CanSignOffSelectedBreak => CanSubmitCasework && SignOffDecision.Enabled;

    public bool CanReopenSelectedBreak => CanSubmitCasework && ReopenDecision.Enabled;

    public bool CanLoadSelectedBreakAudit =>
        SelectedBreakQueueItem is not null &&
        !_isReconciliationActionInFlight;

    /// <summary>Why each unavailable casework decision is unavailable, in the server's words where it gave them.</summary>
    public string CaseworkRequirementText => SelectedBreakQueueItem is null
        ? "Select a case to see the casework actions available for it."
        : string.IsNullOrWhiteSpace(ReconciliationOperatorText)
            ? "Enter your operator name to submit casework."
            : CaseworkActionAvailability.Describe([AssignDecision, WaiveDecision, SupersedeDecision, SignOffDecision, ReopenDecision]);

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

        var reviewed = SelectedBreakQueueItem;
        var accepted = await ExecuteBreakQueueActionAsync(
            reviewed,
            (breakRow, token) => _fundReconciliationWorkbenchService.ApplyCaseworkAsync(breakRow, request, token),
            successMessage,
            ct);

        // Compare the case the operator reviewed with the case now shown. A missing or different
        // case is stated rather than diffed against something else.
        var current = SelectedBreakQueueItem;
        CaseworkChangeRows.Clear();
        if (!accepted)
        {
            CaseworkChangeSummaryText = string.Empty;
            return;
        }

        if (current is null || !string.Equals(current.BreakId, reviewed.BreakId, StringComparison.OrdinalIgnoreCase))
        {
            CaseworkChangeSummaryText = "The reviewed case is no longer selected; open it to see its current record.";
            return;
        }

        if (current.Version == reviewed.Version)
        {
            CaseworkChangeSummaryText = "The case record did not change.";
            return;
        }

        foreach (var change in CaseworkChanges.Compare(Snapshot(reviewed), Snapshot(current)))
        {
            CaseworkChangeRows.Add(change);
        }

        CaseworkChangeSummaryText = $"{CaseworkActionAvailability.Label(action.ToString())} changed {CaseworkChangeRows.Count} field(s) on {reviewed.BreakId}.";
    }

    private static CaseworkCaseSnapshot Snapshot(FundReconciliationBreakQueueRow row)
        => new(row.BreakId, row.StatusLabel, row.LifecycleState.ToString(), row.AssignedToLabel, row.Version,
            row.RootCauseCodeLabel, row.ResolutionCodeLabel, row.ResolvedBy, SignedOffBy: null);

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
        CaseworkChangeRows.Clear();
        CaseworkChangeSummaryText = string.Empty;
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
