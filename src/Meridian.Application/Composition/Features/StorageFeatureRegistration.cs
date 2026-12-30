using Meridian.Storage.Archival;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk.Declarative;
using Meridian.Core.IO;
using Meridian.Application.Backfill;
using Meridian.Core.Config;
using Meridian.FinancialOperations.Banking;
using Meridian.Application.DirectLending;
using Meridian.Application.Integrations;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Platform.FundOperationsPersistence;
using Meridian.Application.FundStructure;
using Meridian.Instruments.MoneyMarketFunds;
using Meridian.FinancialOperations.Ledger;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CorporateActions;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Application.Tenancy;
using Meridian.Application.Services;
using Meridian.Application.UI;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Historical;
using Meridian.Entities.FundStructure;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Edgar;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Identity;
using Meridian.Instruments.AssetOperations;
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

        var securityMasterOptions = SecurityMasterServiceRegistration.BindOptions(configuration);
        var assetOperationsOptions = InstrumentServiceRegistration.BindAssetOperationsOptions(configuration);
        var directLendingOptions = CreateDirectLendingOptions(configuration);
        var ledgerOptions = CreateLedgerOptions(configuration,
            ProductionServiceRegistrationPolicy.IsProductionComposition(services),
            runsFullAuditChecks: options.EnableProcessWideHostedServices);

        SecurityMasterServiceRegistration.AddValidation(services);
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
        SecurityMasterServiceRegistration.AddProfileGovernance(services);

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

        if (!string.IsNullOrWhiteSpace(securityMasterOptions.ConnectionString))
            SecurityMasterServiceRegistration.AddPersistence(services, options, securityMasterOptions);

        var hasAssetOperations = !string.IsNullOrWhiteSpace(assetOperationsOptions.ConnectionString);
        if (hasAssetOperations)
            InstrumentServiceRegistration.AddDurableAssetOperations(services, assetOperationsOptions);

        SecurityMasterServiceRegistration.AddDefaults(services);
        InstrumentServiceRegistration.AddAssetOperations(services, hasAssetOperations);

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
        if (!string.IsNullOrWhiteSpace(securityMasterOptions.ConnectionString)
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
        if (configuration.IsConfigured(SecurityMasterStartup.ConnectionStringVariable))
            services.TryAddSingleton<IMoneyMarketFundDirectory, SecurityMasterMoneyMarketFundDirectory>();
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
            services.TryAddSingleton<IMoneyMarketFundService>(sp =>
                sp.GetService<IMoneyMarketFundDirectory>() is { } directory
                    ? new PostgresMoneyMarketFundService(null, directory)
                    : sp.GetRequiredService<InMemoryMoneyMarketFundService>());
            services.TryAddSingleton<IMmfLiquidityService>(sp =>
                sp.GetRequiredService<IMoneyMarketFundService>() as IMmfLiquidityService
                    ?? sp.GetRequiredService<InMemoryMoneyMarketFundService>());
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
