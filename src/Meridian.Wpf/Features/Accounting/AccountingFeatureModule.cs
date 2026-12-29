using Meridian.Application.Tenancy;
using System;
using System.IO;
using System.Threading.Tasks;
using Meridian.Application.Accounting;
using Meridian.Application.FundStructure;
using Meridian.Contracts.Catalog;
using Meridian.Contracts.Domain;
using Meridian.FinancialOperations.AccountingClose;
using Meridian.DataIntegration.AccountingSystem.Fixtures;
using Meridian.DataIntegration.AccountingSystem.QuickBooks;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingSystem;
using Meridian.FinancialOperations.Ledger;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Instruments.AssetOperations;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.ProviderSdk.AccountingSystem;
using Meridian.Reporting;
using Meridian.Ui.Services.Services.Accounting;
using Meridian.Ui.Services.Services.Margin;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;
using Meridian.Wpf.ViewModels.Accounting;
using Meridian.Wpf.Views;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Storage;
using Meridian.Strategies.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Wpf.Features.Accounting;

/// <summary>
/// Registers accounting desktop services and contributes the feature's navigation pages and workspace metadata.
/// </summary>
public sealed class AccountingFeatureModule : IDesktopFeatureModule
{
    private static readonly WorkspaceCapabilityDescriptor Capability = ShellNavigationCatalog.BuildAccountingCapability();

    public void Register(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddTransient<AccountingWorkspaceShellStateProvider>();
        services.AddTransient<AccountingWorkspaceShellViewModel>();
        services.AddTransient<AccountingWorkspaceShellPage>();
        // Desktop-local fund setup lane: the fund-account and fund-structure services below
        // persist to JSON under %LOCALAPPDATA% on this workstation only. They are not the
        // server's Postgres fund universe and are not shared with the browser workstation,
        // so the Fund Accounts and Entity Setup screens carry the shared data-provenance
        // badge until this lane is migrated to the governed HTTP surface (there is no
        // workstation API client for fund accounts yet). Reconciliation posture no longer
        // reads from this lane — see ReconciliationReadService.
        // No current company or session can assign ownership to these retained snapshots. Strict
        // hosts keep the files and refuse only this local capability, leaving server-backed
        // workspaces usable. Every account alias passes through the same gate.
        services.TryAddSingleton(sp => new LocalTenantMigrationGate(
            sp.GetService<TenantScopeEnforcementOptions>() ?? TenantScopeEnforcementOptions.FailClosed));
        services.AddSingleton(sp => new TenantGuardedLocalFundAccountService(
            new InMemoryFundAccountService(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Meridian", "fund-accounts.json")),
            sp.GetRequiredService<LocalTenantMigrationGate>()));
        services.AddSingleton<IFundAccountService>(sp => sp.GetRequiredService<TenantGuardedLocalFundAccountService>());
        services.AddSingleton<IAccountManagementService>(sp => sp.GetRequiredService<TenantGuardedLocalFundAccountService>());
        services.AddSingleton<IAccountQueryService>(sp => sp.GetRequiredService<TenantGuardedLocalFundAccountService>());
        services.AddSingleton<IFundStructureService>(sp => new TenantGuardedLocalFundStructureService(
            new InMemoryFundStructureService(
                sp.GetRequiredService<IFundAccountService>(),
                sharedDataAccessService: null,
                securityMasterQueryService: sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>(),
                persistencePath: Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Meridian", "fund-structure.json")),
            sp.GetRequiredService<LocalTenantMigrationGate>()));
        services.AddSingleton<FundStructureSetupWorkflowService>();
        services.AddSingleton<FundAccountReadService>();
        services.AddSingleton<FundLedgerReadService>();
        services.AddSingleton<ReconciliationReadService>();
        services.AddSingleton<CashFinancingReadService>();
        services.AddSingleton<IWorkstationReconciliationApiClient, WorkstationReconciliationApiClient>();
        services.AddSingleton<IWorkstationSecurityMasterApiClient, WorkstationSecurityMasterApiClient>();
        // Security Master review inbox, held amendments and exception queue: the browser's shared routes.
        services.AddSingleton<Meridian.Ui.Services.Services.SecurityMaster.ISecurityMasterReviewQueueApiClient,
            Meridian.Ui.Services.Services.SecurityMaster.SecurityMasterReviewQueueApiClient>();
        services.AddSingleton<IWorkstationContractualCashFlowApiClient, WorkstationContractualCashFlowApiClient>();
        // Operator accounting-configuration traffic goes through the server's governed HTTP
        // surface (audit finding P8) so the server stays the single writer and stamps the
        // session actor; the in-process IAccountingConfigurationService below remains for
        // background workers that have not yet migrated.
        services.AddSingleton<IWorkstationAccountingApiClient, WorkstationAccountingApiClient>();
        services.AddSingleton<IWorkstationAccountingCloseApiClient, WorkstationAccountingCloseApiClient>();
        services.AddSingleton<IWorkstationEntityConsolidationApiClient, WorkstationEntityConsolidationApiClient>();
        services.AddSingleton<IWorkstationFiscalYearCloseApiClient, WorkstationFiscalYearCloseApiClient>();
        services.AddSingleton<IWorkstationManualJournalApiClient, WorkstationManualJournalApiClient>();
        services.AddSingleton<IWorkstationIntercompanyAgreementApiClient, WorkstationIntercompanyAgreementApiClient>();
        // Shadow-mode onboarding (W11-SHADOW-001) uses the browser's shared onboarding routes; no desktop-local state.
        services.AddSingleton<IWorkstationOnboardingApiClient, WorkstationOnboardingApiClient>();
        // Audit-chain verification (W9-GOV-008) is read-only and AdminMaintenance-gated server side.
        services.AddSingleton<IAccountingAuditIntegrityApiClient, AccountingAuditIntegrityApiClient>();
        services.AddSingleton<IFactorPaydownApiClient, FactorPaydownApiClient>();
        // Passport Workbench governed-write editor (Phase 4 desktop parity).
        services.AddTransient<Meridian.Wpf.ViewModels.SecurityPassportEditorViewModel>();
        services.AddTransient<Meridian.Wpf.Views.SecurityPassportEditorPage>();
        services.AddSingleton<ISecurityAssetProfileWorkflowClient, SecurityAssetProfileWorkflowClient>();
        services.AddSingleton<IOperationsControlCenterClient, OperationsControlCenterClient>();
        // The posted journal is server-owned: ILedgerBookService is registered only by the
        // server-side storage composition and resolves null in this process, so the desktop
        // reads the governed book over the shared workstation API like the browser does.
        services.AddSingleton<ILedgerReportsApiClient, LedgerReportsApiClient>();
        services.AddSingleton<IFundReconciliationWorkbenchService, FundReconciliationWorkbenchService>();
        services.AddSingleton<IStatementReconciliationWorkbenchService, StatementReconciliationWorkbenchService>();
        services.AddSingleton<StatementActionsApiClient>();
        services.TryAddSingleton<AccountingPostingService>();
        services.TryAddSingleton<TrialBalanceProjectionService>();
        services.TryAddSingleton<MonthEndCloseStateMachine>();
        services.TryAddSingleton<CloseEvidencePackageService>();
        services.TryAddSingleton<IAccountingProjectionQueryService, AccountingProjectionQueryService>();
        services.TryAddSingleton<FileAccountingConfigurationStore>(sp =>
            new FileAccountingConfigurationStore(
                Path.Combine(ResolveAccountingDataDirectory(sp), "accounting-configuration.json")));
        services.TryAddSingleton<IAccountingConfigurationStore>(sp => sp.GetRequiredService<FileAccountingConfigurationStore>());
        // W9-GOV-008 criterion 3: makes the mutation and its audit append recoverable as a pair. The
        // desktop lane needs this as much as the browser one — it runs the same file-backed stores.
        services.TryAddSingleton<IAccountingAuditPendingMarkerStore>(sp =>
            new FileAccountingAuditPendingMarkerStore(
                FileAccountingAuditPendingMarkerStore.MarkerPathFor(
                    Path.Combine(ResolveAccountingDataDirectory(sp), "accounting-configuration.json"))));
        services.TryAddSingleton<IAccountingActionAuditStore>(sp =>
            sp.GetRequiredService<IAccountingConfigurationStore>() is IAccountingActionAuditStore auditStore
                ? auditStore
                : sp.GetRequiredService<FileAccountingConfigurationStore>());
        // Activated configuration revisions live beside the workspace they retain.
        services.TryAddSingleton<IAccountingConfigurationRevisionStore>(sp =>
            sp.GetRequiredService<IAccountingConfigurationStore>() is IAccountingConfigurationRevisionStore revisionStore
                ? revisionStore
                : sp.GetRequiredService<FileAccountingConfigurationStore>());
        services.TryAddSingleton<IAccountingConfigurationService, AccountingConfigurationService>();
        services.TryAddSingleton<IManualJournalEntryDraftStore>(sp =>
            new FileManualJournalEntryDraftStore(
                Path.Combine(ResolveAccountingDataDirectory(sp), "manual-journal-drafts.json")));
        services.TryAddSingleton<IManualJournalMutationRecoveryStore>(sp =>
            new FileManualJournalMutationRecoveryStore(
                Path.Combine(ResolveAccountingDataDirectory(sp), "manual-journal-drafts.json.mutations")));
        services.TryAddSingleton<FileDailyValuationPortfolioSource>(sp =>
            new FileDailyValuationPortfolioSource(
                Path.Combine(ResolveAccountingDataDirectory(sp), "daily-valuation-schedules.json")));
        services.TryAddSingleton<IDailyValuationPortfolioSource>(sp =>
            sp.GetRequiredService<FileDailyValuationPortfolioSource>());
        services.TryAddSingleton<IDailyValuationScheduleStatusSource>(sp =>
            sp.GetRequiredService<FileDailyValuationPortfolioSource>());
        services.TryAddSingleton<DailyValuationPositionService>(sp =>
            new DailyValuationPositionService(
                sp.GetService<IPositionSnapshotStore>(),
                sp.GetService<ICanonicalSymbolRegistry>(),
                sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>(),
                sp.GetService<ILedgerJournalStore>()));
        services.TryAddSingleton<FileAutomatedJournalScheduleStore>(sp =>
            new FileAutomatedJournalScheduleStore(
                Path.Combine(ResolveAccountingDataDirectory(sp), "monthly-automated-journal-schedules.json")));
        services.TryAddSingleton<IAutomatedJournalScheduleStore>(sp =>
            sp.GetRequiredService<FileAutomatedJournalScheduleStore>());
        services.TryAddSingleton<IAutomatedJournalScheduleStatusSource>(sp =>
            sp.GetRequiredService<FileAutomatedJournalScheduleStore>());
        services.TryAddSingleton<IAccountingPositionSnapshotCaptureService>(sp =>
            new AccountingPositionSnapshotCaptureService(
                sp.GetService<IPositionSnapshotStore>(),
                sp.GetService<IDailyValuationPortfolioSource>(),
                sp.GetService<IAutomatedJournalScheduleStore>(),
                sp.GetService<IAccountQueryService>(),
                sp.GetService<ILedgerJournalStore>(),
                sp.GetService<IFundProfileTenancyRegistry>()));
        services.TryAddSingleton<IAutomatedJournalDividendPositionResolver>(sp =>
            new PositionSnapshotAutomatedJournalDividendPositionResolver(
                sp.GetService<IPositionSnapshotStore>()));
        services.TryAddSingleton<IAccountingReportPackageService>(sp =>
            new AccountingReportPackageService(
                sp.GetService<IAccountingCloseManagementService>(),
                new StorageOptions
                {
                    RootPath = Path.GetDirectoryName(ResolveAccountingDataDirectory(sp))
                        ?? ResolveAccountingDataDirectory(sp)
                }));
        services.TryAddSingleton<IAutomatedJournalCapitalAccountReconciliationResolver>(sp =>
            new LedgerCapitalAccountReconciliationResolver(
                sp.GetService<ILedgerJournalStore>(),
                sp.GetService<IFundProfileTenancyRegistry>()));
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.TryAddSingleton<IManualJournalEntryWorkbenchService>(sp =>
            ActivatorUtilities.CreateInstance<ManualJournalEntryWorkbenchService>(sp));
        services.TryAddSingleton<Meridian.Contracts.Ledger.IManualJournalEntryLifecycleService>(sp =>
            (Meridian.Contracts.Ledger.IManualJournalEntryLifecycleService)sp.GetRequiredService<IManualJournalEntryWorkbenchService>());
        services.TryAddSingleton(sp =>
            new AutomatedJournalDraftIntakeService(
                sp.GetRequiredService<IManualJournalEntryWorkbenchService>(),
                sp.GetRequiredService<IManualJournalEntryDraftStore>(),
                sp.GetRequiredService<IAccountingConfigurationService>()));
        services.TryAddSingleton<DailyValuationBatchLifecycleService>();
        services.TryAddSingleton(AutomatedJournalEvidencePolicy.Default);
        services.TryAddSingleton(sp =>
        {
            var securityMaster = sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>();
            var providerRegistry = sp.GetService<ProviderRegistry>();
            var journalStore = sp.GetService<ILedgerJournalStore>();
            return new AutomatedJournalIntakeRunner(
                sp.GetRequiredService<AutomatedJournalDraftIntakeService>(),
                new FeeScheduleAccrualEventProducer(),
                securityMaster is null ? null : new CorporateActionDividendEventProducer(securityMaster),
                sp.GetService<ILedgerBookService>(),
                providerRegistry is null || journalStore is null
                    ? null
                    : new DailyMarkToMarketService(
                        CrossCheckedMarkPriceSource.ForRegistry(providerRegistry),
                        new LedgerMarkToMarketCarryingValueSource(
                            journalStore, sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityResolver>())),
                sp.GetRequiredService<DailyValuationPositionService>(),
                sp.GetRequiredService<AutomatedJournalEvidencePolicy>(),
                sp.GetService<IAutomatedJournalCapitalAccountReconciliationResolver>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<IManualJournalEntryWorkbenchService>(),
                ledgerJournalStore: journalStore,
                dividendSettlementProducer: securityMaster is null
                    ? null
                    : new DividendSettlementEventProducer(
                        sp.GetRequiredService<IManualJournalEntryDraftStore>(), securityMaster));
        });
        services.TryAddSingleton<IAccountingClosePostingWorkbench>(sp =>
            new AccountingClosePostingWorkbenchBridge(
                sp.GetRequiredService<AutomatedJournalIntakeRunner>(),
                sp.GetRequiredService<IManualJournalEntryWorkbenchService>(),
                sp.GetRequiredService<IManualJournalEntryLifecycleService>(),
                sp.GetService<ILedgerBookService>(),
                sp.GetService<ReportingReconciliationEvidenceRetentionService>(),
                sp.GetService<IFundProfileTenancyRegistry>(),
                sp.GetService<IReconciliationBreakQueueRepository>(),
                sp.GetService<IOperationsContinuityWorkflowService>(),
                sp.GetService<IReportingReleaseConsistencyGate>(),
                bookMembers: sp.GetService<ICloseReadinessSubjectSource>() as ISharedBookCloseSource));
        // The desktop registers only the deterministic worker seams. The scheduler host
        // loops (DailyValuationSchedulerHostedService / AutomatedJournalSchedulerHostedService)
        // run server-side via WorkstationServiceCollectionExtensions; running them in this
        // process would execute valuation and journal automation against a composition whose
        // ledger dependencies resolve null and would fork scheduling state from the server.
        services.TryAddSingleton<DailyValuationScheduledWorker>();
        services.TryAddSingleton<Meridian.Contracts.Workstation.IRecurringJournalQueueSource, WorkstationRecurringJournalQueueClient>();
        services.TryAddSingleton<AutomatedJournalScheduledWorker>();
        services.TryAddSingleton<ICapitalAccountWorkbenchService>(sp =>
            new CapitalAccountWorkbenchService(
                sp.GetRequiredService<IManualJournalEntryWorkbenchService>(),
                sp.GetService<ReportPackWorkflowService>()));
        services.TryAddSingleton<IOperationsStatusDerivationService, OperationsStatusDerivationService>();
        services.TryAddSingleton<IOperationsContinuityRepository>(sp =>
            new FileOperationsContinuityRepository(
                ResolveAccountingDataDirectory(sp),
                sp.GetRequiredService<IOperationsStatusDerivationService>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<FileOperationsContinuityRepository>>()));
        services.TryAddSingleton<IOperationsWorkflowAuditStore>(sp =>
            new FileOperationsWorkflowAuditStore(
                ResolveAccountingDataDirectory(sp),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<FileOperationsWorkflowAuditStore>>()));
        services.TryAddSingleton<IOperationsContinuityWorkflowService>(sp =>
            new OperationsContinuityWorkflowService(
                sp.GetRequiredService<IOperationsContinuityRepository>(),
                sp.GetRequiredService<IOperationsWorkflowAuditStore>(),
                sp.GetRequiredService<IOperationsStatusDerivationService>(),
                sp.GetService<ILedgerJournalStore>(),
                sp.GetService<IOperationsContinuityTransactionalCommitStore>(),
                sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>(),
                closeReadinessGuard: sp.GetService<IClosePublicationReadinessGuard>(),
                // Desktop chart configuration is saved without a tenant scope, so none is resolved here.
                configurationService: sp.GetService<IAccountingConfigurationService>()));
        services.TryAddSingleton<IOperationsCloseCalendarService, OperationsCloseCalendarService>();
        services.TryAddSingleton<IAccountingCloseManagementService, AccountingCloseManagementService>();
        services.TryAddSingleton<IPrivateCapitalCloseCockpitService>(sp =>
            new PrivateCapitalCloseCockpitService(
                sp.GetService<IManualJournalEntryWorkbenchService>(),
                sp.GetService<IOperationsContinuityWorkflowService>(),
                sp.GetService<IDailyValuationScheduleStatusSource>(),
                sp.GetService<IAutomatedJournalScheduleStatusSource>(),
                sp.GetService<IRecurringJournalQueueSource>()));
        services.TryAddSingleton<Func<IOperationsReportPackAuthority?>>(sp => () => sp.GetService<IOperationsReportPackAuthority>());
        services.TryAddSingleton<ICloseReadinessSubjectSource, CloseReadinessSubjectSource>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFinancialCloseContributor, LedgerPeriodCloseControl>());
        services.TryAddSingleton<IWorkstationTenantContextAccessor, DesktopWorkstationTenantContextAccessor>();
        services.TryAddSingleton<IOperationsReportPackAuthority, OperationsReportPackAuthority>();
        services.TryAddSingleton<IClosePublicationReadinessGuard>(sp => new ClosePublicationReadinessGuard(
            () => sp.GetService<IFinancialOperationsCommandCenterReadService>(),
            sp.GetService<IWorkstationTenantContextAccessor>(),
            () => sp.GetService<IOperationsReportPackAuthority>(),
            () => sp.GetService<IBookOfRecordGuard>()));
        // Close readiness requires a retained source-coverage decision; without this reader every
        // desktop close reported source coverage as undeclared and stayed blocked.
        services.AddDesktopSourceCoverage(DesktopSourceCoverageRegistration.ResolveConfiguredDataRoot);
        services.TryAddSingleton<IFinancialOperationsCommandCenterReadService>(sp =>
            new FinancialOperationsCommandCenterReadService(
                sp.GetRequiredService<IOperationsContinuityWorkflowService>(),
                sp.GetService<IOperationsCloseCalendarService>(),
                sp.GetService<IPrivateCapitalCloseCockpitService>(),
                sp.GetService<ILedgerBookService>(),
                sp.GetService<IAccountingCloseManagementService>(),
                sp.GetService<ICloseReadinessSubjectSource>(),
                coverage: sp.GetService<Meridian.FinancialOperations.Reconciliation.ISourceCoverageReader>(),
                financialChecks: sp.GetServices<IFinancialCloseContributor>()));
        services.TryAddSingleton<IAccountingPolicyService, AccountingPolicyService>();
        services.TryAddSingleton<IAccountingBasisProjectionService, AccountingBasisProjectionService>();
        services.TryAddSingleton<IAccountingJournalDraftService, AccountingJournalDraftService>();
        services.TryAddSingleton<IFactorPaydownProjectionService, FactorPaydownProjectionService>();
        services.TryAddSingleton(sp => PostingRuleActivationOptions.Parse(
            sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>()?[PostingRuleActivationOptions.ConfigurationKey]));
        services.TryAddSingleton<IAccountingPostingCandidateService, AccountingPostingCandidateService>();
        services.TryAddSingleton<IAccountingPostingCandidateWriteBuilder, AccountingPostingCandidateService>();
        services.TryAddSingleton<IAccountingPostingCandidateAuthorityBuilder>(sp =>
            sp.GetRequiredService<IAccountingPostingCandidateWriteBuilder>() as IAccountingPostingCandidateAuthorityBuilder
            ?? throw new InvalidOperationException(
                "The configured accounting posting candidate write builder must also implement " +
                $"{nameof(IAccountingPostingCandidateAuthorityBuilder)}."));
        services.TryAddSingleton<IAssetAccountingEventSpineService>(sp =>
            AssetAccountingEventSpineService.TryCreate(
                sp.GetService<IAssetAccountingEventProjectionStore>(),
                sp.GetService<IInstrumentPositionProjectionStore>(),
                sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>(),
                sp.GetService<ILedgerBookService>(),
                sp.GetService<IAccountingPolicyService>(),
                sp.GetService<IAccountingConfigurationService>(),
                sp.GetService<IAccountingPostingCandidateAuthorityBuilder>(),
                sp.GetService<ILedgerJournalStore>(),
                sp.GetService<Meridian.Storage.SecurityMaster.ISecurityMasterStore>())!);
        services.TryAddSingleton<IAccountingPostingCandidatePostService>(sp =>
            new AccountingPostingCandidatePostService(
                sp.GetRequiredService<IAccountingPostingCandidateWriteBuilder>(),
                sp.GetService<ILedgerJournalStore>(),
                sp.GetService<IAtomicTaxLotJournalStore>(),
                sp.GetService<IAssetAccountingEventProjectionStore>(),
                sp.GetRequiredService<IAccountingPostingCandidateAuthorityBuilder>(),
                activationOptions: sp.GetRequiredService<PostingRuleActivationOptions>()));
        services.TryAddSingleton<IAccountingBasisProjectionSetService, AccountingBasisProjectionSetService>();
        services.TryAddSingleton<IAccountingMigrationRunArtifactStore>(sp =>
            new FileAccountingMigrationRunArtifactStore(
                Path.Combine(ResolveAccountingDataDirectory(sp), "migration-run-artifacts.json"),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<FileAccountingMigrationRunArtifactStore>>()));
        services.TryAddSingleton<FileAccountingMigrationRunWorkerPlanStore>(sp =>
            new FileAccountingMigrationRunWorkerPlanStore(
                Path.Combine(ResolveAccountingDataDirectory(sp), "migration-run-worker-plans.json"),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<FileAccountingMigrationRunWorkerPlanStore>>()));
        services.TryAddSingleton<IAccountingMigrationRunWorkerPlanStore>(sp =>
            sp.GetRequiredService<FileAccountingMigrationRunWorkerPlanStore>());
        services.TryAddSingleton<IAccountingMigrationRunWorkerPlanWriter>(sp =>
            sp.GetRequiredService<FileAccountingMigrationRunWorkerPlanStore>());
        services.TryAddSingleton<IAccountingTenantAdministrationProfileStore>(sp =>
            new FileAccountingTenantAdministrationProfileStore(
                Path.Combine(ResolveAccountingDataDirectory(sp), "tenant-administration-profiles.json"),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<FileAccountingTenantAdministrationProfileStore>>()));
        services.TryAddSingleton<IAccountingProductionCertificationProfileStore>(sp =>
            new FileAccountingProductionCertificationProfileStore(
                Path.Combine(ResolveAccountingDataDirectory(sp), "production-certification-profiles.json"),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<FileAccountingProductionCertificationProfileStore>>()));
        services.AddEvidenceArtifactStorage();
        services.TryAddSingleton<IAccountingProductionCertificationEvidenceAuthority,
            EvidenceVaultAccountingProductionCertificationEvidenceAuthority>();
        services.TryAddSingleton<AccountingProductionCertificationCommandService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAccountingSystemProvider, QuickBooksFixtureAccountingProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAccountingSystemProvider, XeroFixtureAccountingProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAccountingSystemProvider, NetSuiteFixtureAccountingProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAccountingSystemProvider,
            Meridian.FinancialOperations.AccountingSystem.TrialBalanceExchange.TrialBalanceFileAccountingProvider>());
        // Imports, mapping profiles and certified export packages survive a restart.
        services.TryAddSingleton(sp => new AccountingSystemIntegrationStateStore(
            Path.Combine(ResolveAccountingDataDirectory(sp), "external-gl")));
        services.TryAddSingleton<AccountingSystemIntegrationService>();
        services.TryAddSingleton<AccountingProductionReadinessService>();
        services.AddTransient<AccountingConfigureViewModel>();
        services.AddTransient<AccountingConfigurePage>();
        services.AddTransient<FiscalYearCloseViewModel>();
        services.AddTransient<BookFxSettlementViewModel>();
        services.AddTransient<PrivateCapitalUnitRegisterViewModel>();
        services.AddTransient(sp => new AccountingCloseViewModel(
            sp.GetRequiredService<IAccountingProjectionQueryService>(),
            sp.GetRequiredService<IWorkstationAccountingCloseApiClient>(),
            sp.GetService<DesktopAuthenticationSession>(),
            sp.GetRequiredService<FiscalYearCloseViewModel>(),
            sp.GetRequiredService<BookFxSettlementViewModel>()));
        services.AddTransient<AccountingClosePage>();
        services.AddTransient<FundStructureSetupViewModel>();
        services.AddTransient<FundAccountsViewModel>();
        services.AddTransient<FundLedgerViewModel>();
        services.AddTransient<FinancialRecordExplorerViewModel>();
        services.AddTransient<AccountPortfolioViewModel>();
        // Null-tolerant factory: the continuity page degrades into explicit per-panel error text
        // when the shared client is absent from the composition.
        services.AddTransient(static sp => new OperationsContinuityViewModel(
            sp.GetService<IOperationsControlCenterClient>()));
        // Same posture for the posted ledger: without the client the page says so rather than
        // rendering an empty book.
        services.AddTransient(static sp => new PostedLedgerViewModel(
            sp.GetService<ILedgerReportsApiClient>()));
        services.AddTransient<PostedLedgerPage>();
        // Margin control reads and certifies over the shared workstation routes; the view model
        // tolerates a missing client by saying so instead of rendering an empty book of accounts.
        services.AddSingleton<IWorkstationMarginControlApiClient, WorkstationMarginControlApiClient>();
        services.AddTransient(static sp => new MarginControlViewModel(
            sp.GetService<IWorkstationMarginControlApiClient>()));
        services.AddTransient<MarginControlPage>();
    }

    public IReadOnlyList<ShellPageDescriptor> DescribePages() => Capability.Pages;

    public WorkspaceCapabilityDescriptor DescribeWorkspace() => Capability;

    private static string ResolveAccountingDataDirectory(IServiceProvider services)
    {
        var configService = services.GetService<Meridian.Wpf.Services.ConfigService>();
        if (configService is not null)
        {
            try
            {
                return Path.Combine(configService.ConfiguredDataRoot, "workstation", "accounting");
            }
            catch (Exception ex)
            {
                // Fall through to the user-local path so accounting drafts remain durable even before config initialization.
                global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                    "Accounting data directory resolution from config failed; using user-local path.",
                    ("exception", ex.GetType().Name),
                    ("message", ex.Message));
            }
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Meridian",
            "workstation",
            "accounting");
    }
}
