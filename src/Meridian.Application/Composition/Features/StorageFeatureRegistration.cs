using Meridian.Storage.Archival;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk.Declarative;
using Meridian.Core.IO;
using Meridian.Application.Backfill;
using Meridian.Core.Config;
using Meridian.FinancialOperations.Banking;
using Meridian.Instruments.CryptoCurrency;
using Meridian.Instruments.Deposits;
using Meridian.Instruments.Derivatives;
using Meridian.Application.DirectLending;
using Meridian.Application.Integrations;
using Meridian.Instruments.Equity;
using Meridian.Instruments.FixedIncome;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Platform.FundOperationsPersistence;
using Meridian.Application.FundStructure;
using Meridian.Instruments.Futures;
using Meridian.Instruments.FxSpot;
using Meridian.Instruments.MoneyMarketFunds;
using Meridian.Instruments.Options;
using Meridian.FinancialOperations.Ledger;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CorporateActions;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Application.SecurityMaster.Curves;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Application.Tenancy;
using Meridian.Application.Services;
using Meridian.Application.UI;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Store;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Historical;
using Meridian.Domain.Reconciliation;
using Meridian.Entities.FundStructure;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Edgar;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Identity;
using Meridian.Instruments.AssetOperations;
using Meridian.Instruments.Commodities;
using Meridian.Instruments.CertificatesOfDeposit;
using Meridian.ReferenceData.SecurityMaster;
using Meridian.Storage;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.DirectLending;
using Meridian.Storage.Export;
using Meridian.Storage.Banking;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Integrations;
using Meridian.Storage.MoneyMarket;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Maintenance;
using Meridian.Storage.Policies;
using Meridian.Storage.Query;
using Meridian.Storage.SecurityMaster;
using Meridian.Storage.Services;
using Meridian.Workflow.EnvironmentDesign;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meridian.Application.Composition.Features;

/// <summary>
/// Registers storage and data persistence services.
/// </summary>
internal sealed class StorageFeatureRegistration : IServiceFeatureRegistration
{
    public IServiceCollection Register(IServiceCollection services, CompositionOptions options)
    {
        services.TryAddSingleton<IAtomicFileWriter, AtomicFileWriterAdapter>();
        // Unified persistence config must resolve before any per-domain in-memory-vs-Postgres
        // decision below reads the per-domain variables.
        var configuration = options.Configuration is null
            ? CompositionConfiguration.Resolve(services)
            : new CompositionConfiguration(options.Configuration);
        services.TryAddSingleton(configuration);
        if (configuration.UsesEnvironment)
        {
            MeridianDatabaseEnvironment.ApplyUnifiedDatabaseUrl();
            SecurityMasterStartup.EnsureEnvironmentDefaults();
            AssetOperationsStartup.EnsureEnvironmentDefaults();
            DirectLendingStartup.EnsureEnvironmentDefaults();
            LedgerStartup.EnsureEnvironmentDefaults();
        }

        var securityMasterOptions = CreateSecurityMasterOptions(configuration);
        var assetOperationsOptions = CreateAssetOperationsOptions(configuration);
        var directLendingOptions = CreateDirectLendingOptions(configuration);
        var ledgerOptions = CreateLedgerOptions(configuration,
            ProductionServiceRegistrationPolicy.IsProductionComposition(services),
            runsFullAuditChecks: options.EnableProcessWideHostedServices);

        services.TryAddSingleton<ISecurityValidationSnapshotStore, FileSecurityValidationSnapshotStore>();
        services.TryAddSingleton<FileBondExerciseNoticeStore>();
        services.TryAddSingleton<Meridian.Contracts.CashFlows.IBondExerciseNoticeStore>(sp => sp.GetRequiredService<FileBondExerciseNoticeStore>());
        services.TryAddSingleton<Meridian.Contracts.CashFlows.IExerciseNoticeVerifier>(sp => sp.GetRequiredService<FileBondExerciseNoticeStore>());
        services.TryAddScoped<Meridian.Contracts.CashFlows.IContractualCashFlowPreviewService, ContractualCashFlowPreviewService>();
        services.TryAddScoped<Meridian.Application.SecurityMaster.CashFlow.IFinancialArrangementWorkbenchService, Meridian.Application.SecurityMaster.CashFlow.FinancialArrangementWorkbenchService>();
        // Review B1: read-only shadow comparison of the legacy and contractual cash-flow engines.
        services.TryAddScoped<Meridian.Application.SecurityMaster.CashFlow.CashFlowEngineShadowComparer>();
        services.TryAddSingleton<Meridian.Contracts.CashFlows.IContractualCashFlowRunStore, FileContractualCashFlowRunStore>();
        services.TryAddSingleton<ISecurityValidationGateService, SecurityValidationGateService>();
        services.TryAddSingleton<DatabaseMigrationReadinessReceipt>();
        services.TryAddSingleton(sp => new LocalTenantMigrationGate(
            sp.GetService<TenantScopeEnforcementOptions>() ?? TenantScopeEnforcementOptions.FailClosed));
        services.AddStatementReconciliationServices();
        // Business-day calendars for declared schedule conventions (ADR-025): files under <dataRoot>/calendars,
        // loaded once at host start; an unknown id never falls back to weekends only. The same extension
        // logs the terms capability line; the WPF desktop calls it from its own composition root.
        services.AddSecurityMasterTermsCapability(static sp => sp.GetRequiredService<StorageOptions>().RootPath);

        // StorageOptions - configured from AppConfig or defaults
        services.AddSingleton<StorageOptions>(sp =>
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            var config = configStore.Load();
            var compressionEnabled = config.Compress;
            var dataRoot = configStore.GetDataRoot(config);

            return config.Storage?.ToStorageOptions(dataRoot, compressionEnabled)
                ?? StorageProfilePresets.CreateFromProfile(null, dataRoot, compressionEnabled);
        });
        services.TryAddSingleton<IProviderIntegrationManifestStore>(sp =>
            new FileProviderIntegrationManifestStore(sp.GetRequiredService<StorageOptions>().RootPath));
        // Declarative connectors retain configuration revisions and acquisition receipts beside the
        // data root; the provider factory resolves this runtime, so every activated instance records evidence.
        services.TryAddSingleton<IDeclarativeConnectorEvidenceStore>(sp =>
            new FileDeclarativeConnectorEvidenceStore(sp.GetRequiredService<StorageOptions>().RootPath));
        // Instances with InstrumentSource=securityMaster load provider-symbol windows from Security
        // Master when the host has it; without it they are refused at activation, never guessed.
        services.TryAddSingleton(sp => new DeclarativeConnectorRuntime(
            evidence: sp.GetRequiredService<IDeclarativeConnectorEvidenceStore>(),
            instrumentWindows: sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityIdentityQueryService>() is { } securities
                ? new SecurityMasterInstrumentWindowSource(securities)
                : null));
        services.TryAddSingleton(sp => new DeclarativeConnectorCatalogService(
            sp.GetRequiredService<DeclarativeConnectorRuntime>(), sp.GetRequiredService<IDeclarativeConnectorEvidenceStore>()));
        services.TryAddSingleton<ProviderIntegrationTemplateCatalog>();
        services.TryAddSingleton<ProviderIntegrationDryRunService>();
        services.TryAddSingleton<IProviderIntegrationHttpTransport>(sp =>
            new ProviderIntegrationHttpClientTransport(
                ProviderIntegrationHttpClientTransport.CreateHttpClient(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProviderIntegrationHttpClientTransport>>()));
        services.TryAddSingleton<IProviderIntegrationSecretSource, EnvironmentProviderIntegrationSecretSource>();
        services.TryAddSingleton<ProviderIntegrationRestDryRunService>();
        services.TryAddSingleton<ProviderIntegrationOpenApiImportService>();
        services.TryAddSingleton<ProviderIntegrationSetupService>();
        services.TryAddSingleton<ProviderIntegrationActivationReadinessService>();
        services.TryAddSingleton<ProviderIntegrationActivationService>();
        services.TryAddSingleton<ProviderIntegrationMonitoringService>();
        services.TryAddSingleton<ProviderIntegrationSyncPlanningService>();
        services.TryAddSingleton<ProviderIntegrationSyncOrchestrationService>();
        services.TryAddSingleton<ProviderIntegrationSchemaDriftService>();
        services.TryAddSingleton<ProviderIntegrationStagingReviewService>();
        services.TryAddSingleton<ProviderIntegrationIdentityResolutionPreviewService>();
        services.TryAddSingleton<ProviderIntegrationPromotionReadinessService>();
        services.TryAddSingleton<ProviderIntegrationReconciliationHandoffService>();
        services.TryAddSingleton<ProviderIntegrationQuarantineReviewService>();
        services.TryAddSingleton<ProviderIntegrationQuarantineReplayService>();
        services.TryAddSingleton<ProviderIntegrationActorFlagService>();
        if (configuration.IsConfigured("MERIDIAN_SCOPED_ACCESS_CONNECTION_STRING"))
        {
            services.TryAddSingleton(new ScopedAccessStoreOptions
            {
                ConnectionString = configuration.GetConnectionString("MERIDIAN_SCOPED_ACCESS_CONNECTION_STRING")!,
                Schema = configuration["MERIDIAN_SCOPED_ACCESS_SCHEMA"] ?? "identity_access"
            });
            services.TryAddSingleton<PostgresScopedAccessAssignmentStore>(sp =>
                new PostgresScopedAccessAssignmentStore(sp.GetRequiredService<ScopedAccessStoreOptions>()));
            services.TryAddSingleton<IScopedAccessAssignmentStore>(sp =>
                sp.GetRequiredService<PostgresScopedAccessAssignmentStore>());
            if (options.EnableProcessWideHostedServices)
            {
                services.TryAddEnumerable(
                    ServiceDescriptor.Singleton<IHostedService, ScopedAccessAssignmentStoreMigrationHostedService>());
            }
        }
        else
        {
            services.TryAddSingleton<IScopedAccessAssignmentStore>(sp =>
            {
                var storageOptions = sp.GetRequiredService<StorageOptions>();
                var persistencePath = Path.Combine(storageOptions.RootPath, "governance", "user-access-assignments.json");
                return new FileScopedAccessAssignmentStore(
                    persistencePath,
                    sp.GetService<ILogger<FileScopedAccessAssignmentStore>>());
            });
        }
        services.TryAddSingleton<IAccessScopeLineageProvider, FundStructureAccessScopeLineageProvider>();
        services.TryAddSingleton<ScopedAccessService>();
        services.TryAddSingleton<IScopedAccessAssignmentService>(sp => sp.GetRequiredService<ScopedAccessService>());
        services.TryAddSingleton<IScopedAuthorizationService>(sp => sp.GetRequiredService<ScopedAccessService>());
        // Registered before the profile governance service so its composed constructor, which reads
        // the effective independent-approver requirement, is the one the container selects.
        services.AddSecurityMasterGovernanceRequirements();
        services.TryAddSingleton<ISecurityAssetProfileGovernanceService, SecurityAssetProfileGovernanceService>();
        services.TryAddSingleton<ISecurityAssetProfileCatalog>(sp => sp.GetRequiredService<ISecurityAssetProfileGovernanceService>());
        services.TryAddSingleton(sp => AssetClassValidatorRegistry.CreateDefault(sp.GetRequiredService<ISecurityAssetProfileCatalog>()));

        // Source registry for data source tracking
        services.AddSingleton<ISourceRegistry>(sp =>
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            var config = configStore.Load();
            return new SourceRegistry(config.Sources?.PersistencePath);
        });

        // Core storage services
        services.TryAddSingleton<StorageCatalogService>(sp =>
        {
            var storageOptions = sp.GetRequiredService<StorageOptions>();
            return new StorageCatalogService(storageOptions.RootPath, storageOptions);
        });
        services.TryAddSingleton<IStorageCatalogService>(sp => sp.GetRequiredService<StorageCatalogService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, StorageCatalogInitializationHostedService>());
        services.TryAddSingleton<DuckDbQueryService>(sp => new DuckDbQueryService(
            sp.GetRequiredService<IStorageCatalogService>(),
            sp.GetRequiredService<StorageOptions>()));
        services.AddSingleton<IFileMaintenanceService, FileMaintenanceService>();
        services.AddSingleton<IQualityTrendStore, FileQualityTrendStore>();
        services.AddSingleton<IDataQualityService, DataQualityService>();
        services.TryAddSingleton<IDataQualityScoringService>(sp => new DataQualityScoringService(
            sp.GetRequiredService<StorageOptions>(),
            sp.GetRequiredService<ILogger<DataQualityScoringService>>(),
            sp.GetService<ISourceRegistry>(),
            sp.GetService<IMetadataTagService>()));
        services.TryAddSingleton<Meridian.Infrastructure.Adapters.Core.DataGapAnalyzer>(sp =>
            new Meridian.Infrastructure.Adapters.Core.DataGapAnalyzer(
                sp.GetRequiredService<StorageOptions>().RootPath));
        services.TryAddSingleton<DataQualityMonitor>(sp => new DataQualityMonitor(
            sp.GetRequiredService<Meridian.Infrastructure.Adapters.Core.DataGapAnalyzer>(),
            sp.GetRequiredService<StorageOptions>().RootPath));
        services.AddSingleton<IStorageSearchService, StorageSearchService>();
        services.AddSingleton<ITierMigrationService, TierMigrationService>();
        services.AddSingleton<IAuditChainService, AuditChainService>();
        services.AddSingleton<StorageChecksumService>(sp => new StorageChecksumService(null, sp.GetRequiredService<IAuditChainService>()));
        services.TryAddSingleton<SymbolRegistryService>(sp =>
        {
            var storageOptions = sp.GetRequiredService<StorageOptions>();
            return ProcessSymbolRegistries.ForStorageRoot(storageOptions.RootPath);
        });
        services.TryAddSingleton<ISymbolRegistryService>(sp => sp.GetRequiredService<SymbolRegistryService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SymbolRegistryInitializationHostedService>());

        // Position snapshot store — files land under {StorageRoot}/portfolios/ so the
        // LifecyclePolicyEngine governs retention automatically (ADR-002 / ADR-007).
        services.AddSingleton<IPositionSnapshotStore, JsonlPositionSnapshotStore>();

        // Posting-account registry shared by bound ledgers, and the append-only, hash-chained
        // journal store that backtests stream their books into under {StorageRoot}/ledger/journals/.
        services.TryAddSingleton<IChartOfAccounts>(StandardChartOfAccounts.Instance);
        services.TryAddSingleton<ILedgerJournalLogFactory>(sp => new FileLedgerJournalLogFactory(
            FileLedgerJournalLogFactory.DefaultRoot(sp.GetRequiredService<StorageOptions>().RootPath),
            sp.GetRequiredService<IChartOfAccounts>()));

        if (configuration.IsConfigured(LedgerStartup.ConnectionStringVariable))
        {
            services.AddSingleton(ledgerOptions);
            // Resolve posting authorities on use: the position store itself consumes the ledger.
            services.AddSingleton<Func<ISecurityMasterStore?>>(sp =>
                () => sp.GetService<ISecurityMasterStore>());
            services.AddSingleton<Func<IInstrumentPositionProjectionStore?>>(sp =>
                () => sp.GetService<IInstrumentPositionProjectionStore>());
            services.AddSingleton<Func<IConsolidationPostingAuthority?>>(sp =>
                () => sp.GetService<IConsolidationPostingAuthority>());
            services.AddSingleton<Func<Meridian.Contracts.Accounting.Lots.IBondIncomeService?>>(sp =>
                () => sp.GetService<Meridian.Contracts.Accounting.Lots.IBondIncomeService>());
            services.AddSingleton<Func<Meridian.Contracts.Accounting.Lots.IBondCouponRecognitionService?>>(sp =>
                () => sp.GetService<Meridian.Contracts.Accounting.Lots.IBondCouponRecognitionService>());
            services.AddSingleton<Func<IIntercompanyAgreementPostingAuthority?>>(sp =>
                () => sp.GetService<IIntercompanyAgreementPostingAuthority>());
            services.AddSingleton<PostgresLedgerJournalStore>();
            services.AddSingleton<ILedgerJournalStore>(sp => sp.GetRequiredService<PostgresLedgerJournalStore>());
            services.AddSingleton<ILedgerAuditCheckStore>(sp => sp.GetRequiredService<PostgresLedgerJournalStore>());
            services.TryAddSingleton(LedgerAuditCheckSchedule.Create(
                configuration.GetInt32("MERIDIAN_LEDGER_AUDIT_CHECK_INTERVAL_HOURS", LedgerAuditCheckSchedule.DefaultIntervalHours),
                configuration.GetInt32("MERIDIAN_LEDGER_AUDIT_CHECK_NEW_JOURNALS", LedgerAuditCheckSchedule.DefaultNewJournals)));
            if (options.EnableProcessWideHostedServices)
                services.AddHostedService<Meridian.Application.Accounting.LedgerAuditCheckWorker>();
            services.AddSingleton<Meridian.Contracts.Accounting.Lots.IBondCouponRecognitionStore>(sp => sp.GetRequiredService<PostgresLedgerJournalStore>());
            services.AddSingleton<IAutomatedPostingGrantStore>(sp => sp.GetRequiredService<PostgresLedgerJournalStore>());
            services.AddSingleton<IAtomicTaxLotJournalStore>(sp => sp.GetRequiredService<PostgresLedgerJournalStore>());
            services.AddSingleton<ITransactionalLedgerJournalStore>(sp => sp.GetRequiredService<PostgresLedgerJournalStore>());
            services.AddSingleton<IIntercompanyAgreementJournalValidation>(sp => sp.GetRequiredService<PostgresLedgerJournalStore>());
            services.TryAddSingleton<ILedgerSecurityEntitlementInventory>(sp => sp.GetRequiredService<PostgresLedgerJournalStore>());
            services.AddSingleton<IGovernedLedgerPostingTarget, DurableLedgerPostingTarget>();
            services.AddSingleton<PostgresAccountingConfigurationStore>();
            services.AddSingleton<Meridian.Ledger.IPrivateCapitalStore, PostgresPrivateCapitalStore>();
            services.AddSingleton<IAccountingConfigurationStore>(sp => sp.GetRequiredService<PostgresAccountingConfigurationStore>());
            services.AddSingleton<IAccountingActionAuditStore>(sp => sp.GetRequiredService<PostgresAccountingConfigurationStore>());
            services.AddSingleton<IAccountingConfigurationRevisionStore>(sp => sp.GetRequiredService<PostgresAccountingConfigurationStore>());
            services.AddSingleton<PostgresFundProfileTenancyRegistry>();
            services.AddSingleton<IFundProfileTenancyRegistry>(sp => sp.GetRequiredService<PostgresFundProfileTenancyRegistry>());
            services.AddSingleton<LedgerMigrationRunner>();
            services.TryAddSingleton<IOperationsStatusDerivationService, OperationsStatusDerivationService>();
            services.AddSingleton<PostgresOperationsContinuityStore>();
            services.AddSingleton<IOperationsContinuityRepository>(sp => sp.GetRequiredService<PostgresOperationsContinuityStore>());
            services.AddSingleton<IOperationsWorkflowAuditStore>(sp => sp.GetRequiredService<PostgresOperationsContinuityStore>());
            services.AddSingleton<IOperationsContinuityTransactionalCommitStore>(sp => sp.GetRequiredService<PostgresOperationsContinuityStore>());
            // Onboarding workspaces (and shadow-mode designations) live beside the ledger they shadow, so book
            // exclusivity is enforced by the database rather than by one process's file lease.
            services.AddSingleton<Meridian.FinancialOperations.Onboarding.IOnboardingWorkspaceStore>(sp =>
                new Meridian.FinancialOperations.Onboarding.PostgresOnboardingWorkspaceStore(
                    sp.GetRequiredService<LedgerJournalStoreOptions>()));
            // Recurring journal schedules and occurrence claims share one lease across processes and hosts
            // through the ledger database, instead of the workstation's single-filesystem-root file store.
            services.AddSingleton<Meridian.FinancialOperations.FundAdministration.IRecurringJournalStore>(sp =>
                new Meridian.FinancialOperations.FundAdministration.PostgresRecurringJournalStore(
                    sp.GetRequiredService<LedgerJournalStoreOptions>()));
            services.AddSingleton<ILedgerBookService>(sp =>
                new PostgresLedgerBookService(
                    sp.GetRequiredService<ILedgerJournalStore>(),
                    sp.GetService<IOperatorInboxService>(),
                    sp.GetService<IConsolidationBookPolicyValidator>()));
        }

        // Analysis export service for data export operations
        // Exports that name an intended use are checked against the usage rights operators declare
        // for acquisition routing (Backfill.SourceDeclarations and declarative connector permittedUses).
        services.TryAddSingleton<IExportEntitlementCatalog>(sp =>
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            return new ConfiguredExportEntitlementCatalog(() => configStore.Load().Backfill);
        });
        services.AddSingleton<AnalysisExportService>(sp =>
        {
            var storageOptions = sp.GetRequiredService<StorageOptions>();
            return new AnalysisExportService(storageOptions, sp.GetService<IExportEntitlementCatalog>());
        });

        services.AddSingleton<RateLimiter>(sp => new RateLimiter(5, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(0.5)));
        services.TryAddSingleton<IEdgarReferenceDataStore, FileEdgarReferenceDataStore>();
        services.TryAddSingleton<IEdgarReferenceDataProvider, EdgarReferenceDataProvider>();
        services.TryAddSingleton<IEdgarIngestOrchestrator, EdgarIngestOrchestrator>();

        if (configuration.IsConfigured(SecurityMasterStartup.ConnectionStringVariable))
        {
            services.AddSingleton(securityMasterOptions);
            services.AddSingleton<IValidateOptions<SecurityMasterOptions>, SecurityMasterOptionsValidator>();
            services.AddSingleton<ISecurityMasterEventStore, PostgresSecurityMasterEventStore>();
            services.AddSingleton<ICorporateActionOperationsStore, PostgresCorporateActionOperationsStore>();
            services.TryAddSingleton<ICorporateActionCashDividendAccountingStore>(sp =>
                (ICorporateActionCashDividendAccountingStore)sp.GetRequiredService<ICorporateActionOperationsStore>());
            services.TryAddSingleton<ICorporateActionCashDividendEligibilityResolver>(sp =>
                new CorporateActionCashDividendEligibilityResolver(
                    sp.GetService<ILedgerJournalStore>() as ILedgerSecurityEntitlementInventory,
                    sp.GetService<IInstrumentPositionProjectionStore>(),
                    sp.GetService<ISecurityMasterStore>(),
                    sp.GetService<ICorporateActionOperationsStore>(),
                    sp.GetService<IAccountingConfigurationService>(),
                    sp.GetService<ICorporateActionCashDividendReconciliationSupport>(),
                    sp.GetService<ISecurityCorporateActionsQueryService>(),
                    sp.GetService<ICorporateActionCashDividendAccountingStore>()));
            services.AddSingleton<ICorporateActionOperationsService>(sp => new CorporateActionOperationsService(
                sp.GetRequiredService<ICorporateActionOperationsStore>(),
                sp.GetRequiredService<ISecurityMasterEventStore>(),
                sp.GetRequiredService<ISecurityMasterStore>(),
                sp.GetRequiredService<ICorporateActionRestatementTrigger>(),
                // Resolved optionally on purpose: the scope authority is composed only where the
                // holdings and tenancy stores exist, and acceptance fails closed without it.
                sp.GetService<ICorporateActionScopeFanOutGate>()));
            services.AddSingleton<CorporateActionCaseAccountingService>(sp => new CorporateActionCaseAccountingService(
                sp.GetRequiredService<ICorporateActionOperationsStore>(),
                // Resolved optionally on purpose: the accounting lane fails closed with a typed
                // persistence-unavailable refusal when the spine store, spine posting authority,
                // or ledger book/period authority is not composed.
                sp.GetService<IAssetAccountingEventProjectionStore>(),
                sp.GetService<IAccountingPostingCandidatePostService>(),
                sp.GetService<ILedgerBookService>(),
                sp.GetService<ICorporateActionCashDividendAccountingStore>(),
                sp.GetService<ICorporateActionCashDividendEligibilityResolver>()));
            services.AddSingleton<ICorporateActionCaseAccountingService>(sp =>
                sp.GetRequiredService<CorporateActionCaseAccountingService>());
            services.AddSingleton<ICorporateActionCashDividendAccountingService>(sp =>
                sp.GetRequiredService<CorporateActionCaseAccountingService>());
            services.AddSingleton<ISecurityMasterSnapshotStore, PostgresSecurityMasterSnapshotStore>();
            services.AddSingleton<ISecurityMasterStore, PostgresSecurityMasterStore>();
            // Read-only view of the identifier history the projection store appends (migration 062).
            services.AddSingleton<ISecurityIdentifierHistoryStore, PostgresSecurityMasterStore>();
            services.AddSingleton<ISecurityUnderlyingGraphStore, PostgresSecurityUnderlyingGraphStore>();
            services.AddSingleton<IOtcContractStore, PostgresOtcContractStore>();
            services.AddSingleton<IOtcCollateralStore, PostgresOtcCollateralStore>();
            services.AddSingleton<IBondReferenceProjectionStore, PostgresBondReferenceProjectionStore>();
            services.AddSingleton<IOptionReferenceProjectionStore, PostgresOptionReferenceProjectionStore>();
            services.AddSingleton<IEquityReferenceProjectionStore, PostgresEquityReferenceProjectionStore>();
            services.AddSingleton<IFutureReferenceProjectionStore, PostgresFutureReferenceProjectionStore>();
            services.AddSingleton<IFxSpotReferenceProjectionStore, PostgresFxSpotReferenceProjectionStore>();
            services.AddSingleton<ISwapReferenceProjectionStore, PostgresSwapReferenceProjectionStore>();
            services.AddSingleton<ICommodityReferenceProjectionStore, PostgresCommodityReferenceProjectionStore>();
            services.AddSingleton<ICryptoReferenceProjectionStore, PostgresCryptoReferenceProjectionStore>();
            services.AddSingleton<IDepositReferenceProjectionStore, PostgresDepositReferenceProjectionStore>();
            services.AddSingleton<IMoneyMarketFundReferenceProjectionStore, PostgresMoneyMarketFundReferenceProjectionStore>();
            services.AddSingleton<ICertificateOfDepositReferenceProjectionStore, PostgresCertificateOfDepositReferenceProjectionStore>();
            services.AddSingleton<IDirectLoanReferenceProjectionStore, PostgresDirectLoanReferenceProjectionStore>();
            services.AddSingleton<IStructuredCreditReferenceProjectionStore, PostgresStructuredCreditReferenceProjectionStore>();
            // The descriptor-driven read for every registry class, gated on the security's current
            // asset class; served at /api/security-master/projections/{assetClass}/{securityId}.
            services.AddSingleton<IRegistryProjectionReadService, RegistryProjectionReadService>();
            services.AddSingleton<ICustomAssetProfileFieldProjectionStore, PostgresCustomAssetProfileFieldProjectionStore>();
            services.AddSingleton<IOperatorOverridesStore, PostgresOperatorOverridesStore>();
            services.AddSingleton<ISecurityFieldProvenanceStore, PostgresSecurityFieldProvenanceStore>();
            services.AddSingleton<ISecurityMasterCanonicalWriteScope, PostgresSecurityMasterCanonicalWriteScope>();
            services.AddSingleton<ISecurityGovernanceEventReader, PostgresSecurityGovernanceEventLog>();
            services.AddSingleton<SecurityMasterMigrationRunner>();
            services.AddSingleton<SecurityMasterAggregateRebuilder>();
            // One node identity per service graph (not per process): the store stamps it on the
            // projection-change notifications it emits, and this graph's listener ignores only its
            // own writes, so another container in the same process still refreshes its cache.
            services.AddSingleton(_ => SecurityMasterNodeIdentity.CreateNew());
            services.AddSingleton<SecurityMasterProjectionCache>();
            // Full composition registers symbol management after storage. Minimal utility hosts
            // omit that feature and must still resolve/start the projection services, whose seeder
            // is optional. An explicitly supplied registry also enables seeding in a minimal host.
            if (options.EnableSymbolManagement
                || services.Any(descriptor => descriptor.ServiceType == typeof(Meridian.Contracts.Catalog.ICanonicalSymbolRegistry)))
            {
                services.AddSingleton<SecurityMasterCanonicalSymbolSeedService>();
                services.AddSingleton<Meridian.DataIntegration.Canonicalization.ICanonicalSecurityIdLookup>(
                    sp => sp.GetRequiredService<SecurityMasterCanonicalSymbolSeedService>());
            }
            services.AddSingleton<SecurityMasterProjectionService>();
            services.AddSingleton<SecurityMasterRebuildOrchestrator>();
            services.AddSingleton<IUflProjectionRebuilder, UflProjectionRebuilder>();
            // Re-serializes retained snapshots through the replay decoder (ADR-024 amendment 2026-11-13, after migration 068).
            services.AddSingleton<ISecurityMasterSnapshotRegenerationService, SecurityMasterSnapshotRegenerationService>();
            // Review A2: held ingest amendments survive restarts on the PostgreSQL composition.
            services.AddSingleton<ISecurityMasterHeldAmendmentStore, PostgresSecurityMasterHeldAmendmentStore>();
            // Review A4/P4: gap-safe change outbox written with every economic event append.
            services.AddSingleton<ISecurityMasterChangeOutbox, PostgresSecurityMasterChangeOutbox>();
            // Review C1: survivorship redirects followed by identifier resolution.
            services.AddSingleton<ISecurityMasterRedirectStore, PostgresSecurityMasterRedirectStore>();
            // ADR-033 entity master: its own schema and migration set on the Security Master database.
            services.AddSingleton(new Meridian.Storage.EntityMaster.EntityMasterOptions
            {
                ConnectionString = securityMasterOptions.ConnectionString
            });
            services.AddSingleton<Meridian.Contracts.EntityMaster.IEntityMasterStore, Meridian.Storage.EntityMaster.PostgresEntityMasterStore>();
            // Review D2: deployment-global Security Master exception cases.
            services.AddSingleton<ISecurityMasterExceptionCaseStore, PostgresSecurityMasterExceptionCaseStore>();
            // Review C3: append-only pool-factor observations.
            services.AddSingleton<ISecurityFactorObservationStore, PostgresSecurityFactorObservationStore>();
            services.AddSingleton<SecurityMasterMergeService>();
            services.AddSingleton<ISecurityMasterService, SecurityMasterService>();
            // Three typed write paths over one service: ISecurityMasterService is the operator-direct path
            // (refused while governed term amendments are required, by setting or by the Institutional profile), ISecurityMasterAmender
            // the system-ingest path, and IGovernedPublicationAmender the approved-revision publication path.
            services.AddSingleton<ISecurityMasterAmender>(sp => (ISecurityMasterAmender)sp.GetRequiredService<ISecurityMasterService>());
            services.AddSingleton<IGovernedPublicationAmender>(sp => (IGovernedPublicationAmender)sp.GetRequiredService<ISecurityMasterService>());
            services.AddSingleton<SecurityMasterQueryService>();
            services.AddSingleton<ISecurityMasterQueryService>(sp => sp.GetRequiredService<SecurityMasterQueryService>());
            services.AddSingleton<ISecurityMasterCorporateActionCommandService, SecurityMasterCorporateActionCommandService>();
            services.AddSingleton<ISecurityValidationService, SecurityValidationService>();
            services.AddSingleton<ICorporateActionCommandService, CorporateActionCommandService>();
            // Period-aware supersede routing: singleton over IServiceScopeFactory because the
            // workstation restatement stack it consumes is scoped; hosts without that stack
            // degrade to no proposal at call time.
            services.AddSingleton<ICorporateActionRestatementTrigger, CorporateActionSupersedeRestatementTrigger>();
            services.AddSingleton<IBondReferenceService, BondProjectionService>();
            services.AddSingleton<IOptionReferenceService, OptionProjectionService>();
            services.AddSingleton<IOptionChainImportService>(sp => (OptionProjectionService)sp.GetRequiredService<IOptionReferenceService>());
            services.AddSingleton<IEquityReferenceService, EquityProjectionService>();
            services.AddSingleton<IFutureReferenceService, FutureProjectionService>();
            services.AddSingleton<IFxSpotReferenceService, FxSpotProjectionService>();
            services.AddSingleton<ISwapReferenceService, SwapProjectionService>();
            services.AddSingleton<ICommodityReferenceService, CommodityProjectionService>();
            services.AddSingleton<ICryptoReferenceService, CryptoProjectionService>();
            services.AddSingleton<IDepositReferenceService, DepositProjectionService>();
            services.AddSingleton<IMoneyMarketFundReferenceService, MoneyMarketFundProjectionService>();
            services.AddSingleton<ICertificateOfDepositReferenceService, CertificateOfDepositProjectionService>();
            services.AddSingleton<IDirectLoanReferenceService, DirectLoanProjectionService>();
            services.AddSingleton<IStructuredCreditReferenceService, StructuredCreditProjectionService>();
            // Keep a caller-supplied resolver.
            if (!services.Any(descriptor => descriptor.ServiceType == typeof(Meridian.Contracts.SecurityMaster.ISecurityResolver)))
            {
                services.AddSingleton<SecurityResolver>();
                services.AddSingleton<Meridian.Contracts.SecurityMaster.ISecurityResolver>(sp =>
                    sp.GetRequiredService<SecurityResolver>());
            }
            services.AddHostedService<SecurityMasterProjectionWarmupService>();
            services.AddSingleton<SecurityMasterProjectionChangeHandler>();
            if (securityMasterOptions.ProjectionCacheNotificationsEnabled)
            {
                // Cross-node cache coherence: LISTEN for projection writes committed elsewhere.
                services.AddHostedService<SecurityMasterProjectionChangeListener>();
            }
            if (options.EnableHttpClientFactory)
            {
                services.AddSingleton<IPolygonCorporateActionFetcher, PolygonCorporateActionFetcher>();
                services.AddSingleton<PolygonCorporateActionFetcher>(
                    sp => (PolygonCorporateActionFetcher)sp.GetRequiredService<IPolygonCorporateActionFetcher>());
                if (options.EnableProcessWideHostedServices)
                {
                    services.AddHostedService<PolygonCorporateActionFetcher>(
                        sp => sp.GetRequiredService<PolygonCorporateActionFetcher>());
                }
            }
            services.AddSingleton<ITradingParametersBackfillService, TradingParametersBackfillService>();

            // Security Master bulk import services
            services.AddSingleton<SecurityMasterCsvParser>();
            services.AddSingleton<ISecurityMasterImportService, SecurityMasterImportService>();
            // Review Priority 3: the dry run validates create rows as the create itself would.
            services.AddSingleton<ISecurityMasterCreateValidator>(sp => new SecurityMasterCreateValidator(
                (SecurityMasterService)sp.GetRequiredService<ISecurityMasterService>(),
                sp.GetService<Meridian.Application.SecurityMaster.Validation.ISecurityValidationService>()));
            services.AddSingleton<SecurityMasterImportPlanner>();
            services.AddSingleton<SecurityMasterExchangeExporter>();
            services.AddSingleton<SecurityMasterExchangeReconciler>();
            services.AddSingleton<SecurityMasterExchangeReviewer>();
            // ADR-034 bitemporal term reads.
            services.AddSingleton<SecurityMasterValidTimeQuery>();
            services.AddSingleton<Meridian.Contracts.SecurityMaster.ISecurityTermsValidTimeReader>(
                sp => sp.GetRequiredService<SecurityMasterValidTimeQuery>());
            services.AddSingleton<ISecurityMasterIngestStatusService>(sp => (ISecurityMasterIngestStatusService)sp.GetRequiredService<ISecurityMasterImportService>());

            // The composed migrate-on-read pipeline (v0 stamping + cross-family economic-terms v2 -> v1 flattening)
            // for callers that resolve upcasters through the ISchemaUpcaster<T> seam; nothing in this composition
            // resolves it today. The projection store derives schema_version from the stored blob
            // (PostgresSecurityMasterStore.UpsertProjectionAsync) and readers call SecurityAssetSpecificTermsUpcasterChain
            // directly. Per-class terms-version upgrades belong to SecurityAssetClassTermsUpgrader, not this pipeline.
            services.AddSingleton<
                Meridian.Contracts.Schema.ISchemaUpcaster<Meridian.Contracts.SecurityMaster.SecurityAssetSpecificTerms>,
                Meridian.Contracts.SecurityMaster.SecurityAssetSpecificTermsUpcasterPipeline>();

            // Durable audit/versioning spine: the golden-record conflict store and the governed
            // revision-lifecycle store are Postgres-backed so resolutions and approval state survive
            // process recycles and are consistent across instances.
            services.AddSingleton<ISecurityMasterConflictService, PostgresSecurityMasterConflictService>();
            services.AddSingleton<ISecurityMasterRevisionStore, PostgresSecurityMasterRevisionStore>();

            // Reference-data governance extensions: pricing hierarchy, cash flow, entitlements, data quality
            services.AddSingleton<ISecurityMasterPricingStore, PostgresSecurityMasterPricingStore>();
            services.AddSingleton<ISecurityMasterCashFlowStore, PostgresSecurityMasterCashFlowStore>();
            services.AddSingleton<IDataVendorEntitlementStore, PostgresDataVendorEntitlementStore>();
            services.AddSingleton<ISecurityMasterQualityReportStore, PostgresSecurityMasterQualityReportStore>();
            services.AddSingleton<ISecurityMasterPricingService, SecurityMasterPricingService>();
            services.AddSingleton<ISecurityMasterAmortizationLedgerBridge, SecurityMasterAmortizationLedgerBridge>();
            // Stored, versioned curves (migrations 052/053) feed floating-leg projection and the
            // valuation seam; both models dispatch on the catalog's DefaultValuationModel fact.
            services.AddSingleton<ISecurityCurveStore, PostgresSecurityCurveStore>();
            services.AddSingleton<ISecurityForwardCurveProvider, StoredSecurityForwardCurveProvider>();
            // OTC exposure: the observed-price mark is the default valuation source; a host that
            // registers its own IOtcContractValuationSource first keeps it.
            services.TryAddSingleton<IOtcContractValuationSource, Meridian.Application.SecurityMaster.Otc.PricingStoreOtcContractValuationSource>();
            services.AddSingleton<IOtcExposureService, Meridian.Application.SecurityMaster.Otc.OtcExposureService>();
            services.AddSingleton<ISecurityMasterCashFlowService, SecurityMasterCashFlowService>();
            services.AddSingleton<ISecurityValuationModel, QuotedPriceValuationModel>();
            services.AddSingleton<ISecurityValuationModel, DiscountedCashFlowValuationModel>();
            services.AddSingleton<ISecurityValuationService, SecurityValuationService>();
            services.AddSingleton<IDataVendorEntitlementService, DataVendorEntitlementService>();
            services.AddSingleton<ISecurityMasterDataQualityService, SecurityMasterDataQualityService>();
            services.AddSingleton<ISecurityMasterStructuredCreditReclassificationService, SecurityMasterStructuredCreditReclassificationService>();
            services.AddSingleton<ISecurityMasterClassificationDriftReportService, SecurityMasterClassificationDriftReportService>();
            services.AddSingleton<ISecurityMasterProfilePromotionService, SecurityMasterProfilePromotionService>();

            // Coverage sweep: symbols active in platform surfaces but missing from the master
            // feed RC001 RefreshControl violations, which the exception-casework loop cases.
            // Draft proposals let the operator master a flagged gap from a pre-filled record.
            services.AddSingleton<ISecurityCoverageSymbolSource, ConfiguredSymbolCoverageSource>();
            services.AddSingleton<ISecurityCoverageSymbolSource>(sp =>
                new CanonicalRegistryCoverageSource(sp.GetService<Meridian.Contracts.Catalog.ICanonicalSymbolRegistry>()));
            services.AddSingleton<SecurityMasterDraftProposalService>(sp =>
                new SecurityMasterDraftProposalService(
                    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SecurityMasterDraftProposalService>>(),
                    sp.GetService<Meridian.Infrastructure.Adapters.Core.SymbolResolution.ISymbolResolver>()));

            // Symbology lineage: ticker changes recorded as first-class amend events, and
            // era-correct per-chunk symbol resolution for rename-spanning backfills.
            services.AddSingleton<SecurityMasterTickerChangeService>();
            services.AddSingleton<Meridian.Contracts.SecurityMaster.IHistoricalSymbolTimelineResolver, SecurityMasterHistoricalSymbolTimelineResolver>();

            // Corporate-action ingest: fan-out, consensus scoring, staged apply, and the
            // durable proposal inbox polled by the workbench.
            services.AddSingleton<CorporateActionIngestOrchestrator>();
        }

        if (configuration.IsConfigured(AssetOperationsStartup.ConnectionStringVariable))
        {
            services.AddSingleton(assetOperationsOptions);
            services.AddSingleton<AssetOperationsMigrationRunner>();
            services.AddSingleton<PostgresAssetOperationsProjectionStore>();
            services.AddSingleton<IAssetOperationsProjectionStore>(sp =>
                sp.GetRequiredService<PostgresAssetOperationsProjectionStore>());
            services.AddSingleton<IInstrumentPositionProjectionStore>(sp =>
                sp.GetRequiredService<PostgresAssetOperationsProjectionStore>());
            services.AddSingleton<IAssetAccountingEventProjectionStore>(sp =>
                sp.GetRequiredService<PostgresAssetOperationsProjectionStore>());
        }

        // Register null/stub implementations as fallbacks when Security Master is not configured.
        // These ensure that ASP.NET Core Minimal API routing initialises correctly (unregistered
        // service parameters cause startup crashes) while returning sensible empty / error responses.
        services.TryAddSingleton<ISecurityMasterQueryService, NullSecurityMasterQueryService>();
        services.AddSecurityMasterContractAdapters();
        services.TryAddSingleton<Meridian.Contracts.SecurityMaster.ISecurityMasterService, NullSecurityMasterService>();
        services.TryAddSingleton<ISecurityMasterCorporateActionCommandService, NullSecurityMasterCorporateActionCommandService>();
        services.TryAddSingleton<IBondReferenceService, NullBondReferenceService>();
        // Opt-in per request (independentCheck=true); never changes or blocks the Meridian figures.
        services.TryAddSingleton<IBondPricingIndependentCheck, Meridian.Instruments.FixedIncome.Verification.QlNetBondPricingCheck>();
        services.TryAddSingleton<IBondScheduleIndependentCheck, Meridian.Instruments.FixedIncome.Verification.QlNetBondScheduleCheck>();
        services.TryAddSingleton<IBondAnalyticsService, BondAnalyticsService>();
        services.TryAddSingleton<IBondObservedFixingStore, FileBondObservedFixingStore>();
        services.TryAddSingleton<IBondSettlementConsiderationService, BondSettlementConsiderationService>();
        services.TryAddSingleton<FileBondCalculationPolicy>(sp => new FileBondCalculationPolicy(
            Path.Combine(sp.GetRequiredService<StorageOptions>().RootPath, "bonds", "cutover.json"),
            sp.GetService<IBusinessDayCalendarSource>()));
        services.TryAddSingleton<IBondCalculationPolicy>(sp => sp.GetRequiredService<FileBondCalculationPolicy>());
        services.TryAddSingleton<ISecurityCashFlowReceiptStore>(sp => new FileSecurityCashFlowReceiptStore(
            Path.Combine(sp.GetRequiredService<StorageOptions>().RootPath, "bonds", "calculations")));
        services.TryAddSingleton<IBondMigrationService>(sp =>
            sp.GetService<ISecurityMasterStore>() is { } store
                ? new BondMigrationService(store, sp.GetRequiredService<ISecurityMasterCashFlowService>(),
                    sp.GetRequiredService<FileBondCalculationPolicy>(), sp.GetService<IBusinessDayCalendarSource>())
                : new UnavailableBondMigrationService());
        services.TryAddSingleton<IOptionReferenceService, NullOptionReferenceService>();
        services.TryAddSingleton<IOptionChainImportService, NullOptionChainImportService>();
        services.TryAddSingleton<IEquityReferenceService, NullEquityReferenceService>();
        services.TryAddSingleton<IFutureReferenceService, NullFutureReferenceService>();
        services.TryAddSingleton<IFxSpotReferenceService, NullFxSpotReferenceService>();
        services.TryAddSingleton<ISwapReferenceService, NullSwapReferenceService>();
        services.TryAddSingleton<ICommodityReferenceService, NullCommodityReferenceService>();
        services.TryAddSingleton<ICryptoReferenceService, NullCryptoReferenceService>();
        services.TryAddSingleton<IDepositReferenceService, NullDepositReferenceService>();
        services.TryAddSingleton<IMoneyMarketFundReferenceService, NullMoneyMarketFundReferenceService>();
        services.TryAddSingleton<ICertificateOfDepositReferenceService, NullCertificateOfDepositReferenceService>();
        services.TryAddSingleton<IDirectLoanReferenceService, NullDirectLoanReferenceService>();
        services.TryAddSingleton<IStructuredCreditReferenceService, NullStructuredCreditReferenceService>();
        services.TryAddSingleton<ISecurityMasterAmender, NullSecurityMasterService>();
        services.TryAddSingleton<IGovernedPublicationAmender, NullSecurityMasterService>();
        // The governance requirements seam and the governed-amendment policy SecurityMasterService
        // enforces on its operator-direct path. Idempotent (also registered above); in hosts that
        // never bind the section it reads the code defaults, under which direct amendments stay
        // permitted unless the host is a production composition.
        services.AddSecurityMasterGovernanceRequirements();
        services.TryAddSingleton<ISecurityMasterConflictService, NullSecurityMasterConflictService>();
        services.TryAddSingleton<ISecurityMasterImportService, NullSecurityMasterImportService>();
        services.TryAddSingleton<ISecurityMasterIngestStatusService>(sp => (ISecurityMasterIngestStatusService)sp.GetRequiredService<ISecurityMasterImportService>());
        services.TryAddSingleton<ISecurityValidationService, NullSecurityValidationService>();
        services.TryAddSingleton<ICorporateActionCommandService, NullCorporateActionCommandService>();
        services.TryAddSingleton<ICorporateActionOperationsService, NullCorporateActionOperationsService>();
        services.TryAddSingleton<ICorporateActionCaseAccountingService, NullCorporateActionCaseAccountingService>();
        services.TryAddSingleton<ICorporateActionRestatementTrigger, NullCorporateActionRestatementTrigger>();
        services.TryAddSingleton<ISecurityMasterEventStore, NullSecurityMasterEventStore>();
        services.TryAddSingleton<IOperatorOverridesStore, NullOperatorOverridesStore>();
        services.TryAddSingleton<ISecurityFieldProvenanceStore, NullSecurityFieldProvenanceStore>();
        services.TryAddSingleton<ISecurityMasterPricingService, NullSecurityMasterPricingService>();
        services.TryAddSingleton<ISecurityMasterCashFlowService, NullSecurityMasterCashFlowService>();
        services.TryAddSingleton<IDataVendorEntitlementService, NullDataVendorEntitlementService>();
        services.TryAddSingleton<ISecurityMasterDataQualityService, NullSecurityMasterDataQualityService>();
        services.TryAddSingleton<ISecurityMasterStructuredCreditReclassificationService, NullSecurityMasterStructuredCreditReclassificationService>();
        services.TryAddSingleton<ISecurityMasterClassificationDriftReportService, NullSecurityMasterClassificationDriftReportService>();
        services.TryAddSingleton<ISecurityMasterProfilePromotionService, NullSecurityMasterProfilePromotionService>();
        services.TryAddSingleton<IUflProjectionRebuilder, NullUflProjectionRebuilder>();
        services.TryAddSingleton<ISecurityMasterSnapshotRegenerationService, NullSecurityMasterSnapshotRegenerationService>();
        // Passport Workbench conflict-authority policy is storage-independent (pure precedence logic).
        services.TryAddSingleton<ISecurityMasterConflictAuthorityPolicy, SecurityMasterConflictAuthorityPolicy>();
        // Golden-record write admission (review A2): per-source precedence from the same workbench
        // ladder. With no ladder configured nothing is held, so behavior is unchanged by default.
        services.AddOptions<SecurityMasterWorkbenchOptions>();
        services.TryAddSingleton<ISecurityMasterSourceAdmissionPolicy, SourcePrecedenceAdmissionPolicy>();
        services.TryAddSingleton<ISecurityMasterHeldAmendmentStore, InMemorySecurityMasterHeldAmendmentStore>();
        services.TryAddSingleton<ISecurityMasterRedirectStore, InMemorySecurityMasterRedirectStore>();
        services.TryAddSingleton<Meridian.Contracts.EntityMaster.IEntityMasterStore, Meridian.Storage.EntityMaster.InMemoryEntityMasterStore>();
        // ADR-033 stage 1: OTC counterparties link to the entity master by LEI, and exposure groups by ultimate parent.
        services.TryAddSingleton<Meridian.Application.EntityMaster.OtcCounterpartyEntityLinker>();
        services.TryAddSingleton(sp => new Meridian.Application.EntityMaster.CounterpartyConcentrationService(
            sp.GetService<IOtcContractStore>(),
            sp.GetService<IOtcCollateralStore>(),
            sp.GetService<Meridian.Contracts.EntityMaster.IEntityMasterStore>()));
        services.TryAddSingleton<ISecurityMasterExceptionCaseStore, InMemorySecurityMasterExceptionCaseStore>();
        services.TryAddSingleton<SecurityMasterExceptionCaseSync>();
        services.TryAddSingleton<ISecurityFactorObservationStore, InMemorySecurityFactorObservationStore>();
        services.TryAddSingleton<SecurityFactorObservationService>();
        if (!configuration.IsConfigured(AssetOperationsStartup.ConnectionStringVariable))
        {
            services.TryAddSingleton<InMemoryAssetOperationsProjectionStore>();
            services.TryAddSingleton<IAssetOperationsProjectionStore>(sp =>
                sp.GetRequiredService<InMemoryAssetOperationsProjectionStore>());
            services.TryAddSingleton<IInstrumentPositionProjectionStore>(sp =>
                sp.GetRequiredService<InMemoryAssetOperationsProjectionStore>());
            services.TryAddSingleton<IAssetAccountingEventProjectionStore>(sp =>
                sp.GetRequiredService<InMemoryAssetOperationsProjectionStore>());
        }
        services.TryAddSingleton<AssetObligationProjectionService>();
        services.TryAddSingleton<IAssetOperationsCommandService, AssetOperationsProjectionCommandService>();
        services.TryAddSingleton<IAssetOperationsQueryService, AssetOperationsReadService>();
        services.TryAddSingleton<IFactorPaydownProjectionService, FactorPaydownProjectionService>();

        if (!string.IsNullOrWhiteSpace(directLendingOptions.ConnectionString))
        {
            services.AddSingleton(directLendingOptions);
            services.AddSingleton<DirectLendingEventRebuilder>();
            services.AddSingleton<IDirectLendingStateStore>(sp =>
                new PostgresDirectLendingStateStore(
                    directLendingOptions,
                    sp.GetService<ILedgerJournalStore>(),
                    sp.GetService<IFundScopeTenantAccessor>()));
            services.AddSingleton<IDirectLendingOperationsStore>(sp => (PostgresDirectLendingStateStore)sp.GetRequiredService<IDirectLendingStateStore>());
            services.AddSingleton<DirectLendingMigrationRunner>();
            services.AddSingleton<IDirectLendingIndexFixingStore, PostgresDirectLendingIndexFixingStore>();
            services.AddSingleton<IDirectLendingQueryService, PostgresDirectLendingQueryService>();
            // Direct lending can be enabled through the Security Master connection-string fallback
            // without a ledger database, so the journal store is optional here. The projector fails
            // closed on every ledger-impacting event when no store is composed; it never posts
            // around the governed ledger.
            services.AddSingleton(sp => new LoanAccountingProjector(
                sp.GetService<ILedgerJournalStore>(),
                sp.GetRequiredService<IAccountingPolicyService>(),
                sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>(),
                directLendingOptions,
                directLendingOptions.LedgerBookId.HasValue ? sp.GetRequiredService<IConfiguredLedgerAccountResolver>() : null,
                sp.GetService<IFundProfileTenancyRegistry>(),
                sp.GetService<IFundScopeTenantAccessor>()));
            services.AddSingleton<IAccrualLedgerService, AccrualLedgerService>();
            services.AddSingleton<IDirectLendingCommandService, PostgresDirectLendingCommandService>();
            services.AddSingleton<IDirectLendingService, PostgresDirectLendingService>();
            // Outbox messages retain the tenant that committed them, so the dispatcher runs under every
            // posture and acts for that tenant only. The accrual worker enumerates loans, which retain
            // no tenant: under a fail-closed ledger posture every ledger read would fail and accruals
            // would retry forever, so a deferred host gate reads the final DI posture and withholds it.
            if (options.EnableProcessWideHostedServices)
            {
                services.AddHostedService<DirectLendingOutboxDispatcher>();
                services.AddHostedService<TenantPostureHostedService<DailyAccrualWorker>>();
            }
        }

        var useInMemoryGovernanceServices = IsInMemoryGovernanceProfileEnabled(configuration);
        EnsureGovernancePersistenceProfile(configuration, useInMemoryGovernanceServices);

        // Authoritative multi-tenant scope fan-out. Composed only where every input authority is:
        // custodied holdings say who holds the security, the fund-profile tenancy registry says who
        // owns the holding fund, and the security master supplies the identifiers the two are joined
        // on. A deployment missing any of them cannot enumerate an affected set, so the gate is left
        // unregistered rather than registered in a state where it could only ever refuse — that
        // keeps the read-side decision posture honest instead of offering controls that never work.
        if (configuration.IsConfigured(SecurityMasterStartup.ConnectionStringVariable)
            && configuration.IsConfigured(FundAccountsStartup.ConnectionStringVariable)
            && configuration.IsConfigured(LedgerStartup.ConnectionStringVariable))
        {
            services.AddSingleton<IScopeAssignmentProvider>(sp => new FundAccountHoldingScopeAssignmentProvider(
                sp.GetService<IFundAccountStore>(),
                sp.GetService<IFundProfileTenancyRegistry>(),
                sp.GetRequiredService<ILogger<FundAccountHoldingScopeAssignmentProvider>>()));
            services.TryAddSingleton<IAuthoritativeScopeFanOutService, AuthoritativeScopeFanOutService>();
            services.TryAddSingleton<ICorporateActionScopeFanOutGate>(sp => new CorporateActionScopeFanOutGate(
                sp.GetRequiredService<IAuthoritativeScopeFanOutService>(),
                sp.GetRequiredService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>()));
        }

        // Fund accounts and governance structure.
        services.AddPortfolioRecordServices(configuration);
        services.TryAddSingleton<IGovernanceSharedDataAccessService>(sp =>
            new GovernanceSharedDataAccessService(
                sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>(),
                sp.GetService<HistoricalDataQueryService>(),
                sp.GetService<BackfillCoordinator>()));
        services.TryAddSingleton<IFundStructurePolicyService, FundStructurePolicyService>();
        if (configuration.IsConfigured(FundStructureStartup.ConnectionStringVariable))
        {
            if (configuration.UsesEnvironment)
                FundStructureStartup.EnsureEnvironmentDefaults();
            services.TryAddSingleton(new FundStructureStoreOptions
            {
                ConnectionString = configuration.GetConnectionString(FundStructureStartup.ConnectionStringVariable)!,
                Schema = configuration.GetSchema(FundStructureStartup.SchemaVariable, FundStructureStartup.DefaultSchema)
            });
            services.TryAddSingleton<IFundStructureStore, PostgresFundStructureStore>();
            services.TryAddSingleton<IIntercompanyAgreementStore, PostgresIntercompanyAgreementStore>();
            services.TryAddSingleton<IIntercompanyAgreementPostingAuthority, PostgresIntercompanyAgreementPostingAuthority>();
            services.TryAddSingleton<PostgresFundStructureService>();
            services.TryAddSingleton<IFundStructureService>(sp => sp.GetRequiredService<PostgresFundStructureService>());
        }
        else
        {
            services.TryAddSingleton<IFundStructureService>(sp =>
            {
                var storageOptions = sp.GetRequiredService<StorageOptions>();
                var fundAccountService = sp.GetRequiredService<IFundAccountService>();
                var sharedDataAccessService = sp.GetService<IGovernanceSharedDataAccessService>();
                var securityMasterQueryService = sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>();
                var persistencePath = Path.Combine(storageOptions.RootPath, "governance", "fund-structure.json");
                return new TenantGuardedLocalFundStructureService(new InMemoryFundStructureService(
                    fundAccountService, sharedDataAccessService, securityMasterQueryService, persistencePath,
                    sp.GetRequiredService<IEntityLifecycleStore>(), sp.GetRequiredService<IFundScopeTenantAccessor>()),
                    sp.GetRequiredService<LocalTenantMigrationGate>());
            });
        }
        services.AddIntercompanyEntityServices(configuration);
        // ── Banking ──────────────────────────────────────────────────────────
        if (configuration.IsConfigured(BankingStartup.ConnectionStringVariable))
        {
            if (configuration.UsesEnvironment)
                BankingStartup.EnsureEnvironmentDefaults();
            services.TryAddSingleton(new BankingStoreOptions
            {
                ConnectionString = configuration.GetConnectionString(BankingStartup.ConnectionStringVariable)!,
                Schema = configuration.GetSchema(BankingStartup.SchemaVariable, BankingStartup.DefaultSchema)
            });
            services.TryAddSingleton<IBankingStore, PostgresBankingStore>();
            services.TryAddSingleton<PostgresBankingService>();
            services.TryAddSingleton<IBankingService>(sp => sp.GetRequiredService<PostgresBankingService>());
            services.TryAddSingleton<Meridian.Contracts.Banking.IBankTransactionSource>(sp => sp.GetRequiredService<PostgresBankingService>());
        }
        else
        {
            services.TryAddSingleton<InMemoryBankingService>();
            services.TryAddSingleton<IBankingService>(sp => sp.GetRequiredService<InMemoryBankingService>());
            services.TryAddSingleton<Meridian.Contracts.Banking.IBankTransactionSource>(sp => sp.GetRequiredService<InMemoryBankingService>());
        }
        // ── Money Market Fund ─────────────────────────────────────────────────
        if (configuration.IsConfigured(MoneyMarketStartup.ConnectionStringVariable))
        {
            if (configuration.UsesEnvironment)
                MoneyMarketStartup.EnsureEnvironmentDefaults();
            services.TryAddSingleton(new MoneyMarketStoreOptions
            {
                ConnectionString = configuration.GetConnectionString(MoneyMarketStartup.ConnectionStringVariable)!,
                Schema = configuration.GetSchema(MoneyMarketStartup.SchemaVariable, MoneyMarketStartup.DefaultSchema)
            });
            services.TryAddSingleton<IMoneyMarketFundAuxStore, PostgresMoneyMarketFundStore>();
            services.TryAddSingleton<PostgresMoneyMarketFundService>();
            services.TryAddSingleton<IMoneyMarketFundService>(sp => sp.GetRequiredService<PostgresMoneyMarketFundService>());
            services.TryAddSingleton<IMmfLiquidityService>(sp => sp.GetRequiredService<PostgresMoneyMarketFundService>());
        }
        else
        {
            services.TryAddSingleton<InMemoryMoneyMarketFundService>();
            services.TryAddSingleton<IMoneyMarketFundService>(sp => sp.GetRequiredService<InMemoryMoneyMarketFundService>());
            services.TryAddSingleton<IMmfLiquidityService>(sp => sp.GetRequiredService<InMemoryMoneyMarketFundService>());
        }
        services.TryAddSingleton<EnvironmentDesignerService>(sp =>
        {
            var storageOptions = sp.GetRequiredService<StorageOptions>();
            var persistencePath = Path.Combine(storageOptions.RootPath, "governance", "environment-designer.json");
            return new EnvironmentDesignerService(persistencePath);
        });
        services.TryAddSingleton<IEnvironmentDesignService>(sp => sp.GetRequiredService<EnvironmentDesignerService>());
        services.TryAddSingleton<IEnvironmentValidationService>(sp => sp.GetRequiredService<EnvironmentDesignerService>());
        services.TryAddSingleton<IEnvironmentPublishService>(sp => sp.GetRequiredService<EnvironmentDesignerService>());
        services.TryAddSingleton<IEnvironmentRuntimeProjectionService>(sp => sp.GetRequiredService<EnvironmentDesignerService>());

        services.TryAddSingleton<IDirectLendingService, InMemoryDirectLendingService>();
        services.TryAddSingleton<IBankingService, InMemoryBankingService>();
        services.TryAddSingleton<IMoneyMarketFundService, InMemoryMoneyMarketFundService>();
        services.TryAddSingleton<IMmfLiquidityService>(sp => (IMmfLiquidityService)sp.GetRequiredService<IMoneyMarketFundService>());

        services.TryAddSingleton<FundOperationsPersistenceOptions>(sp =>
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            var config = configStore.Load();
            var persistenceConfig = config.FundOperationsPersistence;
            if (persistenceConfig?.DomainModes is null or { Count: 0 })
                return new FundOperationsPersistenceOptions();

            var domainModes = new Dictionary<FundOperationsDomain, DomainCutoverMode>();
            foreach (var (key, value) in persistenceConfig.DomainModes)
            {
                if (Enum.TryParse<FundOperationsDomain>(key, ignoreCase: true, out var domain))
                {
                    var readMode = Enum.TryParse<DomainReadMode>(value.ReadMode, ignoreCase: true, out var rm)
                        ? rm
                        : DomainReadMode.LegacyInMemory;
                    domainModes[domain] = new DomainCutoverMode(value.ShadowWritesEnabled, readMode);
                }
            }

            return new FundOperationsPersistenceOptions { DomainModes = domainModes };
        });
        if (!ProductionServiceRegistrationPolicy.IsProductionComposition(services))
        {
            services.AddSingleton<IDomainProjectionReconciliationJob>(
                _ => new NoOpDomainProjectionReconciliationJob(FundOperationsDomain.FundStructure));
            services.AddSingleton<IDomainProjectionReconciliationJob>(
                _ => new NoOpDomainProjectionReconciliationJob(FundOperationsDomain.FundAccounts));
            services.AddSingleton<IDomainProjectionReconciliationJob>(
                _ => new NoOpDomainProjectionReconciliationJob(FundOperationsDomain.DirectLending));
            services.AddSingleton<IDomainProjectionReconciliationJob>(
                _ => new NoOpDomainProjectionReconciliationJob(FundOperationsDomain.Banking));
            services.AddSingleton<IDomainProjectionReconciliationJob>(
                _ => new NoOpDomainProjectionReconciliationJob(FundOperationsDomain.MoneyMarket));
            if (options.EnableProcessWideHostedServices)
            {
                services.TryAddEnumerable(
                    ServiceDescriptor.Singleton<IHostedService, ProjectionReconciliationHostedService>());
            }
        }
        return services;
    }

    private static void EnsureGovernancePersistenceProfile(CompositionConfiguration configuration, bool useInMemoryGovernanceServices)
    {
        if (useInMemoryGovernanceServices)
            return;

        var missing = new List<string>();
        if (!configuration.IsConfigured(FundAccountsStartup.ConnectionStringVariable))
            missing.Add(FundAccountsStartup.ConnectionStringVariable);
        if (!configuration.IsConfigured(FundStructureStartup.ConnectionStringVariable))
            missing.Add(FundStructureStartup.ConnectionStringVariable);

        if (missing.Count == 0)
            return;

        throw new InvalidOperationException(
            "Production-safe startup requires persistence-backed governance domain services. " +
            $"Configure {string.Join(", ", missing)} (or set {MeridianDatabaseEnvironment.UnifiedVariable} to cover all store domains at once), " +
            "or set MERIDIAN_USE_INMEMORY_GOVERNANCE=true only for local/dev fixture scenarios.");
    }

    private static bool IsInMemoryGovernanceProfileEnabled(CompositionConfiguration configuration)
    {
        var explicitOptIn = configuration.GetBoolean("MERIDIAN_USE_INMEMORY_GOVERNANCE", false);
        if (!explicitOptIn)
        {
            return false;
        }

        var environment = configuration["DOTNET_ENVIRONMENT"]
            ?? configuration["ASPNETCORE_ENVIRONMENT"]
            ?? "Production";

        if (string.Equals(environment, "Production", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "In-memory governance services are forbidden in Production. " +
                "Unset MERIDIAN_USE_INMEMORY_GOVERNANCE or run in a non-production environment.");
        }

        return true;
    }

    private static SecurityMasterOptions CreateSecurityMasterOptions(CompositionConfiguration configuration)
        => new()
        {
            ConnectionString = configuration.GetConnectionString(SecurityMasterStartup.ConnectionStringVariable) ?? string.Empty,
            Schema = configuration.GetSchema(SecurityMasterStartup.SchemaVariable, SecurityMasterStartup.DefaultSchema),
            SnapshotIntervalVersions = configuration.GetInt32("MERIDIAN_SECURITY_MASTER_SNAPSHOT_INTERVAL", 50),
            ProjectionReplayBatchSize = configuration.GetInt32("MERIDIAN_SECURITY_MASTER_REPLAY_BATCH_SIZE", 500),
            PreloadProjectionCache = configuration.GetBoolean("MERIDIAN_SECURITY_MASTER_PRELOAD_CACHE", true),
            IdentifierHistoryMigrationWritersStopped = configuration.GetBoolean("MERIDIAN_SECURITY_MASTER_IDENTIFIER_HISTORY_WRITERS_STOPPED", false),
            IdentifierHistoryMigrationLegacyWritersRetired = configuration.GetBoolean("MERIDIAN_SECURITY_MASTER_IDENTIFIER_HISTORY_LEGACY_WRITERS_RETIRED", false),
            TermsFormatBackfillLegacyWritersRetired = configuration.GetBoolean("MERIDIAN_SECURITY_MASTER_TERMS_FORMAT_BACKFILL_LEGACY_WRITERS_RETIRED", false),
            ProjectionCacheNotificationsEnabled = configuration.GetBoolean("MERIDIAN_SECURITY_MASTER_PROJECTION_NOTIFICATIONS", true),
            EnableSinglePrincipalCashDividendAttestations = configuration.GetBoolean("SinglePrincipalAttestation:EnableCashDividends", false)
        };

    private static DirectLendingOptions CreateDirectLendingOptions(CompositionConfiguration configuration)
    {
        var result = new DirectLendingOptions
        {
            ConnectionString = FirstConfiguredValue(configuration.GetConnectionString(DirectLendingStartup.ConnectionStringVariable),
                configuration.GetConnectionString(SecurityMasterStartup.ConnectionStringVariable)),
            Schema = FirstConfiguredValue(configuration[DirectLendingStartup.SchemaVariable],
                configuration[SecurityMasterStartup.SchemaVariable], DirectLendingStartup.DefaultSchema),
            SnapshotIntervalVersions = configuration.GetInt32("MERIDIAN_DIRECT_LENDING_SNAPSHOT_INTERVAL", 50),
            CurrentEventSchemaVersion = configuration.GetInt32("MERIDIAN_DIRECT_LENDING_EVENT_SCHEMA_VERSION", 1),
            ProjectionEngineVersion = configuration["MERIDIAN_DIRECT_LENDING_PROJECTION_ENGINE_VERSION"] ?? "dl-engine-v1",
            OutboxBatchSize = configuration.GetInt32("MERIDIAN_DIRECT_LENDING_OUTBOX_BATCH_SIZE", 50),
            OutboxPollIntervalSeconds = configuration.GetInt32("MERIDIAN_DIRECT_LENDING_OUTBOX_POLL_SECONDS", 5),
            ReplayBatchSize = configuration.GetInt32("MERIDIAN_DIRECT_LENDING_REPLAY_BATCH_SIZE", 250),
            RequireSecurityMasterReferenceForDurableWrites = configuration.GetBoolean("MERIDIAN_DIRECT_LENDING_REQUIRE_SECURITY_MASTER_REFERENCE", false)
        };
        var bookId = configuration["MERIDIAN_DIRECT_LENDING_LEDGER_BOOK_ID"];
        var revision = configuration["MERIDIAN_DIRECT_LENDING_LEDGER_CHART_MAPPING_REVISION"];
        var pathsJson = configuration["MERIDIAN_DIRECT_LENDING_LEDGER_ACCOUNT_PATHS"];
        if (string.IsNullOrWhiteSpace(bookId) && string.IsNullOrWhiteSpace(revision) && string.IsNullOrWhiteSpace(pathsJson))
            return result;
        if (!Guid.TryParse(bookId, out var parsedBookId) || parsedBookId == Guid.Empty ||
            string.IsNullOrWhiteSpace(revision) || string.IsNullOrWhiteSpace(pathsJson))
            throw new InvalidOperationException("Configured lending requires an explicit ledger book, chart mapping revision and JSON account-path map.");
        result.LedgerBookId = parsedBookId;
        result.LedgerChartMappingRevision = revision.Trim();
        using var paths = System.Text.Json.JsonDocument.Parse(pathsJson);
        if (paths.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            throw new InvalidOperationException("Direct-lending ledger account paths must be a JSON object.");
        foreach (var path in paths.RootElement.EnumerateObject())
        {
            if (path.Value.ValueKind != System.Text.Json.JsonValueKind.String ||
                string.IsNullOrWhiteSpace(path.Value.GetString()) ||
                !result.LedgerAccountPaths.TryAdd(path.Name, path.Value.GetString()!))
                throw new InvalidOperationException("Direct-lending ledger account paths must contain unique roles and nonempty string paths.");
        }
        return result;
    }

    private static AssetOperationsOptions CreateAssetOperationsOptions(CompositionConfiguration configuration)
        => new()
        {
            ConnectionString = configuration.GetConnectionString(AssetOperationsStartup.ConnectionStringVariable) ?? string.Empty,
            Schema = configuration.GetSchema(AssetOperationsStartup.SchemaVariable, AssetOperationsStartup.DefaultSchema)
        };

    private static LedgerJournalStoreOptions CreateLedgerOptions(
        CompositionConfiguration configuration, bool requireGovernedProductionWrites, bool runsFullAuditChecks)
        => new()
        {
            ConnectionString = configuration.GetConnectionString(LedgerStartup.ConnectionStringVariable) ?? string.Empty,
            SchemaName = configuration.GetSchema(LedgerStartup.SchemaVariable, LedgerStartup.DefaultSchema),
            PrivateCapitalBankingSchema = configuration.GetSchema(BankingStartup.SchemaVariable, BankingStartup.DefaultSchema),
            EnablePeriodLocking = configuration.GetBoolean("MERIDIAN_LEDGER_ENABLE_PERIOD_LOCKING", true),
            RequireGovernedPostingCommand = requireGovernedProductionWrites,
            RequireExpectedVersion = requireGovernedProductionWrites,
            // The shorter check relies on full checks, so only a graph that runs them uses it.
            PostingAuditCheck = runsFullAuditChecks
                && !string.Equals(configuration["MERIDIAN_LEDGER_POSTING_AUDIT_CHECK"]?.Trim(), nameof(LedgerPostingAuditCheck.WholeLedger), StringComparison.OrdinalIgnoreCase)
                    ? LedgerPostingAuditCheck.NewestLink
                    : LedgerPostingAuditCheck.WholeLedger,
            ChartEnforcement = LedgerChartEnforcement.Parse(configuration["MERIDIAN_LEDGER_CHART_ENFORCEMENT"])
        };

    private static string FirstConfiguredValue(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private sealed class ScopedAccessAssignmentStoreMigrationHostedService : IHostedService
    {
        private readonly PostgresScopedAccessAssignmentStore _store;

        public ScopedAccessAssignmentStoreMigrationHostedService(PostgresScopedAccessAssignmentStore store)
            => _store = store;

        public Task StartAsync(CancellationToken cancellationToken)
            => _store.EnsureMigratedAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class StorageCatalogInitializationHostedService : IHostedService
    {
        private readonly StorageCatalogService _catalog;

        public StorageCatalogInitializationHostedService(StorageCatalogService catalog)
            => _catalog = catalog;

        public Task StartAsync(CancellationToken cancellationToken)
            => _catalog.InitializeAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class SymbolRegistryInitializationHostedService : IHostedService
    {
        private readonly SymbolRegistryService _registry;

        public SymbolRegistryInitializationHostedService(SymbolRegistryService registry)
            => _registry = registry;

        public Task StartAsync(CancellationToken cancellationToken)
            => _registry.InitializeAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
