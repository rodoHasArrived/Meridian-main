using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.ProviderSdk;
using Meridian.Ui.Services;
using Meridian.Ui.Shared.Services;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.Workstation.Models;
using Microsoft.Extensions.Logging;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// ViewModel for the fund accounts workbench and account-level provider panels.
/// </summary>
public sealed partial class FundAccountsViewModel : BindableBase
{
    private readonly IFundAccountService _service;
    private readonly IFundProfileCatalog _fundProfileCatalog;
    private readonly ProviderManagementService _providerManagementService;
    private readonly BrokeragePortfolioSyncService? _brokerageSync;
    private readonly ILogger<FundAccountsViewModel> _logger;

    private readonly DesktopAuthenticationSession? _authenticationSession;

    private string ResolveActor() =>
        _authenticationSession?.CurrentActor is { Length: > 0 } actor ? actor : "desktop-user";

    public FundAccountsViewModel(
        IFundAccountService service,
        IFundProfileCatalog fundProfileCatalog,
        ProviderManagementService providerManagementService,
        ILogger<FundAccountsViewModel> logger,
        BrokeragePortfolioSyncService? brokerageSync = null,
        DesktopAuthenticationSession? authenticationSession = null)
    {
        _service = service;
        _fundProfileCatalog = fundProfileCatalog;
        _providerManagementService = providerManagementService;
        _brokerageSync = brokerageSync;
        _logger = logger;
        _authenticationSession = authenticationSession;

        AccountQueueTable = new WorkstationTableModel<AccountSummaryDto>(
            Accounts,
            [
                new("Account", nameof(AccountSummaryDto.DisplayName), 220),
                new("Type", nameof(AccountSummaryDto.AccountType), 110),
                new("Currency", nameof(AccountSummaryDto.BaseCurrency), 90),
                new("Institution", nameof(AccountSummaryDto.Institution), 170),
                new("Active", nameof(AccountSummaryDto.IsActive), 70),
                new("Effective", nameof(AccountSummaryDto.EffectiveFrom), 130, "{0:MMM dd yyyy}")
            ],
            "Fund accounts",
            "No accounts loaded",
            "Select a fund profile or ingest account records before reconciliation review.");

        LoadFundAccountsCommand = new AsyncRelayCommand(LoadFundAccountsAsync);
        CreateAccountCommand = new AsyncRelayCommand(CreateAccountAsync);
        UpdateDetailsCommand = new AsyncRelayCommand(UpdateDetailsAsync, CanUpdateDetails);
        RecordSnapshotCommand = new AsyncRelayCommand(RecordSnapshotAsync, CanRecordSnapshot);
        ReconcileCommand = new AsyncRelayCommand(ReconcileAsync, CanReconcile);
        RefreshProviderRoutingCommand = new AsyncRelayCommand(RefreshProviderRoutingAsync, CanRefreshProviderRouting);
        InspectSelectedAccountCommand = new AsyncRelayCommand(InspectSelectedAccountAsync, CanInspectSelectedAccount);
    }

    private Guid? _selectedFundId;
    public Guid? SelectedFundId
    {
        get => _selectedFundId;
        set
        {
            if (SetProperty(ref _selectedFundId, value))
            {
                LoadFundAccountsCommand.NotifyCanExecuteChanged();
                RaiseAccountBriefingProperties();
            }
        }
    }

    private string? _selectedFundProfileId;
    public string? SelectedFundProfileId
    {
        get => _selectedFundProfileId;
        private set
        {
            if (SetProperty(ref _selectedFundProfileId, value))
            {
                RaisePropertyChanged(nameof(FundContextLabel));
                RaiseAccountBriefingProperties();
            }
        }
    }

    public string FundContextLabel
    {
        get
        {
            var profile = _fundProfileCatalog.CurrentFundProfile;
            if (profile is null)
                return "Select a fund profile to load accounts and provider routing.";

            return $"{profile.DisplayName} • {profile.BaseCurrency} • workspace {profile.DefaultWorkspaceId}";
        }
    }

    public string AccountBriefingTitle
    {
        get
        {
            if (SelectedFundId is null && string.IsNullOrWhiteSpace(SelectedFundProfileId))
                return "Fund context required";

            if (TotalAccountCount == 0)
                return "Account queue is empty";

            if (SelectedAccount is null)
                return "Select an account to inspect";

            if (IsProviderRoutingBusy)
                return "Refreshing provider routing";

            if (RoutePreviews.Count == 0 && ProviderBindings.Count == 0)
                return "Routing evidence missing";

            if (BlockedRoutePreviewCount > 0)
                return "Provider routing blocked";

            if (HasBrokerageSyncGap)
                return BuildBrokerageSyncGapTitle();

            if (HasSharedDataAccessGap(SelectedAccount))
                return "Shared data access incomplete";

            return "Account ready for reconciliation";
        }
    }

    public string AccountBriefingDetail
    {
        get
        {
            if (SelectedFundId is null && string.IsNullOrWhiteSpace(SelectedFundProfileId))
                return "Load a fund profile before account queues and provider routing can be evaluated.";

            if (TotalAccountCount == 0)
                return "No accounts are loaded for the active fund profile; create or ingest accounts before reconciling accounting evidence.";

            if (SelectedAccount is null)
                return "Pick an account from an accounting lane to review balances, shared-data access, and route previews.";

            if (IsProviderRoutingBusy)
                return $"Refreshing provider route previews for {SelectedAccount.DisplayName}.";

            if (RoutePreviews.Count == 0 && ProviderBindings.Count == 0)
                return "Refresh routing to load provider bindings and capability previews for the selected account.";

            if (BlockedRoutePreviewCount > 0)
                return $"{BlockedRoutePreviewCount} of {RoutePreviews.Count} capability route preview(s) are blocked for {SelectedAccount.DisplayName}; review reasons and fallback coverage.";

            if (HasBrokerageSyncGap)
                return BuildBrokerageSyncGapDetail(SelectedAccount);

            if (HasSharedDataAccessGap(SelectedAccount))
                return $"{SelectedAccount.DisplayName} has a shared-data access gap: {BuildSharedDataAccessGapSummary(SelectedAccount)}.";

            return $"{SelectedAccount.DisplayName} has {RoutePreviews.Count} route preview(s), {ProviderBindings.Count} scoped binding(s), and shared-data posture ready for reconciliation.";
        }
    }

    public string AccountBriefingActionText
    {
        get
        {
            if (SelectedFundId is null && string.IsNullOrWhiteSpace(SelectedFundProfileId))
                return "Select Fund Profile";

            if (TotalAccountCount == 0)
                return "Create Account";

            if (SelectedAccount is null)
                return "Select Account";

            if (IsProviderRoutingBusy)
                return "Wait For Routing";

            if (RoutePreviews.Count == 0 && ProviderBindings.Count == 0)
                return "Refresh Routing";

            if (BlockedRoutePreviewCount > 0)
                return "Review Route Preview";

            if (HasBrokerageSyncGap)
                return BuildBrokerageSyncGapActionText();

            if (HasSharedDataAccessGap(SelectedAccount))
                return "Review Shared Data";

            return "Record Snapshot";
        }
    }

    public ObservableCollection<AccountSummaryDto> CustodianAccounts { get; } = [];
    public ObservableCollection<AccountSummaryDto> BankAccounts { get; } = [];
    public ObservableCollection<AccountSummaryDto> BrokerageAccounts { get; } = [];
    public ObservableCollection<AccountSummaryDto> OtherAccounts { get; } = [];
    public ObservableCollection<AccountSummaryDto> Accounts { get; } = [];
    public ObservableCollection<AccountBalanceSnapshotDto> BalanceHistory { get; } = [];
    public ObservableCollection<FundAccountProviderBindingItem> ProviderBindings { get; } = [];
    public ObservableCollection<FundAccountRoutePreviewItem> RoutePreviews { get; } = [];

    public WorkstationTableModel<AccountSummaryDto> AccountQueueTable { get; }

    private InspectorPanelModel _selectedAccountInspector = BuildSelectedAccountInspector(null);
    public InspectorPanelModel SelectedAccountInspector
    {
        get => _selectedAccountInspector;
        private set => SetProperty(ref _selectedAccountInspector, value);
    }

    private int TotalAccountCount => BrokerageAccounts.Count + CustodianAccounts.Count + BankAccounts.Count + OtherAccounts.Count;

    private int BlockedRoutePreviewCount
        => RoutePreviews.Count(preview => string.Equals(preview.StatusLabel, "Blocked", StringComparison.OrdinalIgnoreCase));

    public DecisionStudyPanelViewModel? StudyPanel { get; private set; }

    private AccountSummaryDto? _selectedAccount;
    public AccountSummaryDto? SelectedAccount
    {
        get => _selectedAccount;
        set
        {
            if (SetProperty(ref _selectedAccount, value))
            {
                StudyPanel?.Reset();
                StudyPanel = value is null ? null : new DecisionStudyPanelViewModel(value.AccountId, ApiClientService.Instance);
                RaisePropertyChanged(nameof(StudyPanel));
                UpdateDetailsCommand.NotifyCanExecuteChanged();
                RecordSnapshotCommand.NotifyCanExecuteChanged();
                ReconcileCommand.NotifyCanExecuteChanged();
                RefreshProviderRoutingCommand.NotifyCanExecuteChanged();
                InspectSelectedAccountCommand.NotifyCanExecuteChanged();
                SelectedAccountInspector = BuildSelectedAccountInspector(value);
                RaisePropertyChanged(nameof(SelectedAccountSummary));
                RaiseSelectedAccountInspectorProperties();
                RaiseAccountBriefingProperties();
            }
        }
    }

    public string SelectedAccountSummary
        => SelectedAccount is null
            ? "Select an account to inspect balances, reconciliation, and provider routing."
            : $"{SelectedAccount.DisplayName} • {SelectedAccount.AccountType} • {SelectedAccount.BaseCurrency} • {SelectedAccount.Institution ?? "Institution not set"}";

    public string AccountQueueStatusText
        => $"{TotalAccountCount} account(s) across {BrokerageAccounts.Count} brokerage, {CustodianAccounts.Count} custody, {BankAccounts.Count} bank, and {OtherAccounts.Count} other accounting lanes.";

    public string TotalAccountCountText
        => TotalAccountCount.ToString();

    public string CustodyAndBankCountText
        => (CustodianAccounts.Count + BankAccounts.Count).ToString();

    public string BrokerageAccountCountText
        => BrokerageAccounts.Count.ToString();

    public string OtherAccountCountText
        => OtherAccounts.Count.ToString();

    public string SelectedAccountLifecycleText
        => SelectedAccount is null
            ? "Select an account to review lifecycle status."
            : $"{(SelectedAccount.IsActive ? "Active" : "Inactive")} • effective {SelectedAccount.EffectiveFrom:MMM dd yyyy}" +
              $"{(SelectedAccount.EffectiveTo is null ? string.Empty : $" through {SelectedAccount.EffectiveTo.Value:MMM dd yyyy}")}";

    public string SelectedAccountScopeText
        => SelectedAccount is null
            ? "No accounting scope selected."
            : BuildSelectedAccountScopeText(SelectedAccount);

    public string SelectedAccountWorkflowLinkText
        => SelectedAccount is null
            ? "No workflow link available."
            : BuildSelectedAccountWorkflowLinkText(SelectedAccount);

    public string SelectedAccountRoutingReadinessText
        => SelectedAccount is null
            ? "Select an account to inspect routing readiness."
            : RoutePreviews.Count == 0
                ? "No route previews loaded for the selected account."
                : $"{RoutePreviews.Count} route preview(s) loaded, {RoutePreviews.Count(preview => string.Equals(preview.StatusLabel, "Blocked", StringComparison.OrdinalIgnoreCase))} blocked, {ProviderBindings.Count} scoped binding(s) matched.";

    public string SelectedAccountSecurityMasterText
        => SelectedAccount?.SharedDataAccess is { SecurityMaster: var securityMaster }
            ? securityMaster.IsAvailable
                ? $"Security Master ready • {securityMaster.AvailabilityDescription}"
                : $"Security Master unavailable • {securityMaster.AvailabilityDescription}"
            : "Security Master posture is not available for this account.";

    public string SelectedAccountHistoricalPriceText
        => SelectedAccount?.SharedDataAccess is { HistoricalPrices: var historicalPrices }
            ? historicalPrices.IsAvailable
                ? $"Historical prices ready • {historicalPrices.AvailabilityDescription}"
                : $"Historical prices unavailable • {historicalPrices.AvailabilityDescription}"
            : "Historical price posture is not available for this account.";

    public string SelectedAccountBackfillText
        => SelectedAccount?.SharedDataAccess is { Backfill: var backfill }
            ? backfill.IsAvailable
                ? $"Backfill available • {backfill.ProviderCount} provider(s) • {backfill.LastProvider ?? "no recent provider"}"
                : "Backfill is not available for this account scope."
            : "Backfill posture is not available for this account.";

    public string BalanceHistorySummaryText
        => SelectedAccount is null
            ? "Select an account to inspect recent balance snapshots."
            : BalanceHistory.Count == 0
                ? "No recent balance snapshots are loaded for the selected account."
                : $"Latest snapshot {BalanceHistory[0].AsOfDate:MMM dd yyyy} from {BalanceHistory[0].Source} with cash {BalanceHistory[0].CashBalance:C0}.";

    public string BalanceEvidenceStatusText
        => SelectedAccount is null
            ? "No account selected"
            : BalanceHistory.Count == 0
                ? "Snapshot required"
                : "Evidence loaded";

    public string BalanceEvidenceDetailText
    {
        get
        {
            if (SelectedAccount is null)
                return "Choose an account before reviewing balance evidence and settlement posture.";

            if (BalanceHistory.Count == 0)
                return $"No balance snapshots are loaded for {SelectedAccount.DisplayName}; record or ingest a snapshot before reconciliation sign-off.";

            var latest = BalanceHistory[0];
            return $"{BalanceHistory.Count} snapshot(s) retained for {SelectedAccount.DisplayName}; latest {latest.AsOfDate:MMM dd yyyy} {latest.Currency} from {latest.Source} with pending settlement {FormatOptionalCurrency(latest.PendingSettlement)}.";
        }
    }

    public string BalanceEvidenceActionText
        => SelectedAccount is null
            ? "Select Account"
            : BalanceHistory.Count == 0
                ? "Record Snapshot"
                : "Review Snapshot";

    private AccountReconciliationRunDto? _lastReconciliationRun;
    public AccountReconciliationRunDto? LastReconciliationRun
    {
        get => _lastReconciliationRun;
        private set => SetProperty(ref _lastReconciliationRun, value);
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    private string? _statusMessage;
    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    private bool _isProviderRoutingBusy;
    public bool IsProviderRoutingBusy
    {
        get => _isProviderRoutingBusy;
        private set
        {
            if (SetProperty(ref _isProviderRoutingBusy, value))
                RaiseAccountBriefingProperties();
        }
    }

    private string? _providerRoutingStatus;
    public string? ProviderRoutingStatus
    {
        get => _providerRoutingStatus;
        private set
        {
            if (SetProperty(ref _providerRoutingStatus, value))
            {
                RaisePropertyChanged(nameof(SelectedAccountRoutingReadinessText));
                RaiseAccountBriefingProperties();
            }
        }
    }

    private WorkstationBrokerageSyncStatusDto? _selectedAccountSyncStatus;

    /// <summary>
    /// Most recent brokerage sync posture for the currently selected account.
    /// Null when the selected account is not a brokerage account or the sync service is unavailable.
    /// </summary>
    public WorkstationBrokerageSyncStatusDto? SelectedAccountSyncStatus
    {
        get => _selectedAccountSyncStatus;
        private set
        {
            if (SetProperty(ref _selectedAccountSyncStatus, value))
            {
                RaisePropertyChanged(nameof(BrokerageSyncStatusText));
                RaiseAccountBriefingProperties();
            }
        }
    }

    /// <summary>
    /// Human-readable description of the brokerage sync health for the selected account.
    /// </summary>
    public string BrokerageSyncStatusText
        => _selectedAccountSyncStatus switch
        {
            null => "Brokerage sync status is not available for the selected account.",
            { IsLinked: false } => "Account is not linked to a brokerage provider; set up a sync link before reconciliation.",
            { Health: WorkstationBrokerageSyncHealth.Healthy } s
                => $"Brokerage sync is current • {s.PositionCount} position(s), {s.OpenOrderCount} open order(s), {s.FillCount} fill(s).",
            { Health: WorkstationBrokerageSyncHealth.Stale } s
                => $"Brokerage sync is stale (last synced {FormatSyncAge(s.LastSuccessfulSyncAt)}); run a fresh sync before reconciliation.",
            { Health: WorkstationBrokerageSyncHealth.Degraded } s
                => $"Brokerage sync is degraded • {s.SecurityMissingCount} security reference(s) missing; review warnings before reconciliation.",
            { Health: WorkstationBrokerageSyncHealth.Failed } s
                => $"Brokerage sync failed: {s.LastError ?? "unknown error"}; resolve the connection issue and re-run.",
            _ => "Brokerage sync posture is unlinked; connect a provider account before reconciliation."
        };

    private bool HasBrokerageSyncGap
        => _selectedAccountSyncStatus is { IsLinked: false }
        || _selectedAccountSyncStatus is { Health: WorkstationBrokerageSyncHealth.Failed }
        || _selectedAccountSyncStatus is { Health: WorkstationBrokerageSyncHealth.Unlinked }
        || _selectedAccountSyncStatus is { Health: WorkstationBrokerageSyncHealth.Stale };

    /// <summary>
    /// Applies a pre-fetched brokerage sync status for the selected account.
    /// Exposed as public so callers (and tests) can push a status without triggering async I/O.
    /// </summary>
    public void ApplyBrokerageSyncStatus(WorkstationBrokerageSyncStatusDto? status)
        => SelectedAccountSyncStatus = status;

    public IAsyncRelayCommand LoadFundAccountsCommand { get; }
    public IAsyncRelayCommand CreateAccountCommand { get; }
    public IAsyncRelayCommand UpdateDetailsCommand { get; }
    public IAsyncRelayCommand RecordSnapshotCommand { get; }
    public IAsyncRelayCommand ReconcileCommand { get; }
    public IAsyncRelayCommand RefreshProviderRoutingCommand { get; }
    public IAsyncRelayCommand InspectSelectedAccountCommand { get; }

    public async Task LoadFundAccountsAsync()
    {
        await _fundProfileCatalog.LoadAsync();
        SelectedFundProfileId = _fundProfileCatalog.CurrentFundProfile?.FundProfileId ?? _fundProfileCatalog.LastSelectedFundProfileId;

        if (SelectedFundId is null && !string.IsNullOrWhiteSpace(SelectedFundProfileId))
            SelectedFundId = FundProfileKeyTranslator.ToFundId(SelectedFundProfileId);

        if (SelectedFundId is null)
        {
            StatusMessage = "Select a fund profile first.";
            return;
        }

        IsBusy = true;
        StatusMessage = null;
        try
        {
            var dto = await _service.GetFundAccountsAsync(SelectedFundId.Value);

            ReplaceCollection(CustodianAccounts, dto.CustodianAccounts);
            ReplaceCollection(BankAccounts, dto.BankAccounts);
            ReplaceCollection(BrokerageAccounts, dto.BrokerageAccounts);
            ReplaceCollection(OtherAccounts, dto.OtherAccounts);
            ReplaceCollection(
                Accounts,
                dto.BrokerageAccounts
                    .Concat(dto.CustodianAccounts)
                    .Concat(dto.BankAccounts)
                    .Concat(dto.OtherAccounts));

            SelectedAccount ??= BrokerageAccounts.FirstOrDefault()
                ?? CustodianAccounts.FirstOrDefault()
                ?? BankAccounts.FirstOrDefault()
                ?? OtherAccounts.FirstOrDefault();

            if (SelectedAccount is not null)
            {
                await InspectSelectedAccountAsync();
            }

            RaisePropertyChanged(nameof(AccountQueueStatusText));
            RaisePropertyChanged(nameof(TotalAccountCountText));
            RaisePropertyChanged(nameof(CustodyAndBankCountText));
            RaisePropertyChanged(nameof(BrokerageAccountCountText));
            RaisePropertyChanged(nameof(OtherAccountCountText));
            RaiseAccountBriefingProperties();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load fund accounts for fund {FundId}", SelectedFundId);
            StatusMessage = $"Error loading accounts: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private Task CreateAccountAsync()
    {
        StatusMessage = "Open account creation dialog.";
        return Task.CompletedTask;
    }

    private bool CanUpdateDetails() => SelectedAccount is not null;

    private Task UpdateDetailsAsync()
    {
        StatusMessage = "Open account details editor.";
        return Task.CompletedTask;
    }

    private bool CanRecordSnapshot() => SelectedAccount is not null;

    private async Task RecordSnapshotAsync()
        => await LoadBalanceHistoryAsync();

    private async Task LoadBalanceHistoryAsync()
    {
        if (SelectedAccount is null)
            return;

        IsBusy = true;
        StatusMessage = null;
        try
        {
            var history = await _service.GetBalanceHistoryAsync(SelectedAccount.AccountId);
            ReplaceCollection(BalanceHistory, history);
            RaiseBalanceEvidenceProperties();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load balance history for account {AccountId}", SelectedAccount.AccountId);
            StatusMessage = $"Error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanReconcile() => SelectedAccount is not null;

    private async Task ReconcileAsync()
    {
        if (SelectedAccount is null)
            return;

        IsBusy = true;
        StatusMessage = null;
        try
        {
            var request = new ReconcileAccountRequest(
                SelectedAccount.AccountId,
                AsOfDate: DateOnly.FromDateTime(DateTime.Today),
                RequestedBy: ResolveActor());

            LastReconciliationRun = await _service.ReconcileAccountAsync(request);
            StatusMessage = $"Reconciliation complete: {LastReconciliationRun.Status} ({LastReconciliationRun.TotalMatched}/{LastReconciliationRun.TotalChecks} checks matched)";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Reconciliation failed for account {AccountId}", SelectedAccount.AccountId);
            StatusMessage = $"Reconciliation error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanRefreshProviderRouting() => SelectedAccount is not null;

    private bool CanInspectSelectedAccount() => SelectedAccount is not null;

    public async Task InspectSelectedAccountAsync()
    {
        if (SelectedAccount is null)
        {
            ProviderBindings.Clear();
            RoutePreviews.Clear();
            BalanceHistory.Clear();
            SelectedAccountSyncStatus = null;
            ProviderRoutingStatus = "Select an account to inspect provider routing.";
            RaiseBalanceEvidenceProperties();
            RaiseAccountBriefingProperties();
            return;
        }

        await LoadBalanceHistoryAsync();
        await RefreshProviderRoutingAsync();

        if (SelectedAccount.AccountType == AccountTypeDto.Brokerage)
            await RefreshBrokerageSyncStatusAsync();
    }

    public async Task RefreshProviderRoutingAsync()
    {
        ProviderBindings.Clear();
        RoutePreviews.Clear();

        if (SelectedAccount is null)
        {
            ProviderRoutingStatus = "Select an account to inspect provider routing.";
            return;
        }

        IsProviderRoutingBusy = true;
        ProviderRoutingStatus = null;

        try
        {
            var connectionsTask = _providerManagementService.GetProviderConnectionsAsync();
            var bindingsTask = _providerManagementService.GetProviderBindingsAsync();
            var trustTask = _providerManagementService.GetProviderTrustSnapshotsAsync();

            await Task.WhenAll(connectionsTask, bindingsTask, trustTask);

            var connectionsResponse = await connectionsTask;
            var bindingsResponse = await bindingsTask;
            var trustResponse = await trustTask;

            if (!connectionsResponse.Success || !bindingsResponse.Success || !trustResponse.Success)
            {
                ProviderRoutingStatus = connectionsResponse.Error
                    ?? bindingsResponse.Error
                    ?? trustResponse.Error
                    ?? "Provider routing data is unavailable.";
                return;
            }

            var previewTasks = GetRelevantCapabilities(SelectedAccount.AccountType)
                .Select(capability => _providerManagementService.PreviewRouteAsync(new RoutePreviewRequest(
                    Capability: capability,
                    Workspace: _fundProfileCatalog.CurrentFundProfile?.DefaultWorkspaceId,
                    FundProfileId: SelectedFundProfileId,
                    EntityId: SelectedAccount.EntityId,
                    SleeveId: SelectedAccount.SleeveId,
                    VehicleId: SelectedAccount.VehicleId,
                    AccountId: SelectedAccount.AccountId,
                    RequireProductionReady: capability == ProviderCapabilityKind.OrderExecution.ToString())))
                .ToArray();

            var previewResponses = await Task.WhenAll(previewTasks);

            ApplyProviderInsights(
                SelectedAccount,
                connectionsResponse.Connections,
                bindingsResponse.Bindings,
                trustResponse.Snapshots,
                _fundProfileCatalog.CurrentFundProfile?.DefaultWorkspaceId,
                SelectedFundProfileId,
                previewResponses
                    .Where(response => response.Success && response.Preview is not null)
                    .Select(response => response.Preview!)
                    .ToArray());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load provider routing for account {AccountId}", SelectedAccount.AccountId);
            ProviderRoutingStatus = $"Provider routing error: {ex.Message}";
        }
        finally
        {
            IsProviderRoutingBusy = false;
        }
    }

    private async Task RefreshBrokerageSyncStatusAsync()
    {
        if (_brokerageSync is null || SelectedAccount is null)
        {
            SelectedAccountSyncStatus = null;
            return;
        }

        try
        {
            var status = await _brokerageSync.GetStatusAsync(SelectedAccount.AccountId).ConfigureAwait(false);
            SelectedAccountSyncStatus = status;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not retrieve brokerage sync status for account {AccountId}", SelectedAccount.AccountId);
            SelectedAccountSyncStatus = null;
        }
    }

    public void ApplyProviderInsights(
        AccountSummaryDto account,
        IReadOnlyList<ProviderConnectionDto> connections,
        IReadOnlyList<ProviderBindingDto> bindings,
        IReadOnlyList<ProviderTrustSnapshotDto> trustSnapshots,
        string? workspaceId,
        string? fundProfileId,
        IReadOnlyList<RoutePreviewResponse> previews)
    {
        ProviderBindings.Clear();
        RoutePreviews.Clear();

        var connectionById = connections.ToDictionary(connection => connection.ConnectionId, StringComparer.OrdinalIgnoreCase);
        var trustByConnectionId = trustSnapshots.ToDictionary(snapshot => snapshot.ConnectionId, StringComparer.OrdinalIgnoreCase);

        foreach (var binding in bindings
            .Where(binding => ScopeMatches(binding.Target, account, workspaceId, fundProfileId))
            .OrderBy(binding => binding.Priority)
            .ThenBy(binding => binding.Capability, StringComparer.OrdinalIgnoreCase))
        {
            connectionById.TryGetValue(binding.ConnectionId, out var connection);
            trustByConnectionId.TryGetValue(binding.ConnectionId, out var trust);

            ProviderBindings.Add(new FundAccountProviderBindingItem(
                Capability: binding.Capability,
                ConnectionLabel: connection?.DisplayName ?? binding.ConnectionId,
                ConnectionType: connection?.ConnectionType ?? "Unknown",
                ScopeLabel: DescribeScope(binding.Target),
                SafetyMode: binding.SafetyModeOverride ?? "Inherited",
                TrustLabel: trust is null ? "Trust unavailable" : $"{trust.Score:F0}/100 • {trust.HealthStatus}",
                StatusLabel: connection is null
                    ? "Connection missing"
                    : connection.ProductionReady
                        ? "Production ready"
                        : "Draft / not certified"));
        }

        foreach (var preview in previews.OrderBy(preview => preview.Capability, StringComparer.OrdinalIgnoreCase))
        {
            var selectedLabel = preview.SelectedConnectionId is not null && connectionById.TryGetValue(preview.SelectedConnectionId, out var connection)
                ? connection.DisplayName
                : preview.SelectedConnectionId ?? "No route";
            // One connection can reach several accounts, so a binding for one of them names it.
            if (preview.SelectedExternalAccountId is { } routedAccount)
                selectedLabel += $" · account {routedAccount}";

            RoutePreviews.Add(new FundAccountRoutePreviewItem(
                Capability: preview.Capability,
                SelectedConnectionLabel: selectedLabel,
                SafetyMode: preview.SafetyMode,
                StatusLabel: preview.IsRoutable ? "Routable" : "Blocked",
                ReasonSummary: preview.ReasonCodes.FirstOrDefault() ?? preview.PolicyGate ?? "No route explanation available.",
                FallbackSummary: preview.FallbackConnectionIds.Length == 0
                    ? "No fallback"
                    : string.Join(", ", preview.FallbackConnectionIds)));
        }

        ProviderRoutingStatus = ProviderBindings.Count == 0 && RoutePreviews.Count == 0
            ? "No scoped provider bindings matched this account."
            : $"Loaded {ProviderBindings.Count} binding(s) and {RoutePreviews.Count} route preview(s).";
        RaiseAccountBriefingProperties();
    }

    private void RaiseSelectedAccountInspectorProperties()
    {
        RaisePropertyChanged(nameof(SelectedAccountLifecycleText));
        RaisePropertyChanged(nameof(SelectedAccountScopeText));
        RaisePropertyChanged(nameof(SelectedAccountWorkflowLinkText));
        RaisePropertyChanged(nameof(SelectedAccountRoutingReadinessText));
        RaisePropertyChanged(nameof(SelectedAccountSecurityMasterText));
        RaisePropertyChanged(nameof(SelectedAccountHistoricalPriceText));
        RaisePropertyChanged(nameof(SelectedAccountBackfillText));
        RaisePropertyChanged(nameof(BrokerageSyncStatusText));
        RaiseBalanceEvidenceProperties();
    }

    internal static InspectorPanelModel BuildSelectedAccountInspector(AccountSummaryDto? selected)
    {
        if (selected is null)
        {
            return new InspectorPanelModel
            {
                Title = "No account selected",
                Subtitle = "Fund account inspector",
                Detail = "Select an account row to inspect lifecycle, accounting scope, workflow links, and shared-data access before refreshing route evidence."
            };
        }

        return new InspectorPanelModel
        {
            Title = selected.DisplayName,
            Subtitle = $"{selected.AccountType} account",
            Detail = "Review fund account scope, lifecycle, institution, and linked workflow references before routing reconciliation or balance evidence work.",
            Badge = new WorkstationBadgeModel(
                "State",
                selected.IsActive ? "Active" : "Inactive",
                "\uE8D4",
                selected.IsActive ? WorkspaceTone.Success : WorkspaceTone.Warning),
            Facts =
            [
                new("Code", selected.AccountCode),
                new("Currency", selected.BaseCurrency),
                new("Institution", selected.Institution ?? "Not set"),
                new("Effective from", selected.EffectiveFrom.ToString("MMM dd yyyy")),
                new("Accounting scope", BuildSelectedAccountScopeText(selected)),
                new("Workflow links", BuildSelectedAccountWorkflowLinkText(selected))
            ]
        };
    }

    private void RaiseBalanceEvidenceProperties()
    {
        RaisePropertyChanged(nameof(BalanceHistorySummaryText));
        RaisePropertyChanged(nameof(BalanceEvidenceStatusText));
        RaisePropertyChanged(nameof(BalanceEvidenceDetailText));
        RaisePropertyChanged(nameof(BalanceEvidenceActionText));
    }

    private void RaiseAccountBriefingProperties()
    {
        RaisePropertyChanged(nameof(AccountBriefingTitle));
        RaisePropertyChanged(nameof(AccountBriefingDetail));
        RaisePropertyChanged(nameof(AccountBriefingActionText));
    }

    private string BuildBrokerageSyncGapTitle()
        => _selectedAccountSyncStatus switch
        {
            { IsLinked: false } or { Health: WorkstationBrokerageSyncHealth.Unlinked }
                => "Brokerage sync not linked",
            { Health: WorkstationBrokerageSyncHealth.Failed }
                => "Brokerage sync failed",
            { Health: WorkstationBrokerageSyncHealth.Stale }
                => "Brokerage sync is stale",
            _ => "Brokerage sync needs attention"
        };

    private string BuildBrokerageSyncGapDetail(AccountSummaryDto account)
        => _selectedAccountSyncStatus switch
        {
            { IsLinked: false } or { Health: WorkstationBrokerageSyncHealth.Unlinked }
                => $"{account.DisplayName} is not linked to a brokerage provider; open the account portfolio page and connect a provider before reconciliation.",
            { Health: WorkstationBrokerageSyncHealth.Failed } s
                => $"Brokerage sync for {account.DisplayName} failed: {s.LastError ?? "unknown error"}. Open the account portfolio page to resolve the connection and re-run.",
            { Health: WorkstationBrokerageSyncHealth.Stale } s
                => $"Brokerage sync for {account.DisplayName} is stale (last succeeded {FormatSyncAge(s.LastSuccessfulSyncAt)}). Open the account portfolio page and run a fresh sync.",
            _ => $"Brokerage sync for {account.DisplayName} needs attention; open the account portfolio page to review and fix."
        };

    private static string BuildBrokerageSyncGapActionText()
        => "Open Account Portfolio";

    private static string FormatSyncAge(DateTimeOffset? lastSuccessfulSyncAt)
    {
        if (lastSuccessfulSyncAt is null)
            return "never";

        var elapsed = DateTimeOffset.UtcNow - lastSuccessfulSyncAt.Value;
        if (elapsed.TotalMinutes < 60)
            return $"{(int)elapsed.TotalMinutes}m ago";
        if (elapsed.TotalHours < 24)
            return $"{(int)elapsed.TotalHours}h ago";
        return $"{(int)elapsed.TotalDays}d ago";
    }

    private static bool HasSharedDataAccessGap(AccountSummaryDto account)
    {
        if (account.SharedDataAccess is not { } access)
            return true;

        return !access.SecurityMaster.IsAvailable ||
               !access.HistoricalPrices.IsAvailable ||
               !access.Backfill.IsAvailable;
    }

    private static string BuildSharedDataAccessGapSummary(AccountSummaryDto account)
    {
        if (account.SharedDataAccess is not { } access)
            return "shared-data posture missing";

        var gaps = new List<string>();
        if (!access.SecurityMaster.IsAvailable)
            gaps.Add("Security Master");
        if (!access.HistoricalPrices.IsAvailable)
            gaps.Add("historical prices");
        if (!access.Backfill.IsAvailable)
            gaps.Add("backfill");

        return gaps.Count == 0 ? "no shared-data gap detected" : string.Join(", ", gaps);
    }

    private static string FormatOptionalCurrency(decimal? value)
        => value.HasValue ? value.Value.ToString("C0") : "not reported";

    private static string BuildSelectedAccountScopeText(AccountSummaryDto account)
    {
        var segments = new List<string> { account.AccountType.ToString(), account.BaseCurrency };

        if (account.EntityId.HasValue)
            segments.Add($"Entity {account.EntityId.Value.ToString("N")[..8]}");

        if (account.SleeveId.HasValue)
            segments.Add($"Sleeve {account.SleeveId.Value.ToString("N")[..8]}");

        if (account.VehicleId.HasValue)
            segments.Add($"Vehicle {account.VehicleId.Value.ToString("N")[..8]}");

        if (account.FundId.HasValue)
            segments.Add($"Fund {account.FundId.Value.ToString("N")[..8]}");

        return string.Join(" • ", segments);
    }

    private static string BuildSelectedAccountWorkflowLinkText(AccountSummaryDto account)
    {
        var links = new List<string>();

        if (!string.IsNullOrWhiteSpace(account.PortfolioId))
            links.Add($"Portfolio {account.PortfolioId}");

        if (!string.IsNullOrWhiteSpace(account.LedgerReference))
            links.Add($"Ledger {account.LedgerReference}");

        if (!string.IsNullOrWhiteSpace(account.StrategyId))
            links.Add($"Strategy {account.StrategyId}");

        if (!string.IsNullOrWhiteSpace(account.RunId))
            links.Add($"Run {account.RunId}");

        return links.Count == 0
            ? "No linked portfolio, ledger, strategy, or run has been assigned yet."
            : string.Join(" • ", links);
    }

    private static bool ScopeMatches(
        ProviderRouteScopeDto? scope,
        AccountSummaryDto account,
        string? workspaceId,
        string? fundProfileId)
    {
        if (scope is null)
            return true;

        if (!string.IsNullOrWhiteSpace(scope.Workspace) &&
            !string.Equals(scope.Workspace, workspaceId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(scope.FundProfileId) &&
            !string.Equals(scope.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (scope.AccountId.HasValue && scope.AccountId != account.AccountId)
            return false;

        if (scope.EntityId.HasValue && scope.EntityId != account.EntityId)
            return false;

        if (scope.SleeveId.HasValue && scope.SleeveId != account.SleeveId)
            return false;

        if (scope.VehicleId.HasValue && scope.VehicleId != account.VehicleId)
            return false;

        return true;
    }

    private static string DescribeScope(ProviderRouteScopeDto? scope)
    {
        if (scope is null)
            return "Global";

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(scope.Workspace))
            parts.Add(scope.Workspace);
        if (!string.IsNullOrWhiteSpace(scope.FundProfileId))
            parts.Add(scope.FundProfileId);
        if (scope.EntityId.HasValue)
            parts.Add($"Entity {scope.EntityId.Value.ToString("N")[..8]}");
        if (scope.SleeveId.HasValue)
            parts.Add($"Sleeve {scope.SleeveId.Value.ToString("N")[..8]}");
        if (scope.VehicleId.HasValue)
            parts.Add($"Vehicle {scope.VehicleId.Value.ToString("N")[..8]}");
        if (scope.AccountId.HasValue)
            parts.Add($"Account {scope.AccountId.Value.ToString("N")[..8]}");

        return parts.Count == 0 ? "Global" : string.Join(" • ", parts);
    }

    private static IReadOnlyList<string> GetRelevantCapabilities(AccountTypeDto accountType)
        => accountType switch
        {
            AccountTypeDto.Brokerage or AccountTypeDto.PrimeBroker =>
            [
                ProviderCapabilityKind.OrderExecution.ToString(),
                ProviderCapabilityKind.ExecutionHistory.ToString(),
                ProviderCapabilityKind.AccountBalances.ToString(),
                ProviderCapabilityKind.AccountPositions.ToString()
            ],
            AccountTypeDto.Bank =>
            [
                ProviderCapabilityKind.CashTransactions.ToString(),
                ProviderCapabilityKind.BankStatements.ToString(),
                ProviderCapabilityKind.AccountBalances.ToString()
            ],
            AccountTypeDto.Custody =>
            [
                ProviderCapabilityKind.AccountPositions.ToString(),
                ProviderCapabilityKind.ExecutionHistory.ToString(),
                ProviderCapabilityKind.ReconciliationFeed.ToString()
            ],
            _ =>
            [
                ProviderCapabilityKind.AccountBalances.ToString(),
                ProviderCapabilityKind.ReconciliationFeed.ToString()
            ]
        };

    private static void ReplaceCollection<T>(ObservableCollection<T> target, IEnumerable<T> values)
    {
        target.Clear();
        foreach (var value in values)
            target.Add(value);
    }
}
