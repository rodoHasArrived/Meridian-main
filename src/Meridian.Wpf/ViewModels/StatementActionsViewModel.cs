using System.ComponentModel;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// One Fund Ledger session. A preview owns both the file bytes and its exact source scope.
/// Neither a changed file on disk nor an edited form can silently change a reviewed submission.
/// </summary>
public sealed partial class StatementActionsViewModel(
    StatementActionsApiClient api,
    Func<string, CancellationToken, Task> refresh) : ObservableObject
{
    private StatementUpload? _previewUpload;
    private CancellationTokenSource? _operation;

    [ObservableProperty] private bool _isIdle = true;
    [ObservableProperty] private string _feedback = "Load your authorized accounts to start an import.";
    [ObservableProperty] private StatementImportAccountDto[] _accounts = [];
    [ObservableProperty] private StatementMappingProfileDto[] _profiles = [];
    [ObservableProperty] private StatementImportAccountDto? _account;
    [ObservableProperty] private StatementPublicationRun[] _deliveries = [];
    [ObservableProperty] private StatementPublicationRun? _delivery;
    [ObservableProperty] private string _retryReason = "";
    [ObservableProperty] private bool _hasOlderDeliveries;

    public bool CanRetryPublication => Delivery is { Status: StatementPublicationStatus.Staged or StatementPublicationStatus.Retryable }
        && Account?.SupportsBankPublication == true && Delivery.AccountId == Account.AccountId
        && !string.IsNullOrWhiteSpace(RetryReason) && RetryReason.Length <= 500;
    [ObservableProperty] private StatementMappingProfileDto? _profile;
    [ObservableProperty] private string _sourceKind = "custodian";
    [ObservableProperty] private string _sourceInstitution = "";
    [ObservableProperty] private string _externalAccount = "";
    [ObservableProperty] private string _filePath = "";
    [ObservableProperty] private DateTime? _start;
    [ObservableProperty] private DateTime? _end;
    [ObservableProperty] private string _retryReviewId = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasChoices))] private StatementChoiceDto[] _choices = [];
    [ObservableProperty] private StatementChoiceDto? _choice;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BankSummary))] private StatementImportPreviewDto? _preview;
    [ObservableProperty] private StatementImportCommitResultDto? _receipt;
    [ObservableProperty] private bool _confirmQuarantine;

    public string[] SourceKinds { get; } = ["broker", "custodian"];
    public ObservableCollection<StatementReviewRow> Rows { get; } = [];
    public ObservableCollection<StatementImportRowOutcomeDto> Outcomes { get; } = [];

    public bool HasImportedRun => !string.IsNullOrWhiteSpace(Receipt?.RunId);

    public bool HasChoices => Choices.Length > 0;

    public string BankSummary => Preview?.BankStatement is { } b
        ? $"Bank statement {b.StatementDate:yyyy-MM-dd} · Revision {b.Revision} · {b.ProfileId} v{b.ProfileVersion}\n" +
          $"Received {b.Received} · Accepted {b.Accepted} · Duplicate {b.Duplicates} · Rejected {b.Rejected}\n" +
          $"{b.Currency} · Inflows {b.Inflows} · Outflows {b.Outflows} · Closing balance {b.ClosingBalance?.ToString() ?? "Unavailable"}" +
          (b.DriftDetected ? "\nBank columns changed. Verify the mappings before committing." : string.Empty)
        : string.Empty;

    public bool HasQuarantine => Preview is { QuarantinedRows.Count: > 0 } &&
        !string.IsNullOrWhiteSpace(Preview.QuarantineToken);

    public string QuarantineLabel => HasQuarantine
        ? $"Quarantine {Preview!.QuarantinedRows.Count} failed rows and retain clean rows pending repair. Matching waits for the complete statement."
        : "";

    public bool CanCommit => _previewUpload is not null && !string.IsNullOrWhiteSpace(Preview?.ReviewId)
        && (HasQuarantine ? ConfirmQuarantine : Preview.Status == "ReadyToImport" &&
            !Preview.Issues.Any(issue => issue.Severity.Equals("Error", StringComparison.OrdinalIgnoreCase)))
        && Rows.All(row => !row.Excluded || (row.Row.CanExclude && string.IsNullOrWhiteSpace(RetryReviewId) && !HasQuarantine && !string.IsNullOrWhiteSpace(row.Reason)))
        && (Rows.Count == 0 || Rows.Count < Preview.TotalRows || Rows.Any(row => !row.Excluded));

    public bool HasMore => Rows.Count < Preview?.TotalRows || Outcomes.Count < Receipt?.TotalRows;

    public string RowSummary => Receipt is not null
        ? $"Retained outcomes {Outcomes.Count} of {Receipt.TotalRows}"
        : Preview is null ? "" : $"Reviewed rows loaded {Rows.Count} of {Preview.TotalRows} · {Rows.Count(row => row.Excluded)} excluded";

    public string ReceiptText => Receipt is null ? "" :
        $"{Receipt.Status} · {Receipt.RecordCount} rows · {Receipt.BreakCount} breaks" +
        (Receipt.Duplicate ? " · duplicate, original retained" : "") +
        (string.IsNullOrWhiteSpace(Receipt.RunId) ? "" : $" · Run {Receipt.RunId}") +
        (Receipt.QuarantinedRows.Count > 0 ? $" · Quarantined lines {string.Join(", ", Receipt.QuarantinedRows)}" : "") +
        $" · {Receipt.NextAction}";

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(Account):
                Deliveries = [];
                Delivery = null;
                HasOlderDeliveries = false;
                RetryReason = "";
                OnPropertyChanged(nameof(CanRetryPublication));
                SourceInstitution = Account?.Institution ?? "";
                ExternalAccount = Account?.AccountCode ?? "";
                goto case nameof(ExternalAccount);
            case nameof(FilePath):
                Choices = [];
                Choice = null;
                goto case nameof(ExternalAccount);
            case nameof(SourceKind):
            case nameof(SourceInstitution):
            case nameof(Start):
            case nameof(End):
            case nameof(ExternalAccount):
            case nameof(Profile):
            case nameof(Choice):
            case nameof(RetryReviewId):
                ClearReview();
                break;
            case nameof(ConfirmQuarantine):
                OnPropertyChanged(nameof(CanCommit));
                break;
            case nameof(Receipt):
                OnPropertyChanged(nameof(ReceiptText));
                OnPropertyChanged(nameof(HasImportedRun));
                break;
        }
    }

    private void ClearReview()
    {
        _previewUpload = null;
        Preview = null;
        ConfirmQuarantine = false;
        Rows.Clear();
        Receipt = null;
        Outcomes.Clear();
        NotifyReview();
    }

    private void NotifyReview()
    {
        OnPropertyChanged(nameof(HasQuarantine));
        OnPropertyChanged(nameof(QuarantineLabel));
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(HasMore));
        OnPropertyChanged(nameof(RowSummary));
    }

    partial void OnDeliveryChanged(StatementPublicationRun? value)
    {
        RetryReason = "";
        OnPropertyChanged(nameof(CanRetryPublication));
    }

    partial void OnRetryReasonChanged(string value) => OnPropertyChanged(nameof(CanRetryPublication));

    [RelayCommand]
    private Task LoadDeliveriesAsync() => ExecuteAsync(ct => LoadDeliveryPageAsync(0, ct));

    [RelayCommand]
    private Task OlderDeliveriesAsync() => ExecuteAsync(ct => LoadDeliveryPageAsync(Deliveries.Length, ct));

    [RelayCommand]
    private Task RetryPublicationAsync() => ExecuteAsync(async ct =>
    {
        if (!CanRetryPublication || Delivery is not { } selected || !Deliveries.Contains(selected))
            return;
        var reason = RetryReason.Trim();
        Delivery = null;
        Deliveries = [];
        HasOlderDeliveries = false;
        var result = await api.RetryPublicationAsync(selected, reason, ct);
        ct.ThrowIfCancellationRequested();
        if (result.AccountId != Account?.AccountId || result.RunId != selected.RunId)
            throw new InvalidOperationException("Recovery is unconfirmed. Refresh statement history.");
        await LoadDeliveryPageAsync(0, ct);
        Feedback = result.Status == StatementPublicationStatus.Published
            ? "Statement published. Resume any interrupted reconciliation."
            : "The statement is still blocked. Check the retained revision.";
    });

    private async Task LoadDeliveryPageAsync(int offset, CancellationToken ct)
    {
        if (Account is not { SupportsBankPublication: true } account)
            return;
        var previous = offset == 0 ? [] : Deliveries;
        Delivery = null;
        Deliveries = [];
        HasOlderDeliveries = false;
        var page = await api.PublicationsAsync(account.AccountId, offset, ct);
        ct.ThrowIfCancellationRequested();
        if (Account != account || page.Any(r => r.AccountId != account.AccountId || !r.Counts.Balanced ||
            r.Status == StatementPublicationStatus.Published && (r.ReceiptId is null || r.BatchId is null)))
            throw new InvalidOperationException("The account or evidence changed. Refresh statement history.");
        Deliveries = previous.Concat(page).DistinctBy(r => r.RunId).ToArray();
        HasOlderDeliveries = page.Length == 10;
        Feedback = $"Loaded {Deliveries.Length} bank statement deliveries.";
    }

    [RelayCommand]
    private Task LoadAccountsAsync() => ExecuteAsync(async ct =>
    {
        var accountId = Account?.AccountId;
        var profileId = Profile?.ProfileId;
        ClearReview();
        var accounts = await api.AccountsAsync(ct);
        var profiles = await api.ProfilesAsync(ct);
        ct.ThrowIfCancellationRequested();
        Accounts = accounts;
        Profiles = profiles;
        Account = accounts.FirstOrDefault(item => item.AccountId == accountId);
        Profile = profiles.FirstOrDefault(item => item.ProfileId == profileId);
        Feedback = accounts.Length == 0
            ? "No accounts are available for import in this scope."
            : "Choose the statement, authorized account and period. Leave the mapping blank for automatic detection.";
    });

    [RelayCommand]
    private Task PreviewStatementAsync() => ExecuteAsync(async ct =>
    {
        ClearReview();
        if (Account is null || !Accounts.Contains(Account) || string.IsNullOrWhiteSpace(FilePath)
            || string.IsNullOrWhiteSpace(ExternalAccount) || string.IsNullOrWhiteSpace(SourceInstitution)
            || Start is null || End is null || Start > End)
        {
            Feedback = "Choose a file, fund account, institution, external account and valid date range.";
            return;
        }

        await using var stream = File.OpenRead(FilePath);
        if (stream.Length is <= 0 or > StatementConnectorLimits.MaxFileBytes)
        {
            Feedback = "Choose a non-empty statement of at most 20 MiB.";
            return;
        }

        var upload = new StatementUpload(Path.GetFileName(FilePath), new byte[stream.Length], Account.AccountId,
            ExternalAccount.Trim(), SourceInstitution.Trim(), SourceKind, DateOnly.FromDateTime(Start.Value),
            DateOnly.FromDateTime(End.Value), Profile?.ProfileId, Choice?.Selector, RetryReviewId.Trim());
        await stream.ReadExactlyAsync(upload.Content, ct);
        var preview = await api.PreviewAsync(upload, ct);
        ct.ThrowIfCancellationRequested();
        if (preview.StatementChoices.Count > 0 && Choice is null)
            Choices = preview.StatementChoices.ToArray();
        _previewUpload = upload;
        Preview = preview;
        AppendRows(preview.Rows);
        Feedback = $"{preview.FileName} · {preview.ConnectorDisplayName} · {preview.RecordCount} records · {preview.Status}. {preview.NextAction}";
    });

    private void AppendRows(IEnumerable<StatementImportReviewRowDto> rows)
    {
        foreach (var row in rows)
            Rows.Add(new StatementReviewRow(row, NotifyReview));
        NotifyReview();
    }

    [RelayCommand]
    private Task MoreAsync() => ExecuteAsync(async ct =>
    {
        if (Preview?.ReviewId is { } reviewId && HasMore)
        {
            var page = await api.MoreRowsAsync(reviewId, Rows.Count, ct);
            ct.ThrowIfCancellationRequested();
            AppendRows(page.Rows);
        }
        else if (Receipt?.ReviewId is { } receiptId && HasMore)
        {
            var page = await api.MoreOutcomesAsync(receiptId, Outcomes.Count, ct);
            ct.ThrowIfCancellationRequested();
            foreach (var outcome in page.RowOutcomes)
                Outcomes.Add(outcome);
            NotifyReview();
        }
        Feedback = RowSummary;
    });

    [RelayCommand]
    private Task CommitAsync() => ExecuteAsync(async ct =>
    {
        if (!CanCommit || _previewUpload is null || Preview?.ReviewId is not { } reviewId)
        {
            Feedback = "Preview the statement and resolve outstanding issues before committing.";
            return;
        }

        var decisions = Rows.Where(row => row.Excluded)
            .Select(row => new StatementImportRowDispositionDto(row.Row.RowId, "Exclude", row.Reason.Trim())).ToArray();
        var result = await api.CommitAsync(_previewUpload, reviewId, decisions,
            HasQuarantine ? Preview.QuarantineToken : null, ct);
        ct.ThrowIfCancellationRequested();
        ClearReview();
        var quarantined = result.Status == "Quarantined";
        RetryReviewId = quarantined ? result.ReviewId ?? reviewId : "";
        Receipt = result;
        foreach (var outcome in result.RowOutcomes)
            Outcomes.Add(outcome);
        NotifyReview();
        Feedback = quarantined
            ? "Correct the mapping and preview the original statement again. Keep the retry review ID for this repair."
            : "Review the retained outcomes below.";
        if (!quarantined && !string.IsNullOrWhiteSpace(result.RunId))
        {
            RunId = result.RunId;
            await RefreshAsync(result.RunId, ct);
        }
    });

    private async Task RefreshAsync(string runId, CancellationToken ct)
    {
        try
        {
            await refresh(runId, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            Feedback += " The request completed, but the queue could not refresh. Refresh statements before continuing.";
        }
    }

    private async Task ExecuteAsync(Func<CancellationToken, Task> action)
    {
        if (!IsIdle)
            return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        IsIdle = false;
        Feedback = "Contacting the workstation…";
        try
        {
            await action(operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            // Session reset already removed the prior operator's evidence.
        }
        catch (Exception ex)
        {
            if (!operation.IsCancellationRequested)
                Feedback = ex is InvalidOperationException ? ex.Message : "Unable to read the statement or verify the request. Check the file and connection.";
        }
        finally
        {
            _operation = null;
            IsIdle = true;
        }
    }

    public void ResetSession()
    {
        _operation?.Cancel();
        ClearReview();
        Accounts = [];
        Profiles = [];
        Account = null;
        Profile = null;
        Choices = [];
        Choice = null;
        FilePath = ExternalAccount = SourceInstitution = RetryReviewId = "";
        Start = End = null;
        RunId = null;
        Feedback = "Load authorized accounts for the current session.";
    }
}

public sealed partial class StatementReviewRow(StatementImportReviewRowDto row, Action changed) : ObservableObject
{
    public StatementImportReviewRowDto Row { get; } = row;
    [ObservableProperty] private bool _excluded;
    [ObservableProperty] private string _reason = "";
    partial void OnExcludedChanged(bool value) => changed();
    partial void OnReasonChanged(string value) => changed();
}
