using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Ledger;

namespace Meridian.Wpf.ViewModels.Accounting;

/// <summary>Owns one chart draft and its command. Only the active book may publish a save result.</summary>
internal sealed class AccountingChartAccountViewModel : BindableBase
{
    private readonly IAccountingConfigurationService _service;
    private readonly Func<string?> _currentFund;
    private readonly Func<string> _currentActor;
    private readonly Func<AccountingConfigurationWorkspaceDto, CancellationToken, Task> _saved;
    private readonly Action<string> _report;
    private AccountingConfigurationWorkspaceDto? _configuration;
    private Guid? _ledgerBookId;
    private bool _saving;
    private bool _suspended;
    private long _revision;

    public AccountingChartAccountViewModel(
        IAccountingConfigurationService service,
        Func<string?> currentFund,
        Func<string> currentActor,
        Func<AccountingConfigurationWorkspaceDto, CancellationToken, Task> saved,
        Action<string> report)
    {
        _service = service;
        _currentFund = currentFund;
        _currentActor = currentActor;
        _saved = saved;
        _report = report;
        SaveChartAccountCommand = new AsyncRelayCommand(SaveChartAccountAsync, () => CanSaveChartAccount);
    }

    public IAsyncRelayCommand SaveChartAccountCommand { get; }

    private string _chartAccountSetupStatusText = "Chart account setup has not been saved.";

    private string _chartAccountNodeId = "assets-cash-operating";

    private string _chartAccountPath = "Assets:Cash:Operating";

    private string _chartAccountName = "Operating Cash";

    private string _chartAccountType = "Asset";
    private string _chartAccountCode = string.Empty;

    private string _chartAccountParentPath = "Assets:Cash";

    private string _chartAccountFinancialAccountId = string.Empty;

    private string _chartAccountEvidenceText = "wpf://accounting/configure/chart-account/setup";

    public string ChartAccountSetupStatusText
    {
        get => _chartAccountSetupStatusText;
        private set => SetProperty(ref _chartAccountSetupStatusText, value);
    }

    public string ChartAccountNodeId
    {
        get => _chartAccountNodeId;
        set
        {
            if (SetProperty(ref _chartAccountNodeId, value))
            {
                NotifyChartAccountSaveStateChanged();
                OnPropertyChanged(nameof(ChartAccountCode));
                OnPropertyChanged(nameof(IsChartAccountCodeReadOnly));
            }
        }
    }

    public string ChartAccountPath
    {
        get => _chartAccountPath;
        set
        {
            if (SetProperty(ref _chartAccountPath, value))
            {
                NotifyChartAccountSaveStateChanged();
            }
        }
    }

    public string ChartAccountName
    {
        get => _chartAccountName;
        set
        {
            if (SetProperty(ref _chartAccountName, value))
            {
                NotifyChartAccountSaveStateChanged();
            }
        }
    }

    public string ChartAccountType
    {
        get => _chartAccountType;
        set
        {
            if (SetProperty(ref _chartAccountType, value))
            {
                NotifyChartAccountSaveStateChanged();
            }
        }
    }

    public string ChartAccountCode
    {
        get => RetainedChartAccountCode ?? _chartAccountCode;
        set
        {
            if (!IsChartAccountCodeReadOnly)
                SetProperty(ref _chartAccountCode, value ?? string.Empty);
        }
    }

    public bool IsChartAccountCodeReadOnly => RetainedChartAccountCode is not null;

    private string? RetainedChartAccountCode => _configuration?.ChartOfAccounts
        .FirstOrDefault(node => string.Equals(node.NodeId, ChartAccountNodeId.Trim(), StringComparison.OrdinalIgnoreCase))?.AccountCode;

    public string ChartAccountParentPath
    {
        get => _chartAccountParentPath;
        set => SetProperty(ref _chartAccountParentPath, value);
    }

    public string ChartAccountFinancialAccountId
    {
        get => _chartAccountFinancialAccountId;
        set => SetProperty(ref _chartAccountFinancialAccountId, value);
    }

    public string ChartAccountEvidenceText
    {
        get => _chartAccountEvidenceText;
        set
        {
            if (SetProperty(ref _chartAccountEvidenceText, value))
            {
                NotifyChartAccountSaveStateChanged();
            }
        }
    }

    public bool CanSaveChartAccount =>
        !_saving && IsCurrent()
        && !string.IsNullOrWhiteSpace(ChartAccountNodeId)
        && !string.IsNullOrWhiteSpace(ChartAccountPath)
        && !string.IsNullOrWhiteSpace(ChartAccountName)
        && !string.IsNullOrWhiteSpace(ChartAccountType)
        && AccountingWorkbenchPresentation.ParseEvidenceLinks(ChartAccountEvidenceText).Count > 0;

    public void Suspend()
    {
        ++_revision;
        _suspended = true;
        SaveChartAccountCommand.Cancel();
        NotifyChartAccountSaveStateChanged();
    }

    public void SetWorkspace(AccountingConfigurationWorkspaceDto? workspace, Guid? ledgerBookId)
    {
        ++_revision;
        var changed = _configuration is not null && (workspace is null || _ledgerBookId != ledgerBookId ||
            !string.Equals(_configuration.TenantId, workspace.TenantId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_configuration.CompanyId, workspace.CompanyId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_configuration.FundProfileId, workspace.FundProfileId, StringComparison.OrdinalIgnoreCase));
        _configuration = workspace;
        _ledgerBookId = ledgerBookId;
        _suspended = false;
        if (changed)
        {
            SaveChartAccountCommand.Cancel();
            ChartAccountNodeId = ChartAccountName = ChartAccountType = ChartAccountPath = string.Empty;
            ChartAccountParentPath = ChartAccountFinancialAccountId = ChartAccountEvidenceText = string.Empty;
            _chartAccountCode = string.Empty;
            ChartAccountSetupStatusText = "Chart account setup has not been saved.";
        }

        RaisePropertyChanged(nameof(ChartAccountCode));
        RaisePropertyChanged(nameof(IsChartAccountCodeReadOnly));
        NotifyChartAccountSaveStateChanged();
    }

    private bool IsCurrent() => !_suspended && _configuration is not null &&
        !string.IsNullOrWhiteSpace(_configuration.FundProfileId) &&
        string.Equals(_currentFund(), _configuration.FundProfileId, StringComparison.OrdinalIgnoreCase);

    private static bool SameBoundScope(string? bound, string? returned)
        => string.IsNullOrWhiteSpace(bound) || string.Equals(bound, returned, StringComparison.OrdinalIgnoreCase);

    private void Report(string message)
    {
        ChartAccountSetupStatusText = message;
        _report(message);
    }

    private (string, string, string, string, string, string, string, string) DraftValues =>
        (ChartAccountNodeId, ChartAccountPath, ChartAccountName, ChartAccountType, ChartAccountCode,
            ChartAccountParentPath, ChartAccountFinancialAccountId, ChartAccountEvidenceText);

    public async Task SaveChartAccountAsync(CancellationToken ct = default)
    {
        if (_saving || ct.IsCancellationRequested)
            return;
        if (!IsCurrent())
        {
            Report("Select a fund-linked context before saving chart accounts.");
            return;
        }

        if (!CanSaveChartAccount)
        {
            Report("Node id, account path, account name, account type, and retained evidence are required before saving chart accounts.");
            return;
        }

        var revision = _revision;
        var actor = _currentActor();
        var workspace = _configuration!;
        var fund = workspace.FundProfileId;
        var submitted = DraftValues;
        var node = new ChartOfAccountsNodeDto(
            ChartAccountNodeId.Trim(), ChartAccountPath.Trim(), ChartAccountName.Trim(), ChartAccountType.Trim(),
            string.IsNullOrWhiteSpace(ChartAccountParentPath) ? null : ChartAccountParentPath.Trim(),
            FinancialAccountId: string.IsNullOrWhiteSpace(ChartAccountFinancialAccountId) ? null : ChartAccountFinancialAccountId.Trim())
        {
            AccountCode = string.IsNullOrWhiteSpace(ChartAccountCode) ? null : ChartAccountCode.Trim()
        };
        var request = new UpsertChartOfAccountsNodeRequest(
            fund, node, actor, CorrelationId: $"wpf-accounting-chart-account-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            EvidenceLinks: AccountingWorkbenchPresentation.ParseEvidenceLinks(ChartAccountEvidenceText),
            LedgerBookId: _ledgerBookId);
        bool Current() => revision == _revision && IsCurrent() && actor == _currentActor();

        _saving = true;
        NotifyChartAccountSaveStateChanged();
        try
        {
            var saved = await _service.UpsertChartNodeAsync(request, ct).ConfigureAwait(true);
            if (!Current() || ct.IsCancellationRequested)
                return;
            if (!string.Equals(saved.FundProfileId, fund, StringComparison.OrdinalIgnoreCase)
                || saved.LedgerBookId != _ledgerBookId
                || !SameBoundScope(workspace.TenantId, saved.TenantId)
                || !SameBoundScope(workspace.CompanyId, saved.CompanyId))
            {
                Report("Chart account response did not match the selected fund and book. Refresh before retrying.");
                return;
            }

            if (submitted == DraftValues)
                ApplyNextChartAccountDraft(saved);
            Report($"Chart account {node.Path} saved through shared Accounting Configure.");
            await _saved(saved, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (Current())
                Report("Chart account request cancelled. Refresh before retrying.");
        }
        catch (Exception)
        {
            if (Current())
                Report("Chart account setup failed. Check your permissions and refresh before retrying.");
        }
        finally
        {
            _saving = false;
            NotifyChartAccountSaveStateChanged();
        }
    }

    private void ApplyNextChartAccountDraft(AccountingConfigurationWorkspaceDto workspace)
    {
        var nextIndex = workspace.ChartOfAccounts.Count(node => !node.IsArchived) + 1;
        ChartAccountNodeId = $"wpf-chart-account-{nextIndex.ToString(CultureInfo.InvariantCulture)}";
        ChartAccountPath = $"Assets:Configured Account {nextIndex.ToString(CultureInfo.InvariantCulture)}";
        ChartAccountName = $"Configured Account {nextIndex.ToString(CultureInfo.InvariantCulture)}";
        ChartAccountType = "Asset";
        ChartAccountCode = string.Empty;
        ChartAccountParentPath = "Assets";
        ChartAccountFinancialAccountId = string.Empty;
        ChartAccountEvidenceText = $"wpf://accounting/configure/chart-account/{nextIndex.ToString(CultureInfo.InvariantCulture)}";
    }

    private void NotifyChartAccountSaveStateChanged()
    {
        RaisePropertyChanged(nameof(CanSaveChartAccount));
        SaveChartAccountCommand.NotifyCanExecuteChanged();
    }
}
