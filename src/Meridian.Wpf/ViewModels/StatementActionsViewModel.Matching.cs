using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Wpf.ViewModels;

public sealed partial class StatementActionsViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRun))] private string? _runId;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanRetry))] private StatementManualMatchWorkspaceDto? _workspace;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanRetry))] private StatementManualMatchGroupDto? _selectedGroup;
    [ObservableProperty] private StatementCandidateRow[] _statementLines = [];
    [ObservableProperty] private StatementCandidateRow[] _ledgerLines = [];
    [ObservableProperty] private string _selectionText = "Load unmatched transactions for a statement run.";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanMatch))] private string _reason = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanMatch))] private bool _balanced;

    public bool CanRetry => SelectedGroup is not null && Workspace?.CanMatch == true
        && Workspace.RetryableGroupIds.Contains(SelectedGroup.MatchGroupId);
    public bool HasRun => !string.IsNullOrWhiteSpace(RunId);
    public bool CanMatch => Workspace?.CanMatch == true && Balanced
        && !string.IsNullOrWhiteSpace(Reason) && Reason.Length <= 2000;

    private string? _bankReportId;
    public bool CanResumeBankReport => HasRun && !string.IsNullOrWhiteSpace(_bankReportId);

    public void SetBankReport(string? workflowId)
    {
        _bankReportId = workflowId;
        OnPropertyChanged(nameof(CanResumeBankReport));
    }

    partial void OnRunIdChanged(string? value)
    {
        SetBankReport(null);
        ShowWorkspace(null);
    }

    [RelayCommand]
    private Task ResumeBankReportAsync() => ExecuteAsync(async ct =>
    {
        if (!CanResumeBankReport || RunId is not { } runId || _bankReportId is not { } workflowId)
            return;
        var report = await api.ResumeBankReportAsync(workflowId, runId, ct);
        ct.ThrowIfCancellationRequested();
        if (RunId != runId || _bankReportId != workflowId || report.StatementRunId is not { } comparisonId)
            return;
        RunId = comparisonId;
        Feedback = report.RecoveryAction ?? $"Statement report status is {report.Status}.";
        await RefreshAsync(comparisonId, ct);
    });

    [RelayCommand]
    private Task LoadCandidatesAsync() => ExecuteAsync(async ct =>
    {
        if (RunId is not { Length: > 0 } runId)
            return;
        ShowWorkspace(null);
        var result = await api.CandidatesAsync(runId, ct);
        ct.ThrowIfCancellationRequested();
        if (RunId == runId)
        {
            ShowWorkspace(result);
            Feedback = $"{result.Candidates.Count} available transactions · {result.Groups.Count} manual groups." +
                (result.PendingGroupIds.Count == 0 ? "" : " Pending handoffs require the original operator. " + string.Join(", ", result.PendingGroupIds));
        }
    });

    [RelayCommand]
    private Task ReconcileAsync() => PreviewMatchingAsync(RunId);

    [RelayCommand]
    private Task ReconcileImportAsync() => PreviewMatchingAsync(Receipt?.RunId);

    private Task PreviewMatchingAsync(string? runId) => ExecuteAsync(async ct =>
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            Feedback = "Select a statement run or complete the import to preview matching.";
            return;
        }
        var result = await api.ReconcileAsync(runId, ct);
        ct.ThrowIfCancellationRequested();
        if (result.RunId != runId)
            throw new InvalidOperationException("The returned preview belongs to a different run. Select the run again.");
        Feedback = result.MatchingPreview is { } preview
            ? $"Run {runId} preview · {preview.MatchCount} matches · {preview.BreakCount} breaks. " +
                (preview.AgreesWithRetainedRun ? "Agrees with retained matching." : "Differs from retained matching. The retained run is unchanged.")
            : "The server did not return a new matching preview. Retained matching is unchanged.";
    });

    [RelayCommand]
    private Task MatchAsync() => ExecuteAsync(async ct =>
    {
        if (!CanMatch || Workspace is null || Workspace.RunId != RunId)
        {
            Feedback = "Review the selected run, residual and rationale before matching.";
            return;
        }
        await SaveMatchAsync(Workspace.RunId, SelectedMembers(), Reason.Trim(), ct);
    });

    [RelayCommand]
    private Task RetryAsync() => ExecuteAsync(async ct =>
    {
        if (CanRetry && SelectedGroup is { } group && Workspace is { } workspace)
            await SaveMatchAsync(workspace.RunId, group.Members, group.Reason, ct);
        else
            Feedback = "Select a pending handoff saved by your account.";
    });

    private async Task SaveMatchAsync(string runId, IReadOnlyList<StatementMatchCandidateDto> members, string reason, CancellationToken ct)
    {
        var selection = members.Select(member => new StatementMatchSelectionDto(member.BreakId, member.Version)).Distinct().ToArray();
        var result = await api.MatchAsync(runId, new StatementManualMatchRequestDto(selection, reason), ct);
        ct.ThrowIfCancellationRequested();
        if (result.RunId != runId || !result.Groups.Any(group => !result.PendingGroupIds.Contains(group.MatchGroupId)
            && group.Members.Select(member => new StatementMatchSelectionDto(member.BreakId, member.Version)).ToHashSet().SetEquals(selection)))
            throw new InvalidOperationException("The saved group could not be verified. Reload the run before continuing.");
        Feedback = $"Match recorded for {selection.Length} cases in {runId}.";
        if (RunId == runId)
        {
            await RefreshAsync(runId, ct);
            ct.ThrowIfCancellationRequested();
            if (RunId == runId)
                ShowWorkspace(result);
        }
    }

    private void ShowWorkspace(StatementManualMatchWorkspaceDto? workspace)
    {
        if (workspace is not null && workspace.RunId != RunId)
            throw new InvalidOperationException("The returned candidates belong to another run. Refresh the selected run.");
        SelectedGroup = null;
        Workspace = workspace;
        Reason = "";
        // A suggested pair is one versioned case. Toggling either member selects the entire case.
        var toggles = new Dictionary<string, StatementCaseToggle>(StringComparer.Ordinal);
        var rows = (workspace?.Candidates ?? []).Select(candidate =>
        {
            if (!toggles.TryGetValue(candidate.BreakId, out var toggle))
                toggles.Add(candidate.BreakId, toggle = new StatementCaseToggle(UpdateResidual));
            return new StatementCandidateRow(candidate, toggle);
        }).ToArray();
        StatementLines = rows.Where(row => row.Member.IsStatement).ToArray();
        LedgerLines = rows.Where(row => !row.Member.IsStatement).ToArray();
        UpdateResidual();
    }

    private StatementMatchCandidateDto[] SelectedMembers() =>
        StatementLines.Concat(LedgerLines).Where(row => row.Toggle.Selected).Select(row => row.Member).ToArray();

    private void UpdateResidual()
    {
        Balanced = false;
        var members = SelectedMembers();
        if (Workspace is null)
            SelectionText = "Load unmatched transactions for the selected run.";
        else if (!Workspace.CanMatch)
            SelectionText = "Read only. Your current permissions do not allow manual matching.";
        else if (members.Length == 0)
            SelectionText = "Select both sides. Suggested pairs are selected together.";
        else if (members.Select(item => item.Currency).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1 ||
                 members.Select(item => item.Activity).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1 ||
                 members.Select(item => item.ComparedAs ?? item.Symbol ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
            SelectionText = "Select one activity, instrument and currency at a time.";
        else if (members.Select(item => item.BreakId).Distinct().Count() > 100)
            SelectionText = "Select up to 100 cases at a time.";
        else
        {
            var amount = StatementManualMatching.Residual(members, item => item.Amount);
            var quantity = StatementManualMatching.Residual(members, item => item.Quantity);
            var statementCount = members.Count(item => item.IsStatement);
            Balanced = statementCount > 0 && statementCount < members.Length && amount == "0" && quantity == "0";
            SelectionText = $"{statementCount} statement · {members.Length - statementCount} ledger · Statement minus ledger " +
                $"{amount ?? "unavailable"} {members[0].Currency} · Quantity residual {quantity ?? "unavailable"}";
        }
    }
}

public sealed record StatementCandidateRow(StatementMatchCandidateDto Member, StatementCaseToggle Toggle);

public sealed partial class StatementCaseToggle(Action changed) : ObservableObject
{
    [ObservableProperty] private bool _selected;
    partial void OnSelectedChanged(bool value) => changed();
}
