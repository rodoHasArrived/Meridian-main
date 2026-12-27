#if WINDOWS
using FluentAssertions;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.RuleEvaluation;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class FundAccountsViewModelTests
{
    [Fact]
    public void AccountBriefingProjection_PrioritizesFundAccountRoutingAndSharedDataStates()
    {
        var viewModel = CreateViewModel();

        viewModel.AccountBriefingTitle.Should().Be("Fund context required");
        viewModel.AccountBriefingActionText.Should().Be("Select Fund Profile");

        viewModel.SelectedFundId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

        viewModel.AccountBriefingTitle.Should().Be("Account queue is empty");
        viewModel.AccountBriefingActionText.Should().Be("Create Account");

        var account = CreateBrokerageAccount(sharedDataAccess: CreateSharedDataAccess());
        viewModel.BrokerageAccounts.Add(account);
        viewModel.SelectedAccount = account;

        viewModel.AccountBriefingTitle.Should().Be("Routing evidence missing");
        viewModel.AccountBriefingActionText.Should().Be("Refresh Routing");

        viewModel.ApplyProviderInsights(
            account,
            connections: [CreateConnection()],
            bindings: [],
            trustSnapshots: [],
            previews: [CreateRoutePreview(isRoutable: false)],
            workspaceId: "trading",
            fundProfileId: "alpha-fund");

        viewModel.AccountBriefingTitle.Should().Be("Provider routing blocked");
        viewModel.AccountBriefingDetail.Should().Contain("1 of 1");
        viewModel.AccountBriefingActionText.Should().Be("Review Route Preview");
    }

    [Fact]
    public void AccountBriefingProjection_DistinguishesSharedDataGapsFromReadyAccounts()
    {
        var viewModel = CreateViewModel();
        var account = CreateBrokerageAccount(sharedDataAccess: CreateSharedDataAccess(securityMasterAvailable: false));

        viewModel.SelectedFundId = account.FundId;
        viewModel.BrokerageAccounts.Add(account);
        viewModel.SelectedAccount = account;
        viewModel.ApplyProviderInsights(
            account,
            connections: [CreateConnection()],
            bindings: [CreateBinding(account)],
            trustSnapshots: [],
            previews: [CreateRoutePreview(isRoutable: true)],
            workspaceId: "trading",
            fundProfileId: "alpha-fund");

        viewModel.AccountBriefingTitle.Should().Be("Shared data access incomplete");
        viewModel.AccountBriefingDetail.Should().Contain("Security Master");
        viewModel.AccountBriefingActionText.Should().Be("Review Shared Data");

        var readyViewModel = CreateViewModel();
        var readyAccount = CreateBrokerageAccount(sharedDataAccess: CreateSharedDataAccess());
        readyViewModel.SelectedFundId = readyAccount.FundId;
        readyViewModel.BrokerageAccounts.Add(readyAccount);
        readyViewModel.SelectedAccount = readyAccount;
        readyViewModel.ApplyProviderInsights(
            readyAccount,
            connections: [CreateConnection()],
            bindings: [CreateBinding(readyAccount)],
            trustSnapshots: [],
            previews: [CreateRoutePreview(isRoutable: true)],
            workspaceId: "trading",
            fundProfileId: "alpha-fund");

        readyViewModel.AccountBriefingTitle.Should().Be("Account ready for reconciliation");
        readyViewModel.AccountBriefingDetail.Should().Contain("shared-data posture ready");
        readyViewModel.AccountBriefingActionText.Should().Be("Record Snapshot");
    }

    [Fact]
    public void BalanceEvidenceProjection_DistinguishesSelectionSnapshotAndLoadedStates()
    {
        var viewModel = CreateViewModel();

        viewModel.BalanceEvidenceStatusText.Should().Be("No account selected");
        viewModel.BalanceEvidenceDetailText.Should().Contain("Choose an account");
        viewModel.BalanceEvidenceActionText.Should().Be("Select Account");

        var account = CreateBrokerageAccount(sharedDataAccess: CreateSharedDataAccess());
        viewModel.SelectedAccount = account;

        viewModel.BalanceEvidenceStatusText.Should().Be("Snapshot required");
        viewModel.BalanceEvidenceDetailText.Should().Contain("No balance snapshots");
        viewModel.BalanceEvidenceDetailText.Should().Contain(account.DisplayName);
        viewModel.BalanceEvidenceActionText.Should().Be("Record Snapshot");

        viewModel.BalanceHistory.Add(CreateBalanceSnapshot(account, pendingSettlement: 125m));

        viewModel.BalanceEvidenceStatusText.Should().Be("Evidence loaded");
        viewModel.BalanceEvidenceDetailText.Should().Contain("1 snapshot");
        viewModel.BalanceEvidenceDetailText.Should().Contain("Apr 25 2026");
        viewModel.BalanceEvidenceDetailText.Should().Contain("pending settlement");
        viewModel.BalanceEvidenceActionText.Should().Be("Review Snapshot");
    }

    [Fact]
    public void FundAccountsPageSource_BindsOperatorBriefingProjection()
    {
        var xaml = File.ReadAllText(GetRepositoryFilePath(@"src\Meridian.Wpf\Views\FundAccountsPage.xaml"));

        xaml.Should().Contain("FundAccountsBriefingTitle");
        xaml.Should().Contain("Accounting Accounts");
        xaml.Should().NotContain("Governance Accounts");
        xaml.Should().NotContain("EmbeddedShellHeroCardStyle");
        xaml.Should().NotContain("<ListBox");
        xaml.Should().NotContain("SelectionChanged=\"AccountSelectionChanged\"");
        xaml.Should().Contain("FundAccountsActionStrip");
        xaml.Should().Contain("WorkstationTableInspectorControl");
        xaml.Should().Contain("FundAccountsWorkbench");
        xaml.Should().Contain("FundAccountsQueueGrid");
        xaml.Should().Contain("FundAccountsSelectionInspector");
        xaml.Should().Contain("FundAccountsBriefingDetail");
        xaml.Should().Contain("FundAccountsBriefingAction");
        xaml.Should().Contain("{Binding AccountBriefingTitle}");
        xaml.Should().Contain("{Binding AccountBriefingDetail}");
        xaml.Should().Contain("{Binding AccountBriefingActionText}");
        xaml.Should().Contain("FundAccountsRoutingReadinessText");
        xaml.Should().Contain("FundAccountsBalanceEvidenceStatus");
        xaml.Should().Contain("FundAccountsBalanceEvidenceDetail");
        xaml.Should().Contain("FundAccountsBalanceEvidenceAction");
        xaml.Should().Contain("{Binding BalanceEvidenceStatusText}");
        xaml.Should().Contain("{Binding BalanceEvidenceDetailText}");
        xaml.Should().Contain("{Binding BalanceEvidenceActionText}");
        xaml.Should().Contain("ToolTipService.ShowOnDisabled=\"True\"");
    }

    [Fact]
    public void AccountBriefingProjection_UsesAccountingLaneCopy()
    {
        var viewModel = CreateViewModel();

        viewModel.SelectedFundId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

        viewModel.AccountBriefingDetail.Should().Contain("accounting evidence");
        viewModel.AccountBriefingDetail.Should().NotContain("governance evidence");
        viewModel.AccountQueueStatusText.Should().Contain("accounting lanes");
        viewModel.AccountQueueStatusText.Should().NotContain("governance lanes");
        viewModel.SelectedAccountScopeText.Should().Be("No accounting scope selected.");
    }

    [Fact]
    public void AccountQueueTableAndInspector_ShouldExposeDenseRowsAndSelectionFacts()
    {
        var viewModel = CreateViewModel();
        var account = CreateBrokerageAccount(sharedDataAccess: CreateSharedDataAccess());

        viewModel.Accounts.Add(account);

        viewModel.AccountQueueTable.Rows.Should().ContainSingle().Which.Should().BeSameAs(account);
        viewModel.AccountQueueTable.Columns.Select(column => column.Header)
            .Should()
            .ContainInOrder("Account", "Type", "Currency", "Institution", "Active", "Effective");
        viewModel.SelectedAccountInspector.Title.Should().Be("No account selected");

        viewModel.SelectedAccount = account;

        viewModel.SelectedAccountInspector.Title.Should().Be(account.DisplayName);
        viewModel.SelectedAccountInspector.Facts.Select(fact => fact.Label).Should().Contain("Currency");
        viewModel.SelectedAccountInspector.Facts.Select(fact => fact.Label).Should().Contain("Accounting scope");
        viewModel.SelectedAccountInspector.Facts.Select(fact => fact.Label).Should().Contain("Workflow links");
    }

    [Fact]
    public void SelectedAccountInspectorProperties_SurfaceScopeWorkflowAndSharedDataAccess()
    {
        var account = new AccountSummaryDto(
            AccountId: Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            AccountType: AccountTypeDto.Brokerage,
            EntityId: Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            FundId: Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
            SleeveId: Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
            VehicleId: Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"),
            AccountCode: "BRK-002",
            DisplayName: "Operations Brokerage",
            BaseCurrency: "USD",
            Institution: "Broker B",
            IsActive: true,
            EffectiveFrom: new DateTimeOffset(2026, 4, 5, 0, 0, 0, TimeSpan.Zero),
            EffectiveTo: null,
            PortfolioId: "portfolio-alpha",
            LedgerReference: "ledger-alpha",
            StrategyId: "strategy-alpha",
            RunId: "run-alpha",
            SharedDataAccess: new FundStructureSharedDataAccessDto(
                new SecurityMasterAccessSummaryDto(
                    IsAvailable: true,
                    AvailabilityDescription: "Security master runtime is configured.",
                    InstrumentDefinitionsAccessible: true,
                    EconomicDefinitionsAccessible: true,
                    TradingParametersAccessible: true),
                new HistoricalPriceAccessSummaryDto(
                    IsAvailable: true,
                    HasStoredData: true,
                    AvailableSymbolCount: 12,
                    SampleSymbols: ["AAPL", "MSFT"],
                    AvailabilityDescription: "Historical price cache is available."),
                new BackfillAccessSummaryDto(
                    IsAvailable: true,
                    IsActive: true,
                    ProviderCount: 2,
                    LastProvider: "Alpaca",
                    LastFrom: new DateOnly(2026, 4, 1),
                    LastTo: new DateOnly(2026, 4, 4),
                    LastCompletedUtc: new DateTimeOffset(2026, 4, 4, 18, 30, 0, TimeSpan.Zero),
                    LastRunSucceeded: true,
                    SymbolCheckpointCount: 42,
                    SymbolBarCountCount: 1250,
                    AvailabilityDescription: "Backfill is current.")));

        var viewModel = new FundAccountsViewModel(
            Substitute.For<IFundAccountService>(),
            Substitute.For<IFundProfileCatalog>(),
            ProviderManagementService.Instance,
            NullLogger<FundAccountsViewModel>.Instance)
        {
            SelectedAccount = account
        };

        viewModel.SelectedAccountLifecycleText.Should().Contain("Active");
        viewModel.SelectedAccountScopeText.Should().Contain("Entity");
        viewModel.SelectedAccountWorkflowLinkText.Should().Contain("Portfolio portfolio-alpha");
        viewModel.SelectedAccountSecurityMasterText.Should().Contain("Security Master ready");
        viewModel.SelectedAccountHistoricalPriceText.Should().Contain("Historical prices ready");
        viewModel.SelectedAccountBackfillText.Should().Contain("Backfill available");
    }

    [Fact]
    public void ApplyProviderInsights_FiltersBindingsByScopeAndBuildsPreviewCards()
    {
        var account = new AccountSummaryDto(
            AccountId: Guid.Parse("11111111-1111-1111-1111-111111111111"),
            AccountType: AccountTypeDto.Brokerage,
            EntityId: Guid.Parse("22222222-2222-2222-2222-222222222222"),
            FundId: Guid.Parse("33333333-3333-3333-3333-333333333333"),
            SleeveId: Guid.Parse("44444444-4444-4444-4444-444444444444"),
            VehicleId: Guid.Parse("55555555-5555-5555-5555-555555555555"),
            AccountCode: "BRK-001",
            DisplayName: "Prime Brokerage Alpha",
            BaseCurrency: "USD",
            Institution: "Broker A",
            IsActive: true,
            EffectiveFrom: new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
            EffectiveTo: null,
            PortfolioId: null,
            LedgerReference: null,
            StrategyId: null,
            RunId: null);

        var matchingScope = new ProviderRouteScopeDto
        {
            Workspace = "trading",
            FundProfileId = "alpha-fund",
            EntityId = account.EntityId,
            AccountId = account.AccountId
        };

        var viewModel = new FundAccountsViewModel(
            Substitute.For<IFundAccountService>(),
            Substitute.For<IFundProfileCatalog>(),
            ProviderManagementService.Instance,
            NullLogger<FundAccountsViewModel>.Instance);

        viewModel.ApplyProviderInsights(
            account,
            connections:
            [
                new ProviderConnectionDto(
                    ConnectionId: "broker-a-live",
                    ProviderFamilyId: "broker-a",
                    DisplayName: "Broker A Live",
                    ConnectionType: "Brokerage",
                    ConnectionMode: "Live",
                    Enabled: true,
                    CredentialReference: "vault:broker-a/live",
                    InstitutionId: "broker-a",
                    ExternalAccountId: "PB-001",
                    Scope: matchingScope,
                    Tags: ["relationship-wizard"],
                    Description: "Primary execution relationship.",
                    ProductionReady: true)
            ],
            bindings:
            [
                new ProviderBindingDto(
                    BindingId: "binding-1",
                    Capability: "OrderExecution",
                    ConnectionId: "broker-a-live",
                    Target: matchingScope,
                    Priority: 10,
                    Enabled: true,
                    FailoverConnectionIds: ["broker-a-backup"],
                    SafetyModeOverride: "NoAutomaticFailover",
                    Notes: "Primary execution path."),
                new ProviderBindingDto(
                    BindingId: "binding-2",
                    Capability: "AccountBalances",
                    ConnectionId: "broker-a-live",
                    Target: new ProviderRouteScopeDto
                    {
                        Workspace = "research",
                        FundProfileId = "alpha-fund",
                        AccountId = account.AccountId
                    },
                    Priority: 20,
                    Enabled: true,
                    FailoverConnectionIds: [],
                    SafetyModeOverride: "NoAutomaticFailover",
                    Notes: "Other workspace only."),
                new ProviderBindingDto(
                    BindingId: "binding-3",
                    Capability: "CashTransactions",
                    ConnectionId: "bank-x",
                    Target: new ProviderRouteScopeDto { AccountId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa") },
                    Priority: 10,
                    Enabled: true,
                    FailoverConnectionIds: [],
                    SafetyModeOverride: "NoAutomaticFailover",
                    Notes: "Other account only.")
            ],
            trustSnapshots:
            [
                new ProviderTrustSnapshotDto(
                    ConnectionId: "broker-a-live",
                    ProviderFamilyId: "broker-a",
                    Score: 97,
                    IsHealthy: true,
                    HealthStatus: "Healthy",
                    IsProductionReady: true,
                    IsCertificationFresh: true,
                    Signals: ["certified", "healthy"],
                    Decision: new DecisionResult<double>(
                        Score: 97,
                        Reasons:
                        [
                            new DecisionReason(
                                RuleId: "provider-trust.health-status",
                                Weight: 0,
                                ReasonCode: "HEALTHY",
                                HumanExplanation: "Connection is healthy.")
                        ],
                        Trace: new DecisionTrace(
                            SchemaVersion: "1.0.0",
                            KernelVersion: "test-kernel",
                            EvaluatedAt: DateTimeOffset.UtcNow)))
            ],
            previews:
            [
                new RoutePreviewResponse(
                    Capability: "OrderExecution",
                    IsRoutable: true,
                    SelectedConnectionId: "broker-a-live",
                    SelectedProviderFamilyId: "broker-a",
                    SafetyMode: "NoAutomaticFailover",
                    RequiresManualApproval: false,
                    ReasonCodes: ["Matched explicit account binding."],
                    SkippedCandidates: [],
                    FallbackConnectionIds: ["broker-a-backup"],
                    PolicyGate: null,
                    Candidates: [])
            ],
            workspaceId: "trading",
            fundProfileId: "alpha-fund");

        viewModel.ProviderBindings.Should().ContainSingle();
        viewModel.ProviderBindings[0].Capability.Should().Be("OrderExecution");
        viewModel.ProviderBindings[0].ConnectionLabel.Should().Be("Broker A Live");
        viewModel.ProviderBindings[0].TrustLabel.Should().Contain("97");
        viewModel.ProviderBindings[0].StatusLabel.Should().Be("Production ready");

        viewModel.RoutePreviews.Should().ContainSingle();
        viewModel.RoutePreviews[0].SelectedConnectionLabel.Should().Be("Broker A Live");
        viewModel.RoutePreviews[0].StatusLabel.Should().Be("Routable");
        viewModel.RoutePreviews[0].FallbackSummary.Should().Be("broker-a-backup");

        viewModel.ProviderRoutingStatus.Should().Be("Loaded 1 binding(s) and 1 route preview(s).");
    }

    [Fact]
    public void RoutePreview_WhenTheBindingNamesOneAccount_ShowsWhichAccount()
    {
        var viewModel = CreateViewModel();
        var account = CreateBrokerageAccount(sharedDataAccess: CreateSharedDataAccess());

        viewModel.ApplyProviderInsights(
            account,
            connections: [CreateConnection()],
            bindings: [CreateBinding(account)],
            trustSnapshots: [],
            previews: [CreateRoutePreview(isRoutable: true) with { SelectedExternalAccountId = "DU-2" }],
            workspaceId: "trading",
            fundProfileId: "alpha-fund");

        viewModel.RoutePreviews.Should().ContainSingle()
            .Which.SelectedConnectionLabel.Should().EndWith(" · account DU-2");
    }

    [Fact]
    public void BrokerageSync_WhenAccountIsUnlinked_SurfacesSyncGapBeforeSharedDataCheck()
    {
        var viewModel = CreateViewModel();
        var account = CreateBrokerageAccount(sharedDataAccess: CreateSharedDataAccess());

        viewModel.SelectedFundId = account.FundId;
        viewModel.BrokerageAccounts.Add(account);
        viewModel.SelectedAccount = account;
        viewModel.ApplyProviderInsights(
            account,
            connections: [CreateConnection()],
            bindings: [CreateBinding(account)],
            trustSnapshots: [],
            previews: [CreateRoutePreview(isRoutable: true)],
            workspaceId: "trading",
            fundProfileId: "alpha-fund");

        // Without any sync status the briefing skips the sync gap check and lands on shared-data ready.
        viewModel.AccountBriefingTitle.Should().Be("Account ready for reconciliation");

        // Applying an unlinked sync status should bump the briefing to the sync gap.
        viewModel.ApplyBrokerageSyncStatus(new WorkstationBrokerageSyncStatusDto(
            FundAccountId: account.AccountId,
            ProviderId: null,
            ExternalAccountId: null,
            Health: WorkstationBrokerageSyncHealth.Unlinked,
            IsLinked: false,
            IsStale: false,
            LastAttemptedSyncAt: null,
            LastSuccessfulSyncAt: null,
            LastError: null,
            PositionCount: 0,
            OpenOrderCount: 0,
            FillCount: 0,
            CashTransactionCount: 0,
            SecurityMissingCount: 0,
            Warnings: []));

        viewModel.AccountBriefingTitle.Should().Be("Brokerage sync not linked");
        viewModel.AccountBriefingDetail.Should().Contain(account.DisplayName);
        viewModel.AccountBriefingDetail.Should().Contain("not linked to a brokerage provider");
        viewModel.AccountBriefingActionText.Should().Be("Open Account Portfolio");

        viewModel.BrokerageSyncStatusText.Should().Contain("not linked to a brokerage provider");
    }

    [Fact]
    public void BrokerageSync_WhenSyncFailed_SurfacesErrorAndRoutesBriefingActionToAccountPortfolio()
    {
        var viewModel = CreateViewModel();
        var account = CreateBrokerageAccount(sharedDataAccess: CreateSharedDataAccess());

        viewModel.SelectedFundId = account.FundId;
        viewModel.BrokerageAccounts.Add(account);
        viewModel.SelectedAccount = account;
        viewModel.ApplyProviderInsights(
            account,
            connections: [CreateConnection()],
            bindings: [CreateBinding(account)],
            trustSnapshots: [],
            previews: [CreateRoutePreview(isRoutable: true)],
            workspaceId: "trading",
            fundProfileId: "alpha-fund");

        viewModel.ApplyBrokerageSyncStatus(new WorkstationBrokerageSyncStatusDto(
            FundAccountId: account.AccountId,
            ProviderId: "alpaca",
            ExternalAccountId: "acct-001",
            Health: WorkstationBrokerageSyncHealth.Failed,
            IsLinked: true,
            IsStale: false,
            LastAttemptedSyncAt: DateTimeOffset.UtcNow.AddMinutes(-5),
            LastSuccessfulSyncAt: null,
            LastError: "Connection refused by brokerage API.",
            PositionCount: 0,
            OpenOrderCount: 0,
            FillCount: 0,
            CashTransactionCount: 0,
            SecurityMissingCount: 0,
            Warnings: []));

        viewModel.AccountBriefingTitle.Should().Be("Brokerage sync failed");
        viewModel.AccountBriefingDetail.Should().Contain("Connection refused by brokerage API.");
        viewModel.AccountBriefingDetail.Should().Contain("account portfolio page");
        viewModel.AccountBriefingActionText.Should().Be("Open Account Portfolio");

        viewModel.BrokerageSyncStatusText.Should().Contain("Brokerage sync failed");
        viewModel.BrokerageSyncStatusText.Should().Contain("Connection refused by brokerage API.");
    }

    [Fact]
    public void BrokerageSync_WhenSyncIsHealthy_DoesNotBlockBriefingReadyState()
    {
        var viewModel = CreateViewModel();
        var account = CreateBrokerageAccount(sharedDataAccess: CreateSharedDataAccess());

        viewModel.SelectedFundId = account.FundId;
        viewModel.BrokerageAccounts.Add(account);
        viewModel.SelectedAccount = account;
        viewModel.ApplyProviderInsights(
            account,
            connections: [CreateConnection()],
            bindings: [CreateBinding(account)],
            trustSnapshots: [],
            previews: [CreateRoutePreview(isRoutable: true)],
            workspaceId: "trading",
            fundProfileId: "alpha-fund");

        viewModel.ApplyBrokerageSyncStatus(new WorkstationBrokerageSyncStatusDto(
            FundAccountId: account.AccountId,
            ProviderId: "alpaca",
            ExternalAccountId: "acct-001",
            Health: WorkstationBrokerageSyncHealth.Healthy,
            IsLinked: true,
            IsStale: false,
            LastAttemptedSyncAt: DateTimeOffset.UtcNow.AddMinutes(-10),
            LastSuccessfulSyncAt: DateTimeOffset.UtcNow.AddMinutes(-10),
            LastError: null,
            PositionCount: 8,
            OpenOrderCount: 2,
            FillCount: 14,
            CashTransactionCount: 5,
            SecurityMissingCount: 0,
            Warnings: []));

        viewModel.AccountBriefingTitle.Should().Be("Account ready for reconciliation");
        viewModel.BrokerageSyncStatusText.Should().Contain("Brokerage sync is current");
        viewModel.BrokerageSyncStatusText.Should().Contain("8 position(s)");
    }

    private static FundAccountsViewModel CreateViewModel()
        => new(
            Substitute.For<IFundAccountService>(),
            Substitute.For<IFundProfileCatalog>(),
            ProviderManagementService.Instance,
            NullLogger<FundAccountsViewModel>.Instance);

    private static AccountSummaryDto CreateBrokerageAccount(FundStructureSharedDataAccessDto? sharedDataAccess)
        => new(
            AccountId: Guid.Parse("11111111-1111-1111-1111-111111111111"),
            AccountType: AccountTypeDto.Brokerage,
            EntityId: Guid.Parse("22222222-2222-2222-2222-222222222222"),
            FundId: Guid.Parse("33333333-3333-3333-3333-333333333333"),
            SleeveId: Guid.Parse("44444444-4444-4444-4444-444444444444"),
            VehicleId: Guid.Parse("55555555-5555-5555-5555-555555555555"),
            AccountCode: "BRK-001",
            DisplayName: "Prime Brokerage Alpha",
            BaseCurrency: "USD",
            Institution: "Broker A",
            IsActive: true,
            EffectiveFrom: new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
            EffectiveTo: null,
            PortfolioId: "portfolio-alpha",
            LedgerReference: "ledger-alpha",
            StrategyId: "strategy-alpha",
            RunId: "run-alpha",
            SharedDataAccess: sharedDataAccess);

    private static FundStructureSharedDataAccessDto CreateSharedDataAccess(
        bool securityMasterAvailable = true,
        bool historicalPricesAvailable = true,
        bool backfillAvailable = true)
        => new(
            new SecurityMasterAccessSummaryDto(
                IsAvailable: securityMasterAvailable,
                AvailabilityDescription: securityMasterAvailable ? "Security master runtime is configured." : "Security master runtime is unavailable.",
                InstrumentDefinitionsAccessible: securityMasterAvailable,
                EconomicDefinitionsAccessible: securityMasterAvailable,
                TradingParametersAccessible: securityMasterAvailable),
            new HistoricalPriceAccessSummaryDto(
                IsAvailable: historicalPricesAvailable,
                HasStoredData: historicalPricesAvailable,
                AvailableSymbolCount: historicalPricesAvailable ? 12 : 0,
                SampleSymbols: historicalPricesAvailable ? ["AAPL", "MSFT"] : [],
                AvailabilityDescription: historicalPricesAvailable ? "Historical price cache is available." : "Historical price cache is unavailable."),
            new BackfillAccessSummaryDto(
                IsAvailable: backfillAvailable,
                IsActive: backfillAvailable,
                ProviderCount: backfillAvailable ? 2 : 0,
                LastProvider: backfillAvailable ? "Alpaca" : null,
                LastFrom: backfillAvailable ? new DateOnly(2026, 4, 1) : null,
                LastTo: backfillAvailable ? new DateOnly(2026, 4, 4) : null,
                LastCompletedUtc: backfillAvailable ? new DateTimeOffset(2026, 4, 4, 18, 30, 0, TimeSpan.Zero) : null,
                LastRunSucceeded: backfillAvailable,
                SymbolCheckpointCount: backfillAvailable ? 42 : 0,
                SymbolBarCountCount: backfillAvailable ? 1250 : 0,
                AvailabilityDescription: backfillAvailable ? "Backfill is current." : "Backfill is unavailable."));

    private static ProviderConnectionDto CreateConnection()
        => new(
            ConnectionId: "broker-a-live",
            ProviderFamilyId: "broker-a",
            DisplayName: "Broker A Live",
            ConnectionType: "Brokerage",
            ConnectionMode: "Live",
            Enabled: true,
            CredentialReference: "vault:broker-a/live",
            InstitutionId: "broker-a",
            ExternalAccountId: "PB-001",
            Scope: new ProviderRouteScopeDto
            {
                Workspace = "trading",
                FundProfileId = "alpha-fund"
            },
            Tags: ["relationship-wizard"],
            Description: "Primary execution relationship.",
            ProductionReady: true);

    private static ProviderBindingDto CreateBinding(AccountSummaryDto account)
        => new(
            BindingId: "binding-1",
            Capability: "OrderExecution",
            ConnectionId: "broker-a-live",
            Target: new ProviderRouteScopeDto
            {
                Workspace = "trading",
                FundProfileId = "alpha-fund",
                EntityId = account.EntityId,
                AccountId = account.AccountId
            },
            Priority: 10,
            Enabled: true,
            FailoverConnectionIds: ["broker-a-backup"],
            SafetyModeOverride: "NoAutomaticFailover",
            Notes: "Primary execution path.");

    private static RoutePreviewResponse CreateRoutePreview(bool isRoutable)
        => new(
            Capability: "OrderExecution",
            IsRoutable: isRoutable,
            SelectedConnectionId: isRoutable ? "broker-a-live" : null,
            SelectedProviderFamilyId: isRoutable ? "broker-a" : null,
            SafetyMode: "NoAutomaticFailover",
            RequiresManualApproval: false,
            ReasonCodes: isRoutable ? ["Matched explicit account binding."] : ["No production-ready execution route."],
            SkippedCandidates: [],
            FallbackConnectionIds: isRoutable ? ["broker-a-backup"] : [],
            PolicyGate: isRoutable ? null : "production-ready",
            Candidates: []);

    private static AccountBalanceSnapshotDto CreateBalanceSnapshot(
        AccountSummaryDto account,
        decimal? pendingSettlement = null)
        => new(
            SnapshotId: Guid.Parse("99999999-9999-9999-9999-999999999999"),
            AccountId: account.AccountId,
            FundId: account.FundId,
            AsOfDate: new DateOnly(2026, 4, 25),
            Currency: account.BaseCurrency,
            CashBalance: 1_250m,
            SecuritiesMarketValue: 4_500m,
            AccruedInterest: 12m,
            PendingSettlement: pendingSettlement,
            Source: "custodian statement",
            RecordedAt: new DateTimeOffset(2026, 4, 25, 18, 30, 0, TimeSpan.Zero),
            ExternalReference: "snapshot-alpha");

    private static string GetRepositoryFilePath(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate repository file '{relativePath}' from '{AppContext.BaseDirectory}'.");
    }
}
#endif
