using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.AccountingSystem.Fixtures;
using Meridian.DataIntegration.AccountingSystem.QuickBooks;
using Meridian.Documents;
using Meridian.FinancialOperations.AccountingClose;
using Meridian.FinancialOperations.AccountingSystem;
using Meridian.FinancialOperations.Ledger;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.ProviderSdk.AccountingSystem;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Ui.Services.Services.Accounting;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Wpf.Features.Accounting;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;
using Meridian.Wpf.ViewModels.Accounting;
using Meridian.Wpf.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Meridian.Wpf.Tests.Features.Accounting;

public sealed class AccountingFeatureModuleTests
{
    [Fact]
    public async Task Register_HostConfiguredEvidenceArtifactLimit_IsEnforcedByDesktopStore()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["EvidenceVault:StorageQuota:MaxArtifactBytes"] = "1"
            }).Build());
        new AccountingFeatureModule().Register(services);
        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IEvidenceArtifactStore>();
        var intake = () => store.WriteIntakeArtifactAsync(new EvidenceVaultIntakeRequestDto(
            "report-pack", "desktop-quota", "api", "evidence.txt", Convert.ToBase64String([1, 2]))
        {
            TenantId = "desktop-tenant",
            Scope = "desktop-company"
        });

        // Artifact admission rejects before creating staging or using the desktop's data root.
        (await intake.Should().ThrowAsync<EvidenceStorageQuotaExceededException>())
            .Which.Reason.Should().Be("artifact-bytes");
    }

    [Fact]
    public void Register_WithoutHostConfiguration_ResolvesEvidenceStorageWithDefaultLimits()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        new AccountingFeatureModule().Register(services);
        using var provider = services.BuildServiceProvider();

        provider.GetService<IConfiguration>().Should().BeNull();
        provider.GetRequiredService<IOptions<EvidenceStorageQuotaOptions>>().Value
            .Should().BeEquivalentTo(new EvidenceStorageQuotaOptions());
        var store = provider.GetRequiredService<IEvidenceArtifactStore>();
        store.Should().BeOfType<FileEvidenceArtifactStore>();
        provider.GetRequiredService<IEvidenceArtifactStore>().Should().BeSameAs(store);
    }

    [Fact]
    public void DescribePages_ReturnsExpectedPageTagsWithoutDuplicates()
    {
        DesktopFeatureModuleTestAssertions.AssertPageTags(
            new AccountingFeatureModule(),
            "AccountingShell",
            "FundStructureSetup",
            "FundLedger",
            "OperationsContinuity",
            "RunLedger",
            "RunCashFlow",
            "FundBanking",
            "FundCashFinancing",
            "FundAccountingConfigure",
            "FundAccountingClose",
            "FundTrialBalance",
            "PostedLedger",
            "LedgerExplorer",
            "MarginControl",
            "FundReconciliation",
            "FundAuditTrail",
            "BondOpportunities",
            "SecurityInstrumentExplorer");
    }

    [Fact]
    public void DescribeWorkspace_ReturnsAccountingWorkspaceShell()
    {
        var workspace = DesktopFeatureModuleTestAssertions.AssertWorkspace(new AccountingFeatureModule(), "accounting", "AccountingShell");

        workspace.ShellDefinition.ViewModelType.Should().Be(typeof(AccountingWorkspaceShellViewModel));
        workspace.ShellDefinition.StateProviderType.Should().Be(typeof(AccountingWorkspaceShellStateProvider));
    }

    [Fact]
    public void DeclareCapabilities_ReturnsNoFeatureCapabilityKeys()
    {
        DesktopFeatureModuleTestAssertions.AssertNoCapabilities(new AccountingFeatureModule());
    }

    [Fact]
    public void Register_AddsAccountingViewModelsPagesAndServicesWithIntendedLifetimes()
    {
        var services = new ServiceCollection();

        new AccountingFeatureModule().Register(services);

        DesktopFeatureModuleTestAssertions.AssertRegistered<AccountingWorkspaceShellStateProvider>(services, ServiceLifetime.Transient);
        DesktopFeatureModuleTestAssertions.AssertRegistered<AccountingWorkspaceShellViewModel>(services, ServiceLifetime.Transient);
        DesktopFeatureModuleTestAssertions.AssertRegistered<AccountingWorkspaceShellPage>(services, ServiceLifetime.Transient);
        DesktopFeatureModuleTestAssertions.AssertRegistered<AccountingConfigureViewModel>(services, ServiceLifetime.Transient);
        DesktopFeatureModuleTestAssertions.AssertRegistered<AccountingConfigurePage>(services, ServiceLifetime.Transient);
        DesktopFeatureModuleTestAssertions.AssertRegistered<AccountingCloseViewModel>(services, ServiceLifetime.Transient);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IWorkstationAccountingCloseApiClient, WorkstationAccountingCloseApiClient>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IWorkstationOnboardingApiClient, WorkstationOnboardingApiClient>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<AccountingClosePage>(services, ServiceLifetime.Transient);
        DesktopFeatureModuleTestAssertions.AssertRegistered<AccountingPostingService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<TrialBalanceProjectionService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<MonthEndCloseStateMachine>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAccountingProjectionQueryService, AccountingProjectionQueryService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<FileAccountingConfigurationStore>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAccountingConfigurationService, AccountingConfigurationService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IManualJournalEntryDraftStore>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IManualJournalEntryWorkbenchService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IDailyValuationPortfolioSource>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IDailyValuationScheduleStatusSource>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAutomatedJournalScheduleStore>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAutomatedJournalScheduleStatusSource>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<DailyValuationPositionService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<DailyValuationBatchLifecycleService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<DailyValuationScheduledWorker>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<AutomatedJournalScheduledWorker>(services, ServiceLifetime.Singleton);
        // The scheduler host loops run server-side only. The desktop composition's ledger
        // dependencies resolve null, so registering these hosted services here would run
        // accounting automation against a forked, desktop-local state.
        services.Should().NotContain(descriptor =>
            descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationType == typeof(DailyValuationSchedulerHostedService));
        services.Should().NotContain(descriptor =>
            descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationType == typeof(AutomatedJournalSchedulerHostedService));
        DesktopFeatureModuleTestAssertions.AssertRegistered<ICapitalAccountWorkbenchService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAccountingCloseManagementService, AccountingCloseManagementService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IWorkstationTenantContextAccessor, DesktopWorkstationTenantContextAccessor>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IPrivateCapitalCloseCockpitService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAccountingPolicyService, AccountingPolicyService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAccountingBasisProjectionService, AccountingBasisProjectionService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAccountingJournalDraftService, AccountingJournalDraftService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAccountingPostingCandidateService, AccountingPostingCandidateService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAccountingPostingCandidateWriteBuilder, AccountingPostingCandidateService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAccountingPostingCandidateAuthorityBuilder>(services, ServiceLifetime.Singleton);
        // Registered as a graceful singleton via AssetAccountingEventSpineService.TryCreate (mirroring
        // LedgerFeatureRegistration): the WPF host does not register the asset-operations projection
        // stores, so a concrete-type registration would fail Development ValidateOnBuild. The concrete
        // resolution is asserted by Register_WiresAssetAccountingDependenciesIntoPostingService below.
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAssetAccountingEventSpineService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAccountingPostingCandidatePostService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<IAccountingBasisProjectionSetService, AccountingBasisProjectionSetService>(services, ServiceLifetime.Singleton);
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IAccountingSystemProvider) && descriptor.ImplementationType == typeof(QuickBooksFixtureAccountingProvider) && descriptor.Lifetime == ServiceLifetime.Singleton);
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IAccountingSystemProvider) && descriptor.ImplementationType == typeof(XeroFixtureAccountingProvider) && descriptor.Lifetime == ServiceLifetime.Singleton);
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IAccountingSystemProvider) && descriptor.ImplementationType == typeof(NetSuiteFixtureAccountingProvider) && descriptor.Lifetime == ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<AccountingSystemIntegrationService>(services, ServiceLifetime.Singleton);
        DesktopFeatureModuleTestAssertions.AssertRegistered<AccountingProductionReadinessService>(services, ServiceLifetime.Singleton);
    }

    [Fact]
    public void Register_WiresAssetAccountingDependenciesIntoPostingService()
    {
        var candidateBuilder = Substitute.For<
            IAccountingPostingCandidateWriteBuilder,
            IAccountingPostingCandidateAuthorityBuilder>();
        var journalStore = Substitute.For<ILedgerJournalStore>();
        var atomicTaxLotStore = Substitute.For<IAtomicTaxLotJournalStore>();
        var assetAccountingEventStore = Substitute.For<IAssetAccountingEventProjectionStore>();
        var positionStore = Substitute.For<IInstrumentPositionProjectionStore>();
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        var ledgerBookService = Substitute.For<ILedgerBookService>();
        var accountingPolicyService = Substitute.For<IAccountingPolicyService>();
        var accountingConfigurationService = Substitute.For<IAccountingConfigurationService>();
        var services = new ServiceCollection();
        services.AddSingleton<IAccountingPostingCandidateWriteBuilder>(candidateBuilder);
        services.AddSingleton(journalStore);
        services.AddSingleton(atomicTaxLotStore);
        services.AddSingleton(assetAccountingEventStore);
        services.AddSingleton(positionStore);
        services.AddSingleton(securityMaster);
        services.AddSingleton(ledgerBookService);
        services.AddSingleton(accountingPolicyService);
        services.AddSingleton(accountingConfigurationService);

        new AccountingFeatureModule().Register(services);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IAccountingPostingCandidateAuthorityBuilder>()
            .Should().BeSameAs(candidateBuilder);
        provider.GetRequiredService<IAssetAccountingEventSpineService>()
            .Should().BeOfType<AssetAccountingEventSpineService>();
        var postService = provider.GetRequiredService<IAccountingPostingCandidatePostService>()
            .Should().BeOfType<AccountingPostingCandidatePostService>().Subject;
        GetInjectedDependency(postService, "_journalStore").Should().BeSameAs(journalStore);
        GetInjectedDependency(postService, "_atomicTaxLotStore").Should().BeSameAs(atomicTaxLotStore);
        GetInjectedDependency(postService, "_assetAccountingEventStore").Should().BeSameAs(assetAccountingEventStore);
        GetInjectedDependency(postService, "_authorityBuilder").Should().BeSameAs(candidateBuilder);
    }

    [Fact]
    public async Task Register_ResolvesMonthlyAutomationGraph_WithoutDesktopSchedulerHostLoops()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configurationStore = new InMemoryAccountingConfigurationStore();
        var auditStore = new InMemoryAccountingActionAuditStore();
        var configurationService = new AccountingConfigurationService(configurationStore, auditStore);
        var draftStore = new InMemoryManualJournalEntryDraftStore();
        var workbench = new ManualJournalEntryWorkbenchService(draftStore, configurationService, auditStore);
        var scheduleStore = new InMemoryAutomatedJournalScheduleStore();
        services.AddSingleton<IAccountingConfigurationStore>(configurationStore);
        services.AddSingleton<IAccountingActionAuditStore>(auditStore);
        services.AddSingleton<IAccountingConfigurationService>(configurationService);
        services.AddSingleton<IManualJournalEntryDraftStore>(draftStore);
        services.AddSingleton<IManualJournalEntryWorkbenchService>(workbench);
        services.AddSingleton<IAutomatedJournalScheduleStore>(scheduleStore);
        services.AddSingleton<IAutomatedJournalScheduleStatusSource>(scheduleStore);

        new AccountingFeatureModule().Register(services);
        await using var provider = services.BuildServiceProvider();

        // The deterministic worker seam still resolves, but no scheduler host loop runs in
        // the desktop process — the server owns scheduled valuation/journal automation.
        var worker = provider.GetRequiredService<AutomatedJournalScheduledWorker>();
        var result = await worker.RunDueAsync(DateTimeOffset.UtcNow);

        result.Runs.Should().BeEmpty();
        provider.GetServices<IHostedService>()
            .Should().NotContain(hosted =>
                hosted is AutomatedJournalSchedulerHostedService ||
                hosted is DailyValuationSchedulerHostedService);
    }

    [Fact]
    public void AccountingLane_SourceSweep_DoesNotForkProductState()
    {
        var reconciliationReadServiceSource = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(
            @"src\Meridian.Wpf\Services\ReconciliationReadService.cs"));
        var moduleSource = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(
            @"src\Meridian.Wpf\Features\Accounting\AccountingFeatureModule.cs"));
        var fundAccountsXaml = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(
            @"src\Meridian.Wpf\Views\FundAccountsPage.xaml"));
        var fundStructureXaml = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(
            @"src\Meridian.Wpf\Views\FundStructureSetupPage.xaml"));

        // The workbench summary reads reconciliation posture from the server workstation API
        // (the same client the break queue uses); it must not rebuild "open breaks" from the
        // desktop-local fund-account stores or an in-process reconciliation engine.
        reconciliationReadServiceSource.Should().Contain("IWorkstationReconciliationApiClient");
        reconciliationReadServiceSource.Should().Contain("GetLatestRunDetailAsync");
        reconciliationReadServiceSource.Should().NotContain("IFundAccountService");
        reconciliationReadServiceSource.Should().NotContain("FundAccountReadService");
        reconciliationReadServiceSource.Should().NotContain("IReconciliationRunService");
        reconciliationReadServiceSource.Should().NotContain("Meridian.Strategies.Services");

        // The desktop composition must not start scheduler host loops; the server owns them.
        moduleSource.Should().NotContain("Singleton<IHostedService");

        // Fund-account / fund-structure setup remains desktop-local, so both screens carry
        // the shared data-provenance badge until the lane is migrated to the server API.
        fundAccountsXaml.Should().Contain("DataProvenanceBadgeBorderStyle");
        fundAccountsXaml.Should().Contain("DESKTOP-LOCAL DATA");
        fundStructureXaml.Should().Contain("DataProvenanceBadgeBorderStyle");
        fundStructureXaml.Should().Contain("DESKTOP-LOCAL DATA");
    }

    [Theory]
    [InlineData("AccountingShell", "AccountingShell", "accounting")]
    [InlineData("GovernanceShell", "AccountingShell", "accounting")]
    [InlineData("AccountingWorkspace", "AccountingShell", "accounting")]
    [InlineData("OperationsContinuity", "OperationsContinuity", "accounting")]
    [InlineData("OperationsClose", "FundLedger", "accounting")]
    [InlineData("AccountingClose", "FundAccountingClose", "accounting")]
    [InlineData("CloseManagement", "FundAccountingClose", "accounting")]
    [InlineData("AccountingApprovals", "FundAuditTrail", "accounting")]
    [InlineData("LedgerInspector", "RunLedger", "accounting")]
    public void ShellRegistry_ResolvesAccountingAliasesAndRootNavigationTags(string requestedTag, string canonicalTag, string workspaceId)
    {
        DesktopFeatureModuleTestAssertions.AssertRouteResolves(requestedTag, canonicalTag, workspaceId);
    }

    [Fact]
    public void AccountingClosePage_BindsGovernedCloseManagementCommandsAndReviewRows()
    {
        var source = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(
            @"src\Meridian.Wpf\Views\AccountingClosePage.xaml"));

        source.Should().Contain("AutomationProperties.AutomationId=\"AccountingClosePage\"");
        source.Should().Contain("Command=\"{Binding LoadClosePlanCommand}\"");
        source.Should().Contain("Command=\"{Binding ConfigureClosePlanCommand}\"");
        source.Should().Contain("Command=\"{Binding SignOffCloseTaskCommand}\"");
        source.Should().Contain("Command=\"{Binding ReviewLateAdjustmentCommand}\"");
        source.Should().Contain("Command=\"{Binding LockClosePeriodCommand}\"");
        source.Should().Contain("Text=\"{Binding CloseScopeFundProfileId, UpdateSourceTrigger=PropertyChanged}\"");
        source.Should().Contain("Text=\"{Binding CloseScopeLedgerBookIdText, UpdateSourceTrigger=PropertyChanged}\"");
        source.Should().Contain("Text=\"{Binding CloseScopeFundAccountIdText, UpdateSourceTrigger=PropertyChanged}\"");
        source.Should().Contain("Text=\"{Binding CloseScopeEntityId, UpdateSourceTrigger=PropertyChanged}\"");
        source.Should().Contain("Text=\"{Binding CloseScopePeriodId, UpdateSourceTrigger=PropertyChanged}\"");
        source.Should().Contain("Text=\"{Binding CloseScopeStatusText}\"");
        source.Should().Contain("ItemsSource=\"{Binding CloseMaterialityRows}\"");
        source.Should().Contain("ItemsSource=\"{Binding CloseTaskRows}\"");
        source.Should().Contain("ItemsSource=\"{Binding CloseDependencyRows}\"");
        source.Should().Contain("ItemsSource=\"{Binding CloseSignOffMatrixRows}\"");
        source.Should().Contain("ItemsSource=\"{Binding CloseLateAdjustmentRows}\"");
        source.Should().Contain("ItemsSource=\"{Binding CloseEvidenceReviewRows}\"");
        source.Should().Contain("ItemsSource=\"{Binding ClosePeriodLockIssueRows}\"");
    }

    [Fact]
    public void OnboardingShadowControl_BindsOnlySharedWorkspaceMembers_AndIsHostedOnTheConfigurePage()
    {
        var control = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(
            @"src\Meridian.Wpf\Views\OnboardingShadowControl.xaml"));
        var page = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(
            @"src\Meridian.Wpf\Views\AccountingConfigurePage.xaml"));
        var pageCode = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(
            @"src\Meridian.Wpf\Views\AccountingConfigurePage.xaml.cs"));

        page.Should().Contain("<views:OnboardingShadowControl DataContext=\"{Binding ShadowOnboarding}\" />");
        pageCode.Should().Contain("_viewModel.ShadowOnboarding.Cancel();");
        // Row columns bind to row DTOs; every other binding must resolve on the shared headless workspace model.
        var outsideColumns = System.Text.RegularExpressions.Regex.Replace(control, "<DataGrid.Columns>.*?</DataGrid.Columns>", "",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        var bindings = System.Text.RegularExpressions.Regex.Matches(outsideColumns, @"\{Binding (\w+)")
            .Select(match => match.Groups[1].Value).Distinct().ToArray();
        bindings.Should().Contain(["DesignateCommand", "ImportOpeningCommand", "ExplainCommand", "IssueCertificateCommand", "PromoteCommand", "WithdrawCommand"]);
        bindings.Should().OnlyContain(name => typeof(OnboardingShadowWorkspace).GetProperty(name) != null);
    }

    private static object? GetInjectedDependency(
        AccountingPostingCandidatePostService service,
        string fieldName)
        => typeof(AccountingPostingCandidatePostService)
            .GetField(fieldName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.GetValue(service);
}
