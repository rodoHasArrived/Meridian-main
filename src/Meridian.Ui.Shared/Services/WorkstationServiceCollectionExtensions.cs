using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Consolidation;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Storage.Archival;
using Meridian.Core.IO;
using Meridian.Application.Accounting;
using Meridian.Application.Composition;
using Meridian.Application.Config.Credentials;
using Meridian.Application.DirectLending;
using Meridian.Application.FundStructure;
using Meridian.Application.Integrations;
using Meridian.Application.ProviderRouting;
using Meridian.Application.Reconciliation;
using Meridian.Application.SecurityMaster;
using Meridian.Application.Services;
using Meridian.Application.UI;
using Meridian.Audit.Compliance;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Catalog;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Etl;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Core.Contracts;
using Meridian.DataIntegration.AccountingSystem.Fixtures;
using Meridian.DataIntegration.AccountingSystem;
using Meridian.DataIntegration.AccountingSystem.QuickBooks;
using Meridian.DataIntegration.Credentials;
using Meridian.Documents;
using Meridian.Domain.Collectors;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Services;
using Meridian.FinancialOperations.AccountingClose;
using Meridian.FinancialOperations.AccountingSystem;
using Meridian.FinancialOperations.Ledger;
using Meridian.FinancialOperations.Onboarding;
using Meridian.FinancialOperations.Onboarding.OpeningBalances;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Identity;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.Instruments.AssetOperations;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.ProviderSdk.AccountingSystem;
using Meridian.Reporting;
using Meridian.Storage;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Storage.Operations;
using Meridian.Storage.Reporting;
using Meridian.Storage.Services;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Extensibility;
using Meridian.Ui.Shared.Services.Acceptance;
using Meridian.Ui.Shared.Workflows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ContractSecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Registers the shared web-workstation service graph consumed by endpoint and host surfaces.
/// </summary>
public static partial class WorkstationServiceCollectionExtensions
{
    public static IServiceCollection AddWorkstationSharedServices(this IServiceCollection services, IConfiguration? hostConfiguration = null)
    {
        services.TryAddSingleton<Meridian.Contracts.SecurityMaster.ICorporateActionCashDividendReconciliationSupport,
            CorporateActionCashDividendReconciliationSupport>();
        services.TryAddSingleton<IAtomicFileWriter, AtomicFileWriterAdapter>();
        services.AddHostLifetimeServices();
        // Unified persistence config must resolve before the reporting/scoped-access
        // registrations below read the per-domain connection-string variables.
        var configuration = hostConfiguration is null
            ? CompositionConfiguration.Resolve(services)
            : new CompositionConfiguration(hostConfiguration);
        services.TryAddSingleton(configuration);
        if (bool.TryParse(configuration["MERIDIAN_ECONOMIC_STUDIES_ENABLED"], out var enableStudies) && enableStudies)
        {
            services.AddDataProtection();
            services.TryAddSingleton(sp => new EconomicStudyReceipts(ResolveWorkstationDataDirectory(sp),
                sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>()));
        }
        if (configuration.HostConfiguration is { } authenticationConfiguration)
            services.TryAddSingleton(new AuthenticationConfiguration(authenticationConfiguration));
        if (configuration.UsesEnvironment)
            Meridian.Storage.MeridianDatabaseEnvironment.ApplyUnifiedDatabaseUrl();
        services.TryAddSingleton<Meridian.Contracts.Api.IProviderCatalog>(sp =>
            sp.GetService<ProviderRegistry>() is { } registry
                ? new Meridian.Contracts.Api.RuntimeProviderCatalog(registry.GetProviderCatalog, registry.GetProviderCatalogEntry)
                : new Meridian.Contracts.Api.RuntimeProviderCatalog());
        services.TryAddSingleton<ProviderDataReadModelService>();
        // Persisted evidence does not enable live IB access in a guidance/non-vendor build.
        services.TryAddSingleton<IBDurableResultStore>(sp =>
        {
            var root = sp.GetRequiredService<StorageOptions>().RootPath;
            return new JsonIBDurableResultStore(Path.Combine(root, "providers", "interactive-brokers", "results.json"));
        });
        services.TryAddSingleton<IBResultQueryService>();

        services.AddProviderCredentialOwnershipPolicy();
        var isProductionComposition = ProductionServiceRegistrationPolicy.IsProductionComposition(services);
        services.AddOperatorTriageStorage(configuration, isProductionComposition);
        services.AddIntercompanyEntityServices(configuration);

        services.TryAddSingleton<ConfigStore>(sp =>
        {
            var core = sp.GetRequiredService<Meridian.Application.UI.ConfigStore>();
            return new ConfigStore(core.ConfigPath, sp.GetRequiredService<ProviderCredentialOwnershipPolicy>());
        });

        if (services.Any(descriptor => descriptor.ServiceType == typeof(Meridian.Application.Scheduling.BackfillExecutionHistory)) &&
            services.Any(descriptor => descriptor.ServiceType == typeof(Meridian.Application.Backfill.BackfillCoordinator)))
        {
            services.TryAddSingleton<Meridian.Application.Backfill.WorkstationBackfillQueue>();
            services.AddHostedService(sp => sp.GetRequiredService<Meridian.Application.Backfill.WorkstationBackfillQueue>());
        }

        // UI endpoints and non-UI callers (execution gateway, governance summaries) share the
        // composition root's coordinator, and so one run gate. Hosts composed without backfill
        // services get one here. Keep it after the queue check above, so the fallback never causes
        // the workstation queue to be hosted.
        services.TryAddSingleton(sp => new Meridian.Application.Backfill.BackfillCoordinator(
            sp.GetRequiredService<ConfigStore>().CoreStore,
            sp.GetService<ProviderRegistry>(),
            sp.GetService<ProviderFactory>(),
            providerCatalog: sp.GetService<Meridian.Contracts.Api.IProviderCatalog>(),
            loggerFactory: sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()));

        services.AddHttpClient();
        services.AddHttpClient(ProviderCredentialProbe.ClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddHttpContextAccessor();
        services.AddMemoryCache();

        // Options consumed by workstation endpoints must bind in the shared registration so
        // every host of these endpoints (UiServer and AddUiSharedServices alike) honors
        // operator configuration rather than compiled defaults.
        services.AddOptions<Meridian.Storage.Services.DataReplacementCostOptions>()
            .BindConfiguration(Meridian.Storage.Services.DataReplacementCostOptions.SectionName);
        services.AddOptions<Meridian.Storage.Query.DataQueryOptions>()
            .BindConfiguration(Meridian.Storage.Query.DataQueryOptions.SectionName);
        // This accessor retains only singleton IHttpContextAccessor and rereads its AsyncLocal
        // request each time, so singleton accounting guards can consume it without capturing a scope.
        services.TryAddSingleton<IWorkstationTenantContextAccessor, HttpContextWorkstationTenantContextAccessor>();
        // Agreement writes require durable tenant-partitioned authority. An unconfigured local
        // fund-structure graph must not silently become a production agreement registry.
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(Meridian.Storage.FundStructure.IIntercompanyAgreementStore)))
        {
            services.TryAddSingleton<IIntercompanyAgreementAccessAuthority, HttpContextIntercompanyAgreementAccessAuthority>();
            services.TryAddSingleton<IIntercompanyAgreementEvidenceAuthority, WorkstationIntercompanyAgreementEvidenceAuthority>();
            services.TryAddSingleton<IIntercompanyAgreementService, Meridian.Application.FundStructure.IntercompanyAgreementService>();
        }
        // Replace only the core worker fallback. Preserve an explicitly supplied host accessor;
        // otherwise HTTP scope must take precedence over any ambient background authority.
        services.AddFundScopeTenantServices<WorkstationFundScopeTenantAccessor>();
        // Strict tenant reads must be paired with strict writes. The explicit write switch can
        // tighten the single-company migration posture, but cannot weaken the strict posture.
        services.TryAddSingleton(sp => new FundScopedWriteTenantOptions(
            Enforce: sp.GetRequiredService<Meridian.Contracts.Tenancy.TenantScopeEnforcementOptions>().IsFailClosed || string.Equals(
                configuration["MERIDIAN_FUND_SCOPED_WRITE_TENANT_REQUIRED"],
                "true",
                StringComparison.OrdinalIgnoreCase)));
        // W9-GOV-008 criterion 2: the fund-structure implementation with no tenant partition must not
        // serve a deployment configured for more than one company. Checked once at startup rather
        // than per call; see InMemoryFundStructureTenancyGuard for why that is the safer shape.
        services.AddHostedService<InMemoryFundStructureTenancyGuard>();
        services.TryAddSingleton<IRolePermissionProfileStore, FileRolePermissionProfileStore>();
        services.TryAddSingleton<IUserAccountStore, FileUserAccountStore>();
        services.TryAddSingleton<IAccessRoleAssignmentStore, UserAccountAccessRoleAssignmentStore>();
        services.TryAddSingleton<IComplianceApprovalStore, FileComplianceApprovalStore>();
        services.TryAddSingleton<IComplianceApprovalResolver>(sp =>
            sp.GetRequiredService<IComplianceApprovalStore>());
        services.TryAddSingleton<ICompliancePolicyEngine, CompliancePolicyEngine>();
        if (!string.IsNullOrWhiteSpace(configuration.GetConnectionString("MERIDIAN_SCOPED_ACCESS_CONNECTION_STRING")))
        {
            var hasProcessWideScopedAccessMigration = services.Any(
                static descriptor =>
                    descriptor.ServiceType == typeof(IHostedService) &&
                    string.Equals(
                        descriptor.ImplementationType?.Name,
                        "ScopedAccessAssignmentStoreMigrationHostedService",
                        StringComparison.Ordinal));
            services.TryAddSingleton(new ScopedAccessStoreOptions
            {
                ConnectionString = configuration.GetConnectionString("MERIDIAN_SCOPED_ACCESS_CONNECTION_STRING")!,
                Schema = configuration["MERIDIAN_SCOPED_ACCESS_SCHEMA"] ?? "identity_access"
            });
            services.TryAddSingleton<PostgresScopedAccessAssignmentStore>(sp =>
                new PostgresScopedAccessAssignmentStore(
                    sp.GetRequiredService<ScopedAccessStoreOptions>()));
            services.TryAddSingleton<IScopedAccessAssignmentStore>(sp =>
                sp.GetRequiredService<PostgresScopedAccessAssignmentStore>());
            if (!hasProcessWideScopedAccessMigration)
            {
                services.TryAddEnumerable(
                    ServiceDescriptor.Singleton<
                        IHostedService,
                        WorkstationScopedAccessMigrationHostedService>());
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
        services.TryAddSingleton<ScopedAccessService>();
        services.TryAddSingleton<IScopedAccessAssignmentService>(sp => sp.GetRequiredService<ScopedAccessService>());
        services.TryAddSingleton<IScopedAuthorizationService>(sp => sp.GetRequiredService<ScopedAccessService>());
        services.TryAddSingleton<UserProfileRegistry>();
        services.TryAddSingleton<LoginSessionService>();
        services.TryAddSingleton<InitialAccountBootstrapService>();
        services.TryAddSingleton<DemoTenantProvisioner>();
        // First-run state follows the directory the running host uses, like Setup Assistant progress.
        services.TryAddSingleton(sp => new FirstRunExperienceService(
            sp.GetRequiredService<ConfigStore>(),
            sp.GetService<DemoTenantProvisioner>(),
            () => sp.GetService<StorageOptions>()?.RootPath));
        services.TryAddSingleton(sp => new Meridian.Application.Setup.SetupAssistantService(
            sp.GetRequiredService<ConfigStore>().CoreStore,
            sp,
            brokerage: () => sp.GetService<Meridian.Execution.Sdk.BrokerageConfiguration>() is { } brokerage
                ? Meridian.Application.Setup.SetupBrokerageEvidence.FromGateway(
                    brokerage, sp.GetService<Meridian.Execution.Sdk.IExecutionGateway>())
                : null,
            completedStarterKit: async (username, ct) =>
            {
                var firstRun = sp.GetService<FirstRunExperienceService>();
                if (firstRun is null)
                    return null;
                try
                {
                    var status = await firstRun.GetAsync(username, ct).ConfigureAwait(false);
                    return status.IsComplete ? status.StarterKitId : null;
                }
                catch (FirstRunProgressUnavailableException)
                {
                    // A damaged personal starter choice cannot establish a profile or block host diagnostics.
                    return null;
                }
            },
            providers: async ct =>
            {
                var readiness = sp.GetService<ProviderReadinessService>();
                if (readiness is null)
                    return [];
                var summary = await readiness.GetReadinessAsync(ct).ConfigureAwait(false);
                return summary.Providers
                    .Select(row => new Meridian.Application.Setup.SetupProviderEvidence(
                        row.ProviderId,
                        row.DisplayName,
                        row.Status,
                        row.CredentialState,
                        row.VerificationState,
                        row.LastVerifiedAt))
                    .ToArray();
            }));
        services.TryAddSingleton(sp => new Meridian.Application.Setup.SetupDataRootService(
            sp.GetRequiredService<ConfigStore>().CoreStore,
            () => sp.GetService<StorageOptions>()?.RootPath,
            Meridian.Ui.Shared.Endpoints.PathValidation.SanitizeDataRoot));
        services.TryAddSingleton(sp => new Meridian.Application.Setup.SetupGeneratedPricesService(
            sp.GetRequiredService<ConfigStore>().CoreStore,
            () => sp.GetService<Meridian.Application.Backfill.BackfillRoutingRuntime>()?.Current,
            () => sp.GetService<Meridian.Application.Backfill.BackfillRoutingRuntime>()?.SyntheticSetOutsideFile == true));
        services.TryAddSingleton(sp => new Meridian.Application.Setup.SetupUpgradeReadinessService(
            sp.GetRequiredService<ConfigStore>().CoreStore,
            sp));
        services.TryAddSingleton<DesktopWorkstationLaunchService>();
        services.TryAddSingleton<DesktopLaunchTicketService>();
        if (!isProductionComposition)
        {
            services.TryAddSingleton<IOperatorInboxService, InMemoryOperatorInboxService>();
        }
        services.TryAddSingleton<FeatureCapabilitySettingsService>();
        services.TryAddSingleton<IngestionOperationsService>();
        services.TryAddSingleton<StorageAssuranceService>();
        services.TryAddSingleton<SensitiveActionPolicyEngine>();
        services.TryAddSingleton(sp => new AccessReviewService(
            sp.GetRequiredService<IAccessRoleAssignmentStore>(),
            sp.GetService<TimeProvider>(),
            Path.Combine(ResolveConfigDataRoot(sp), "compliance", "access-reviews", "access-reviews.jsonl")));
        services.TryAddSingleton<IFundAccountTraversalQueryService, FundAccountTraversalQueryService>();
        services.TryAddSingleton<FundStructureSetupWorkflowService>();

        services.TryAddSingleton<IOperationalCaseHistoryStore>(sp =>
            new FileOperationalCaseHistoryStore(ResolveConfigDataRoot(sp)));
        services.TryAddSingleton<IStrategyRunLedgerArchive>(sp =>
            new JsonlStrategyRunLedgerArchive(ResolveConfigDataRoot(sp), sp.GetRequiredService<IAtomicFileWriter>()));
        // The concrete store is the single instance: StrategyRunStore holds in-memory state, so
        // registering it separately per interface would split that state between consumers.
        services.TryAddSingleton(sp =>
            new StrategyRunStore(sp.GetRequiredService<IOperationalCaseHistoryStore>(),
                sp.GetRequiredService<IStrategyRunLedgerArchive>()));
        services.TryAddSingleton<IStrategyRepository>(sp => sp.GetRequiredService<StrategyRunStore>());
        // Retained backtests are dependents of the market data they read: retention preserves it.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Meridian.Storage.Lifecycle.IMarketDataDependencySource, RetainedBacktestMarketDataDependencySource>());
        services.TryAddSingleton(sp =>
            new Meridian.Strategies.Artifacts.StrategyArtifactRegistry(ResolveConfigDataRoot(sp)));
        services.TryAddSingleton<IResearchRunRecorder, StrategyRunResearchRecorder>();
        services.TryAddSingleton<PromotionRecordStoreOptions>(sp =>
            new PromotionRecordStoreOptions(Path.Combine(ResolveConfigDataRoot(sp), "strategies", "promotions")));
        services.TryAddSingleton<IPromotionRecordStore>(sp =>
            new JsonlPromotionRecordStore(
                sp.GetRequiredService<PromotionRecordStoreOptions>(),
                sp.GetRequiredService<ILogger<JsonlPromotionRecordStore>>()));
        // Read-only run/promotion authority for typed strategy-run orders in the OMS.
        services.TryAddSingleton<IStrategyRunAuthoritySource, StrategyRunAuthoritySource>();
        services.TryAddSingleton<Meridian.Strategies.Live.StrategyRunBudgetRegistry>();
        services.TryAddSingleton(sp => new StrategyLiveAuthorizationService(
            ResolveConfigDataRoot(sp), sp.GetRequiredService<IStrategyRepository>(),
            sp.GetRequiredService<IPromotionRecordStore>(),
            sp.GetRequiredService<Meridian.Strategies.Artifacts.StrategyArtifactRegistry>(),
            sp.GetService<Meridian.Execution.Sdk.IExecutionGateway>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            async (account, ct) =>
            {
                var gateway = sp.GetService<Meridian.Execution.Sdk.IExecutionGateway>();
                var links = sp.GetService<BrokeragePortfolioSyncService>();
                if (gateway is not Meridian.Execution.Sdk.IBrokerageAccountIdentity identity || links is null)
                    return false;
                var link = await links.GetStatusAsync(account, ct).ConfigureAwait(false);
                return link is { IsLinked: true, ExternalAccountId: { } externalId } &&
                    string.Equals(gateway.GatewayId, link.ProviderId, StringComparison.OrdinalIgnoreCase) &&
                    identity.IdentifiesConnectedAccount(externalId);
            }));
        services.TryAddSingleton<ILiveStrategyOrderAuthorization>(sp =>
            sp.GetRequiredService<StrategyLiveAuthorizationService>());
        services.TryAddSingleton<StrategyDesignStoreOptions>(sp =>
            new StrategyDesignStoreOptions(Path.Combine(ResolveConfigDataRoot(sp), "strategies", "designer")));
        services.TryAddSingleton<IStrategyDesignRepository>(sp =>
            new JsonlStrategyDesignRepository(
                sp.GetRequiredService<StrategyDesignStoreOptions>(),
                sp.GetRequiredService<ILogger<JsonlStrategyDesignRepository>>()));
        services.TryAddSingleton<StrategyDesignService>();
        services.TryAddSingleton<ScopedStrategyDesignStore>();
        services.TryAddSingleton(sp => new StrategyVersionDiffService(
            sp.GetRequiredService<IStrategyRepository>(),
            sp.GetRequiredService<Meridian.Strategies.Artifacts.StrategyArtifactRegistry>(),
            sp.GetRequiredService<ScopedStrategyDesignStore>()));
        // Retained reviews of paper and live runs. The promotion service reads them through
        // IPaperReviewPromotionEvidence; the review service itself decides nothing.
        services.TryAddSingleton<IStrategyRunReviewStore>(sp => new JsonlStrategyRunReviewStore(ResolveConfigDataRoot(sp)));
        services.TryAddSingleton(sp => new StrategyRunReviewService(
            sp.GetRequiredService<IStrategyRepository>(),
            sp.GetRequiredService<IStrategyRunReviewStore>(),
            sp.GetService<TimeProvider>()));
        services.TryAddSingleton<IPaperReviewPromotionEvidence>(sp => sp.GetRequiredService<StrategyRunReviewService>());
        // Which deployed runs need a reviewer. Derived on each read; it holds no state of its own.
        services.TryAddSingleton(sp => new StrategyRunReviewQueueService(
            sp.GetRequiredService<IStrategyRepository>(),
            sp.GetRequiredService<IStrategyRunReviewStore>(),
            sp.GetRequiredService<StrategyRunReviewService>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<StrategyRunMonitoringService>()));
        services.TryAddSingleton(sp => new StrategyRevisionAssessmentService(
            sp.GetRequiredService<IStrategyRepository>(),
            sp.GetRequiredService<StrategyVersionDiffService>(),
            sp.GetService<IPromotionRecordStore>(),
            sp.GetService<StrategyLiveAuthorizationService>(),
            sp.GetService<StrategyRunReviewService>()));
        services.TryAddSingleton(sp => new CostAndFillPresetStore(ResolveConfigDataRoot(sp)));
        services.TryAddSingleton(sp => new AnalyticalClassificationStore(ResolveConfigDataRoot(sp)));
        services.TryAddSingleton(sp => new PortfolioWatchConditionStore(ResolveConfigDataRoot(sp)));
        AddStrategyLifecycleRecordServices(services);
        services.TryAddSingleton(sp => new DesignerBacktestService(
            ResolveConfigDataRoot(sp),
            sp.GetRequiredService<Func<BacktestRequest, BacktestEngine>>(),
            sp.GetRequiredService<IStrategyRepository>(),
            sp.GetRequiredService<IEvidenceArtifactStore>(),
            sp.GetRequiredService<StrategyDesignService>(),
            sp.GetService<Meridian.Contracts.Services.IOperationalTradingCalendar>() ??
                new Meridian.Platform.Scheduling.TradingCalendar(),
            sp.GetService<ISecurityIdentityQueryService>() ?? sp.GetService<ISecurityMasterQueryService>(),
            sp.GetService<ISecurityCorporateActionsQueryService>() ?? sp.GetService<ISecurityMasterQueryService>(),
            sp.GetRequiredService<Meridian.Strategies.Artifacts.StrategyArtifactRegistry>(),
            sp.GetService<CostAndFillPresetStore>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStrategyEngineDefinitionProvider, CoveredCallStrategyDefinitionProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStrategyEngineDefinitionProvider, SmaStrategyDefinitionProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStrategyEngineDefinitionProvider, DesignerStrategyDefinitionProvider>());
        services.TryAddSingleton<StrategyEngineRegistry>();
        services.TryAddSingleton<StrategyEngineValidationService>();
        services.TryAddSingleton<ISecurityReferenceLookup, SecurityMasterSecurityReferenceLookup>();
        services.TryAddSingleton<PortfolioReadService>();
        services.AddBookReceiptQueueServices(ResolveWorkstationDataDirectory);
        if (!services.Any(static descriptor =>
                descriptor.ServiceType == typeof(IAssetOperationsProjectionStore)))
        {
            services.TryAddSingleton<InMemoryAssetOperationsProjectionStore>();
            services.TryAddSingleton<IAssetOperationsProjectionStore>(sp =>
                sp.GetRequiredService<InMemoryAssetOperationsProjectionStore>());
        }
        services.TryAddSingleton<IInstrumentPositionProjectionStore>(sp =>
            sp.GetService<IAssetOperationsProjectionStore>() as IInstrumentPositionProjectionStore
            ?? throw new InvalidOperationException(
                "The configured Asset Operations projection store must also implement " +
                $"{nameof(IInstrumentPositionProjectionStore)}."));
        services.TryAddSingleton<IAssetAccountingEventProjectionStore>(sp =>
            sp.GetService<IAssetOperationsProjectionStore>() as IAssetAccountingEventProjectionStore
            ?? throw new InvalidOperationException(
                "The configured Asset Operations projection store must also implement " +
                $"{nameof(IAssetAccountingEventProjectionStore)}."));
        services.TryAddSingleton<IAssetOperationsCommandService, AssetOperationsProjectionCommandService>();
        services.TryAddSingleton<IAssetOperationsQueryService, AssetOperationsReadService>();
        services.TryAddSingleton<IFactorPaydownProjectionService, FactorPaydownProjectionService>();
        services.TryAddSingleton<IPortfolioCashBalanceProvider, PortfolioLedgerCashBalanceProvider>();
        services.TryAddSingleton<IPortfolioCashLadderQueryService, PortfolioCashLadderReadService>();
        services.TryAddSingleton<BondExerciseNoticeReadService>();
        // Durable account forecast state is explicitly provisioned by operations, never on reads or capture.
        services.TryAddSingleton<FileAccountCashForecastStore>(sp =>
            new FileAccountCashForecastStore(sp.GetRequiredService<StorageOptions>().RootPath));
        services.TryAddSingleton<IAccountCashForecastStore>(sp => sp.GetRequiredService<FileAccountCashForecastStore>());
        services.TryAddSingleton<IAccountCashForecastService, AccountCashForecastService>();
        services.TryAddSingleton<ISecurityMasterOperationalReadinessService, SecurityMasterOperationalReadinessService>();
        services.TryAddSingleton<IMultiAssetCoverageReadService, MultiAssetCoverageReadService>();
        services.TryAddSingleton<LedgerReadService>();
        services.TryAddSingleton<IStrategyRunLedgerSource, PostedStrategyRunLedgerSource>();
        services.TryAddSingleton<StrategyRunReadService>();
        services.TryAddSingleton<StrategyRunComparisonService>();
        services.TryAddSingleton<AuditTrailExplorerService>();
        services.TryAddSingleton<IFinancialRecordExplorerSavedViewStore>(sp =>
            new FileFinancialRecordExplorerSavedViewStore(
                ResolveWorkstationDataDirectory(sp),
                sp.GetRequiredService<ILogger<FileFinancialRecordExplorerSavedViewStore>>()));
        services.TryAddSingleton<FinancialRecordExplorerReadService>();
        AddServicerStatements(services, configuration);
        services.TryAddSingleton<DirectLendingOperationsReadService>();
        services.TryAddSingleton<CashFlowProjectionService>();
        services.TryAddSingleton<StrategyRunContinuityService>();
        services.TryAddSingleton<BacktestInstrumentSupportService>();
        services.TryAddSingleton<IBacktestPreflightService, BacktestPreflightService>();
        services.TryAddSingleton(BrokerageConnectionOptions.RobinhoodFromConfiguration(configuration));
        services.TryAddSingleton<BrokerageConnectionService>();
        services.TryAddSingleton<AlpacaBrokerageConnectionService>();
        services.AddDefaultProviderSetupHandlers();
        services.TryAddSingleton<IProviderSetupRegistry, ProviderSetupRegistry>();
        services.TryAddSingleton<ProviderRuntimeCredentialMutationGuard>(sp => new(
            sp.GetRequiredService<ConfigStore>().CoreStore,
            sp.GetRequiredService<ProviderCredentialOwnershipPolicy>(),
            sp.GetService<IProviderRuntimeCredentialApplier>(), sp.GetService<ProviderRuntimeCredentialApplicationTracker>()));
        services.TryAddSingleton<ProviderConnectionLifecycleService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderConnectionVerifier, LifecycleProviderConnectionVerifier>()); // certification uses each connection's own scoped credentials
        services.TryAddSingleton<ProviderConnectionTemplateService>();
        services.AddHttpClient(ProviderConnectionLifecycleService.TemplateProbeClientName)
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<ProviderReadinessService>();
        // These runtimes do not carry a trusted tenant/connection per import, statement or Plaid item.
        // Keep them legacy-only until that ownership is propagated through their full workflows.
        services.TryAddSingleton<LegacyProviderRuntimeCredentialStore>(sp => new(
            sp.GetRequiredService<ConfigStore>().CoreStore,
            sp.GetRequiredService<Meridian.DataIntegration.Credentials.IProviderCredentialStore>(),
            sp.GetRequiredService<ProviderCredentialOwnershipPolicy>()));
        services.TryAddKeyedSingleton<Meridian.DataIntegration.Credentials.IProviderCredentialStore>(
            ProviderCredentialStoreServiceKeys.LegacyRuntime, (sp, _) =>
                sp.GetService<Meridian.Application.UI.ConfigStore>() is null
                    || sp.GetService<Meridian.DataIntegration.Credentials.IProviderCredentialStore>() is null
                    ? null! : sp.GetRequiredService<LegacyProviderRuntimeCredentialStore>());
        services.TryAddSingleton<IQuickBooksOnlineConnectionStore>(sp => new QuickBooksOnlineProviderCredentialConnectionStore(
            sp.GetRequiredService<LegacyProviderRuntimeCredentialStore>()));
        services.AddHttpClient<IQuickBooksOnlineClient, QuickBooksOnlineHttpClient>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAccountingSystemProvider, QuickBooksFixtureAccountingProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAccountingSystemProvider, XeroFixtureAccountingProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAccountingSystemProvider, NetSuiteFixtureAccountingProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAccountingSystemProvider, QuickBooksOnlineAccountingProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAccountingSystemProvider,
            Meridian.FinancialOperations.AccountingSystem.TrialBalanceExchange.TrialBalanceFileAccountingProvider>());
        services.AddHttpClient("external-gl-read-only")
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<XeroAccountingProvider>(sp => new XeroAccountingProvider(
            sp.GetRequiredService<LegacyProviderRuntimeCredentialStore>(), sp.GetRequiredService<IHttpClientFactory>().CreateClient("external-gl-read-only")));
        services.TryAddSingleton<NetSuiteAccountingProvider>(sp => new NetSuiteAccountingProvider(
            sp.GetRequiredService<LegacyProviderRuntimeCredentialStore>(), sp.GetRequiredService<IHttpClientFactory>().CreateClient("external-gl-read-only")));
        services.AddSingleton<IAccountingSystemProvider>(sp => sp.GetRequiredService<XeroAccountingProvider>());
        services.AddSingleton<IAccountingSystemProvider>(sp => sp.GetRequiredService<NetSuiteAccountingProvider>());
        // Imports, mapping profiles and certified export packages survive a restart.
        services.TryAddSingleton(sp => new AccountingSystemIntegrationStateStore(
            Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "external-gl")));
        services.TryAddSingleton<AccountingSystemIntegrationService>();
        services.TryAddSingleton<ExternalGlReviewService>();
        services.AddSingleton<Meridian.Contracts.Workstation.IFinancialCloseContributor>(sp =>
            new ExternalGlReviewService.CloseControl(sp.GetRequiredService<AccountingSystemIntegrationStateStore>(),
                sp.GetRequiredService<ExternalGlReviewService>));
        if (configuration.IsConfigured("MERIDIAN_LEDGER_CONNECTION_STRING"))
        {
            services.TryAddSingleton<IQuickBooksPostingConnectionResolver>(sp => sp.GetRequiredService<ProviderConnectionLifecycleService>());
            services.AddHttpClient("external-gl-posting", client => client.Timeout = TimeSpan.FromSeconds(20))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
            services.TryAddSingleton<IExternalGlPostingProvider>(sp =>
            {
                var client = sp.GetRequiredService<IHttpClientFactory>().CreateClient("external-gl-posting");
                return new QuickBooksOnlinePostingProvider(sp.GetRequiredService<IQuickBooksPostingConnectionResolver>(),
                    new QuickBooksOnlineHttpClient(client), client);
            });
            services.TryAddSingleton<ExternalGlPostingService>();
            services.TryAddSingleton<ExternalGlPostingDispatcher>();
            services.TryAddSingleton<IExternalGlConfirmationGate>(sp => sp.GetRequiredService<PostgresLedgerJournalStore>());
            services.AddHostedService<ExternalGlPostingHostedService>();
        }
        services.TryAddSingleton<IOnboardingWorkspaceStore>(sp => new FileOnboardingWorkspaceStore(
            Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "onboarding-workspaces.json")));
        services.TryAddSingleton<OnboardingComparisonSource>();
        services.TryAddSingleton<IOnboardingSourceProvider>(sp => sp.GetRequiredService<OnboardingComparisonSource>());
        services.TryAddSingleton<IOnboardingOpeningSourceReader>(sp =>
            new OnboardingOpeningSourceReader(sp.GetService<AccountingSystemIntegrationService>()));
        services.TryAddSingleton<IOnboardingOpeningStateProvider>(sp =>
            new OnboardingOpeningStateSource(sp.GetService<IAccountQueryService>(),
                sp.GetService<ICloseReadinessSubjectSource>(), sp.GetService<IFundProfileTenancyRegistry>()));
        services.TryAddSingleton<OnboardingWorkspaceService>(sp => new OnboardingWorkspaceService(
            sp.GetRequiredService<IOnboardingWorkspaceStore>(),
            sp.GetRequiredService<IOnboardingSourceProvider>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<IOnboardingOpeningSourceReader>(),
            sp.GetService<IOnboardingOpeningStateProvider>()));
        // Shadow-mode onboarding: a shadow book cannot release or hard-close as the book of record.
        services.TryAddSingleton<IBookOfRecordGuard>(sp =>
            new OnboardingBookOfRecordGuard(sp.GetRequiredService<IOnboardingWorkspaceStore>()));
        services.TryAddSingleton<IAccountingMigrationRunArtifactStore>(sp =>
            new FileAccountingMigrationRunArtifactStore(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "migration-run-artifacts.json"),
                sp.GetRequiredService<ILogger<FileAccountingMigrationRunArtifactStore>>()));
        services.TryAddSingleton<FileAccountingMigrationRunWorkerPlanStore>(sp =>
            new FileAccountingMigrationRunWorkerPlanStore(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "migration-run-worker-plans.json"),
                sp.GetRequiredService<ILogger<FileAccountingMigrationRunWorkerPlanStore>>()));
        services.TryAddSingleton<IAccountingMigrationRunWorkerPlanStore>(sp =>
            sp.GetRequiredService<FileAccountingMigrationRunWorkerPlanStore>());
        services.TryAddSingleton<IAccountingMigrationRunWorkerPlanWriter>(sp =>
            sp.GetRequiredService<FileAccountingMigrationRunWorkerPlanStore>());
        services.TryAddSingleton<AccountingMigrationRunExecutionService>();
        services.TryAddSingleton<IAccountingTenantAdministrationProfileStore>(sp =>
            new FileAccountingTenantAdministrationProfileStore(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "tenant-administration-profiles.json"),
                sp.GetRequiredService<ILogger<FileAccountingTenantAdministrationProfileStore>>()));
        services.TryAddSingleton<IAccountingProductionCertificationProfileStore>(sp =>
            new FileAccountingProductionCertificationProfileStore(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "production-certification-profiles.json"),
                sp.GetRequiredService<ILogger<FileAccountingProductionCertificationProfileStore>>()));
        services.TryAddSingleton<IAccountingProductionCertificationEvidenceAuthority,
            EvidenceVaultAccountingProductionCertificationEvidenceAuthority>();
        services.TryAddSingleton<AccountingProductionCertificationCommandService>();
        services.TryAddSingleton<AccountingProductionReadinessService>();
        services.AddDataProtection();
        services.TryAddSingleton<Meridian.Storage.FundAccounts.IFinancialCursorProtector, FinancialCursorProtector>();
        services.TryAddSingleton<IFinancialSyncCaller, HttpFinancialSyncCaller>();
        services.TryAddSingleton(sp => new FinancialSyncMonitorService(
            sp.GetRequiredService<PlaidSyncScopeResolver>(), sp.GetRequiredService<IPlaidConnectionRepository>(),
            sp.GetService<Meridian.Storage.FundAccounts.IFinancialSyncStore>(),
            (request, recovery, ct) => sp.GetRequiredService<PlaidWorkstationService>()
                .SyncGovernedAsync(request, false, recovery, ct)));
        services.TryAddSingleton(ResolvePlaidOptions);
        services.TryAddSingleton<IPlaidConnectionRepository>(sp =>
            new FilePlaidConnectionRepository(ResolveWorkstationDataDirectory(sp), sp.GetRequiredService<IAtomicFileWriter>()));
        services.TryAddSingleton<IPlaidClient>(sp =>
            new PlaidHttpClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(PlaidHttpClient))));
        services.TryAddSingleton(sp => new PlaidSyncScopeResolver(
            sp.GetRequiredService<Meridian.Application.UI.ConfigStore>(),
            sp.GetRequiredService<Meridian.DataIntegration.Credentials.IProviderCredentialStore>(),
            sp.GetRequiredService<IFinancialSyncCaller>(),
            sp.GetService<IFundAccountService>(), sp.GetRequiredService<PlaidOptions>(),
            PlaidConnectionBinding.Read(hostConfiguration ?? sp.GetService<IConfiguration>() ?? new ConfigurationBuilder().Build()),
            sp.GetRequiredService<ProviderCredentialOwnershipPolicy>()));
        services.TryAddSingleton(sp => new PlaidWorkstationService(
            sp.GetRequiredService<IPlaidClient>(), sp.GetRequiredService<IPlaidConnectionRepository>(),
            sp.GetRequiredService<LegacyProviderRuntimeCredentialStore>(), sp.GetRequiredService<PlaidOptions>(),
            sp.GetRequiredService<ILogger<PlaidWorkstationService>>(), sp.GetService<IFundAccountService>(), sp.GetService<Meridian.FinancialOperations.Banking.IBankingService>(),
            sp.GetRequiredService<PlaidSyncScopeResolver>(), sp.GetService<Meridian.Storage.FundAccounts.IFinancialSyncStore>()));
        services.TryAddSingleton<IPlaidIngestionService>(sp => sp.GetRequiredService<PlaidWorkstationService>());
        services.AddHostedService<FinancialSyncRecoveryWorker>();
        services.AddHostedService<FinancialActivityDispatcher>();
        services.TryAddSingleton<IPlaidTransferService>(sp => sp.GetRequiredService<PlaidWorkstationService>());
        services.TryAddSingleton(sp => new BankFeedTransportService(
            sp.GetRequiredService<IFundAccountService>(),
            sp.GetServices<IEtlSourceReader>(),
            sp.GetService<IPlaidIngestionService>(),
            sp.GetService<StatementPublicationCoordinator>(),
            sp.GetService<Meridian.FinancialOperations.Reconciliation.Connectors.StatementMappingProfileCatalog>(),
            sp.GetService<Meridian.Contracts.Tenancy.IFundProfileTenancyRegistry>()));
        services.TryAddSingleton(sp => configuration.UsesEnvironment
            ? BrokeragePortfolioSyncOptions.Default
            : BrokeragePortfolioSyncOptions.Default with
            {
                RootDirectory = Path.Combine(ResolveWorkstationDataDirectory(sp), "brokerage-sync")
            });
        services.TryAddSingleton<BrokeragePortfolioSyncService>();
        services.TryAddSingleton<BrokerageExecutionReconciliationService>();
        services.TryAddSingleton<EquityOrderSessionPolicy>(sp => new EquityOrderSessionPolicy(
            sp.GetService<ContractSecurityMasterQueryService>(), sp.GetService<TimeProvider>()));
        services.TryAddSingleton<Meridian.Execution.Sdk.IOrderSessionPolicy>(sp => sp.GetRequiredService<EquityOrderSessionPolicy>());
        services.TryAddSingleton<Meridian.Execution.Sdk.IOrderInstrumentCoverageSource>(sp => sp.GetRequiredService<EquityOrderSessionPolicy>());
        services.TryAddSingleton<Meridian.Execution.Sdk.IOrderMarketReferenceSource, FeedOrderMarketReferenceSource>();
        services.TryAddSingleton<ExecutionJournal>(sp => new ExecutionJournal(
            Path.Combine(ResolveWorkstationDataDirectory(sp), "execution", "journal"))
        {
            PaperBookIdentitySource = () => (sp.GetService<Meridian.Execution.Models.IPortfolioState>() as PaperTradingPortfolio)?.BookId,
            OpeningEvidenceSource = (accountId, scope) =>
            {
                var gateway = sp.GetRequiredService<Meridian.Execution.Sdk.IExecutionGateway>();
                if (gateway is Meridian.Execution.Sdk.IBrokerageConnectionState connection)
                {
                    var live = sp.GetRequiredService<LiveBrokeragePortfolioSyncService>();
                    var status = live.GetStatus(accountId);
                    var snapshot = live.GetRiskSnapshot(accountId);
                    return connection.ScopeIdentity == scope && status.IsReady && snapshot is not null
                        ? new JournalOpeningEvidence(true, snapshot.Positions.All(position => position.Quantity == 0m), snapshot.RetrievedAt, "Reconciled broker opening positions") : null;
                }
                var portfolio = sp.GetService<Meridian.Execution.Models.IPortfolioState>();
                return portfolio is PaperTradingPortfolio paper && paper.Positions.Count == 0
                    ? new JournalOpeningEvidence(true, true, DateTimeOffset.UtcNow, "Authoritative local paper book is flat before first dispatch") : null;
            }
        });
        services.TryAddSingleton<Meridian.Execution.Sdk.IOrderPreviewService>(sp =>
            sp.GetService<Meridian.Execution.Sdk.IExecutionGateway>() is null || sp.GetService<Meridian.Execution.Sdk.IOrderManager>() is null
                ? null! : ActivatorUtilities.CreateInstance<OrderPreviewService>(sp));
        services.TryAddSingleton<ExecutionAlertService>();
        services.TryAddSingleton<StrategyRunParityService>();
        services.TryAddSingleton<ExecutionWorkflowWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<ExecutionWorkflowWorker>());
        services.AddHostedService<ExecutionWebhookWorker>();
        services.AddHttpClient("execution-webhook", client => client.Timeout = TimeSpan.FromSeconds(15))
            // The webhook URL is operator-supplied. Dial only public addresses, checked at connect
            // time, so the workstation cannot be used to POST to loopback, private, or
            // link-local (cloud metadata) hosts — including via a host name that resolves there.
            .ConfigurePrimaryHttpMessageHandler(() =>
                Meridian.Application.Integrations.ProviderIntegrationHttpClientTransport.CreatePublicOnlyHandler());
        services.TryAddSingleton<Meridian.Execution.Sdk.IOrderConnectionAuthority>(sp =>
            new Meridian.Application.ProviderRouting.ConfiguredOrderConnectionAuthority(
                sp.GetRequiredService<ConfigStore>().CoreStore,
                sp.GetRequiredService<ILogger<Meridian.Application.ProviderRouting.ConfiguredOrderConnectionAuthority>>()));
        services.TryAddSingleton<Meridian.Execution.Sdk.IOrderAccountPermissionSource>(sp => sp.GetRequiredService<LiveBrokeragePortfolioSyncService>());
        services.TryAddSingleton(sp => new LiveBrokeragePortfolioSyncService(
            () => sp.GetService<Meridian.Execution.Sdk.IExecutionGateway>() as Meridian.Execution.Sdk.IBrokerageGateway,
            sp.GetService<Meridian.Execution.Sdk.IOrderManager>,
            sp.GetRequiredService<BrokerageExecutionReconciliationService>(),
            sp.GetService<TimeProvider>(),
            securityMaster: sp.GetService<ContractSecurityMasterQueryService>()));
        services.TryAddSingleton(sp =>
        {
            var gatewayId = sp.GetService<Meridian.Execution.Sdk.IExecutionGateway>()?.GatewayId ?? "paper";
            var gatewayPath = Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(gatewayId);
            return new FileBrokerageOrderRecoveryStore(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "execution", gatewayPath, "broker-orders.json"), gatewayId);
        });
        services.TryAddSingleton<ProviderLedgerReconciliationService>();
        services.TryAddSingleton(sp => new PaperSessionDailyReconciliationStore(
            Path.Combine(ResolveWorkstationDataDirectory(sp), "paper-reconciliation")));
        // The shipped host composes from the environment and registers its layered settings only as
        // IConfiguration, so fall back to that; an explicit host configuration stays authoritative.
        services.TryAddSingleton(sp => ProviderLedgerDailyReconciliationOptions.FromConfiguration(
            configuration.HostConfiguration ?? sp.GetService<IConfiguration>()));
        services.AddHostedService<ProviderLedgerDailyReconciliationWorker>();
        services.AddThreeWayReconciliationServices(hostConfiguration,
            sp => Path.Combine(ResolveWorkstationDataDirectory(sp), "three-way-reconciliation"));
        services.TryAddSingleton(sp => new MarginCertificationStore(ResolveWorkstationDataDirectory(sp)));
        services.TryAddSingleton<MarginControlCenterReadService>();
        services.TryAddSingleton(sp => new Meridian.Risk.Scenarios.MarginStressRunStore(ResolveWorkstationDataDirectory(sp)));
        services.TryAddSingleton<Meridian.Risk.Scenarios.IMarginStressBaselineSource, MarginControlStressBaselineSource>();
        services.TryAddSingleton<Meridian.Risk.Scenarios.MarginStressScenarioService>();
        // Reconcile statement runs against Meridian's own retained account records (positions + cash +
        // journal-projected ledger transactions) instead of the fail-closed empty book. Replace (not
        // TryAdd) so this wins over the EmptyInternalReconciliationPopulationProvider that
        // AddStatementReconciliationServices registers via TryAddSingleton, regardless of composition
        // order. The transaction source projects posted journals when a durable ILedgerJournalStore is
        // composed (Postgres); without one it fails closed to an empty population, so transaction
        // breaks keep the informational internal-transaction-population-unavailable classification
        // instead of blocking the close on a book Meridian does not retain.
        services.TryAddSingleton<IInternalLedgerTransactionSource, LedgerJournalInternalTransactionSource>();
        services.Replace(ServiceDescriptor.Singleton<IInternalReconciliationPopulationProvider, RetainedInternalReconciliationPopulationProvider>());
        // Normalize cross-currency statement lines against their base-currency internal balance using an
        // operator-maintained FX rate table (reconciliation/fx-rates.json under the data root) instead of
        // the identity-only default that fails every genuine cross-currency line closed to a break. A
        // missing or empty table preserves that fail-closed behavior until rates are supplied.
        services.Replace(ServiceDescriptor.Singleton<IReconciliationFxRateProvider>(sp =>
            FileReconciliationFxRateProvider.Load(
                sp.GetRequiredService<StorageOptions>().RootPath,
                sp.GetService<ILoggerFactory>()?.CreateLogger(typeof(FileReconciliationFxRateProvider).FullName!))));
        // Resolve the run's selected tolerance profile from the governed, versioned profile store
        // (reconciliation/tolerance-profile-store.json, seeded once from the older hand-edited
        // tolerance-profiles.json), so a run configured with a registered non-default profile is matched
        // with that profile's current version and a saved revision applies without a restart; an unknown
        // id fails closed at the workflow rather than silently applying the default.
        services.TryAddSingleton(sp => new StatementToleranceProfileStore(sp.GetRequiredService<StorageOptions>().RootPath));
        services.Replace(ServiceDescriptor.Singleton<IStatementToleranceProfileProvider>(sp =>
            sp.GetRequiredService<StatementToleranceProfileStore>()));
        services.TryAddSingleton<FundAccountCloseReadinessService>();

        services.AddPromotionTrustEvidenceServices();
        services.TryAddSingleton<TradingOperatorReadinessService>();
        services.TryAddSingleton<ITradingOperatorReadinessProvider>(sp =>
            sp.GetRequiredService<TradingOperatorReadinessService>());
        services.TryAddSingleton<ILiveOrderReadinessGate, TradingOperatorLiveOrderReadinessGate>();
        services.TryAddSingleton<CollateralExposureService>();
        // First-run posture: with no operator snapshot on disk, every portfolio-aware rail
        // starts armed at the conservative ceilings rather than unconfigured — a fresh install
        // must not route any quantity at any price. A host (or test) that registers its own
        // RiskRuleRuntimeOptions first keeps full control, and any persisted operator snapshot
        // — including an explicit clear — always wins over these defaults.
        services.TryAddSingleton(RiskRuleRuntimeOptions.Default with
        {
            FirstRunDefaults = RiskRuleFirstRunDefaults.Conservative
        });
        services.TryAddSingleton<RiskRuleRuntimeService>();
        // Cross-strategy portfolio aggregation: the registry tracks every active run's
        // portfolio; the host paper portfolio is pre-registered so the aggregate surface
        // (and the exposure feed below) reflects the workstation book even before
        // strategy runs register their own portfolios.
        services.TryAddSingleton<PortfolioRegistry>(sp =>
        {
            var registry = new PortfolioRegistry();
            if (sp.GetService<Meridian.Execution.Models.IPortfolioState>() is
                Meridian.Execution.Models.IMultiAccountPortfolioState hostPortfolio)
            {
                registry.Register("workstation-paper", hostPortfolio);
            }

            return registry;
        });
        services.AddPortfolioAccountingReconciliation().AddReconciliationBreakAdjustment();
        services.TryAddSingleton<IAggregatePortfolioService, AggregatePortfolioService>();
        // Exposure feed for the portfolio-aware rules: sourced from the same aggregation
        // service the Portfolio workspace reports, so enforcement and display agree.
        services.TryAddSingleton<Meridian.Risk.IPortfolioExposureProvider>(sp =>
            new AggregatePortfolioExposureProvider(
                sp.GetRequiredService<IAggregatePortfolioService>(),
                sp.GetService<Meridian.Execution.Models.IPortfolioState>(),
                sp.GetService<PortfolioRegistry>(),
                sp.GetService<Meridian.Domain.Collectors.QuoteCollector>(),
                sp.GetService<Meridian.Domain.Collectors.TradeDataCollector>(),
                // Lazy accessor, not a constructor dependency: the OMS depends on the risk
                // validator that consumes this provider, so resolving it eagerly would
                // close a DI cycle. Working orders still reserve their exposure.
                orderManagerAccessor: sp.GetService<Meridian.Execution.Sdk.IOrderManager>,
                // The stop-trigger reference is read from the matcher's own observation rather
                // than rebuilt from the collectors, so the guard that refuses wrong-side stops and
                // the engine that fires them cannot disagree about what a stop triggers on. Lazy
                // for the same DI-cycle reason as the order manager above.
                liveFeedAccessor: sp.GetService<Meridian.Execution.Interfaces.ILiveFeedAdapter>,
                // Only a paper composition may use the matcher's unfiltered observation for stop
                // triggers. Against a live broker no matcher decides the fill, and the feed cache
                // keeps prints indefinitely, so preferring a print there can measure a trigger
                // against a price the market left hours ago.
                // The OMS routes through IExecutionGateway; IOrderGateway is only a read-only view.
                paperMatchingIsAuthoritative: () =>
                    sp.GetService<Meridian.Execution.Sdk.IExecutionGateway>()
                        is Meridian.Execution.PaperTradingGateway,
                livePortfolioAccessor: sp.GetService<LiveBrokeragePortfolioSyncService>,
                // The same freshness window the paper gateways match under, built from the same
                // options instance, so the guard drops exactly the observations the matcher drops.
                paperObservationFreshness: Meridian.Execution.PaperMatching.PaperObservationFreshnessPolicy.From(
                    sp.GetService<Meridian.Execution.Adapters.PaperTradingGatewayOptions>())));
        // Governed-approval queue for escalated orders (severity outcome: Escalate parks).
        // Queue transitions persist atomically so parked approvals survive restarts.
        services.TryAddSingleton<RiskEscalationQueueService>(sp => new RiskEscalationQueueService(
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RiskEscalationQueueService>>(),
            sp.GetService<ExecutionAuditTrailService>(),
            sp.GetService<RiskEscalationQueueOptions>()));
        services.TryAddSingleton<Meridian.Execution.Services.IRiskEscalationQueue>(sp =>
            sp.GetRequiredService<RiskEscalationQueueService>());
        // On-trip kill switch: when a Critical rule trips the circuit breaker automatically,
        // the same cancel-all sweep the operator breaker endpoint performs must empty the open
        // book — a halt that only blocks new submissions leaves resting orders filling. The
        // order manager is reached through a lazy accessor, not a constructor dependency: the
        // OMS depends on the risk validator that holds this handler, so resolving it eagerly
        // would close a DI cycle (same pattern as orderManagerAccessor above).
        services.TryAddSingleton<Meridian.Risk.ICircuitBreakerTripHandler>(sp =>
            new Meridian.Risk.KillSwitchSweepTripHandler(
                orderManagerAccessor: sp.GetService<Meridian.Execution.Sdk.IOrderManager>,
                logger: sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meridian.Risk.KillSwitchSweepTripHandler>>(),
                auditTrail: sp.GetService<ExecutionAuditTrailService>()));
        // Enforced pre-trade risk path: Meridian.Risk's CompositeRiskValidator is the
        // IRiskValidator the OMS invokes before routing an order, composed of the operator-tuned
        // guardrails (thresholds sourced live from RiskRuleRuntimeService and the operator
        // controls, so the dashboard and the enforcement can never disagree) plus any additional
        // IRiskRule registrations a host contributes. Rules run in registration order: drawdown
        // circuit breaker, order-rate throttle, the position-limit back-stop (position
        // limits are also enforced upstream by the operator-controls gate with its
        // manual-override semantics), then the portfolio-aware gross-exposure,
        // symbol-concentration, and order-notional rules fed from the aggregate portfolio.
        // Severities map to real outcomes: Warning flags, Error rejects, Escalate parks the
        // order in the governed-approval queue, Critical also trips the execution circuit breaker.
        services.TryAddSingleton<Meridian.Execution.IRiskValidator>(sp =>
        {
            var runtime = sp.GetRequiredService<RiskRuleRuntimeService>();
            var orderRateThrottle = new Meridian.Risk.Rules.OrderRateThrottle(
                () => runtime.MaxOrdersPerMinute,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meridian.Risk.Rules.OrderRateThrottle>>());

            // Point the dashboard at the instance that enforces, so the reported rate is the number
            // the gate will compare against the ceiling rather than a reconstruction from audit
            // history that cannot see in-flight reservations.
            runtime.OrderRateUsageProbe = () => orderRateThrottle.CurrentUsage;

            var rules = new List<Meridian.Risk.IRiskRule>
            {
                new DrawdownGuardrailRule(runtime),
                orderRateThrottle,
                CreateRequiredLiveLimitsRule(sp, runtime),
            };

            var operatorControls = sp.GetService<Meridian.Execution.Services.ExecutionOperatorControlService>();
            if (sp.GetService<Meridian.Execution.Sdk.IPositionTracker>() is { } positionTracker)
            {
                rules.Add(new Meridian.Risk.Rules.PositionLimitRule(
                    positionTracker,
                    () => operatorControls?.GetSnapshot().DefaultMaxPositionSize,
                    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meridian.Risk.Rules.PositionLimitRule>>(),
                    // Resolved per evaluation: the order manager depends on this validator.
                    () => sp.GetService<Meridian.Execution.Sdk.IOrderManager>()));
            }

            var exposureProvider = sp.GetRequiredService<Meridian.Risk.IPortfolioExposureProvider>();
            rules.Add(new Meridian.Risk.Rules.BrokeragePortfolioStateRule(exposureProvider));
            // Account entitlements (short, options, margin) come from the same broker snapshot.
            rules.Add(new Meridian.Risk.Rules.AccountEntitlementRule(exposureProvider));
            // Fat-finger runs ahead of the portfolio-aware rules (Priority -10) so a mistyped
            // order is attributed to the mistake rather than to whichever exposure ceiling its
            // inflated size happened to breach.
            rules.Add(new Meridian.Risk.Rules.FatFingerRule(
                exposureProvider,
                () => runtime.FatFingerThresholds,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meridian.Risk.Rules.FatFingerRule>>()));
            // Immediately behind the fat-finger band (Priority -9) and over the same shared price
            // limbs, so an order that is both mistyped and beyond the collar is refused as the typo
            // rather than offered a release for an order nobody meant to send.
            rules.Add(new Meridian.Risk.Rules.PriceCollarRule(
                exposureProvider,
                () => runtime.PriceCollarThresholds,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meridian.Risk.Rules.PriceCollarRule>>()));
            // Directly behind the parent price bands (Priority -8): bracket take-profit/stop-loss
            // child prices ride in metadata past both parent price rules, so this focused rule
            // runs the same fat-finger band over each child limb before dispatch. Price sanity
            // only — the limbs reserve no notional or exposure capacity (one-executes exit legs
            // close the parent's position; see the rule's remarks), and reservation-aware OCO
            // arithmetic remains future work.
            rules.Add(new Meridian.Risk.Rules.BracketChildLimbRule(
                exposureProvider,
                () => runtime.FatFingerThresholds,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meridian.Risk.Rules.BracketChildLimbRule>>()));
            rules.Add(new Meridian.Risk.Rules.GrossExposureRule(
                exposureProvider,
                () => runtime.MaxGrossExposure,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meridian.Risk.Rules.GrossExposureRule>>()));
            rules.Add(new Meridian.Risk.Rules.SymbolConcentrationRule(
                exposureProvider,
                () => runtime.MaxSymbolConcentrationPercent,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meridian.Risk.Rules.SymbolConcentrationRule>>()));
            rules.Add(new Meridian.Risk.Rules.OrderNotionalRule(
                exposureProvider,
                () => runtime.MaxOrderNotional,
                () => runtime.EscalateOrderNotional,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meridian.Risk.Rules.OrderNotionalRule>>()));

            // Each run's own share of the account, beside the account-wide limits above.
            if (sp.GetService<Meridian.Strategies.Live.StrategyRunBudgetRegistry>() is { } runBudgets)
            {
                rules.Add(new Meridian.Risk.Rules.StrategyRunBudgetRule(
                    runBudgets,
                    exposureProvider,
                    sp.GetService<Meridian.Execution.Sdk.IOrderManager>,
                    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meridian.Risk.Rules.StrategyRunBudgetRule>>()));
            }

            rules.AddRange(sp.GetServices<Meridian.Risk.IRiskRule>());
            return new Meridian.Risk.CompositeRiskValidator(
                rules,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meridian.Risk.CompositeRiskValidator>>(),
                operatorControls,
                sp.GetService<RiskEscalationQueueService>(),
                // Safe to resolve here: the handler defers its own IOrderManager lookup to trip
                // time, so constructing it does not re-enter the OMS -> validator DI chain.
                tripHandler: sp.GetService<Meridian.Risk.ICircuitBreakerTripHandler>());
        });
        services.TryAddSingleton<StrategyRunReviewPacketService>();
        services.TryAddSingleton<BacktestToLivePromoter>();
        services.TryAddSingleton<PromotionService>();
        services.TryAddSingleton<SecurityMasterDownstreamImpactReader>();
        services.TryAddSingleton<ISecurityMasterImpactReader>(sp => sp.GetRequiredService<SecurityMasterDownstreamImpactReader>());
        services.TryAddSingleton<ISecurityMasterBulkConflictCommand, SecurityMasterBulkConflictCommand>();
        services.TryAddSingleton<ISecurityMasterWorkbenchQueryService, SecurityMasterWorkbenchQueryService>();
        services.TryAddSingleton<ISecurityMasterImpactScopeAccessor, WorkstationImpactScopeAccessor>();
        services.TryAddSingleton<ISecurityMasterImpactPreviewStore>(sp =>
            new FileSecurityMasterImpactPreviewStore(Path.Combine(ResolveWorkstationDataDirectory(sp), "security-master", "impact-previews")));
        services.TryAddSingleton<Meridian.Application.Accounting.IPostedPriceReviewStore>(sp =>
            new Meridian.Application.Accounting.FilePostedPriceReviewStore(Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "posted-price-reviews")));
        services.TryAddScoped<ISecurityMasterImpactPreviewService>(sp =>
            sp.GetService<Meridian.Storage.SecurityMaster.ISecurityMasterStore>() is { } securityStore
                ? new SecurityMasterImpactPreviewService(sp.GetRequiredService<ISecurityMasterRevisionStore>(), securityStore,
                    sp.GetRequiredService<ISecurityMasterWorkbenchQueryService>(), sp.GetRequiredService<IAffectedLedgerBookResolver>(),
                    sp.GetRequiredService<ISecurityMasterCashFlowService>(), sp.GetRequiredService<ISecurityMasterImpactPreviewStore>(),
                    sp.GetRequiredService<IFundProfileTenancyRegistry>(), sp.GetService<Meridian.Storage.Ledger.ILedgerJournalStore>(),
                    sp.GetService<Meridian.ReferenceData.SecurityMaster.ISecurityAssetProfileCatalog>(),
                    sp.GetService<ISecurityMasterReleasedReportImpactQuery>(), validTime: sp.GetService<ISecurityTermsValidTimeReader>())
                : null!);

        // Durable governed-revision lifecycle state is process-wide, so it is a singleton consulted by
        // the scoped command service (publish refuses to run unless the revision is durably Approved).
        services.TryAddSingleton<
            Meridian.Application.SecurityMaster.ISecurityMasterRevisionStore,
            Meridian.Application.SecurityMaster.InMemorySecurityMasterRevisionStore>();
        services.TryAddScoped<
            Meridian.Application.SecurityMaster.ISecurityMasterWorkbenchCommandService,
            Meridian.Application.SecurityMaster.SecurityMasterWorkbenchCommandService>();
        // Bind the source-precedence ladder (and the rest of the workbench options) from configuration so
        // the conflict-authority policy ranks real deployment source systems. BindConfiguration registers a
        // reload-token source, so IOptionsMonitor reflects ladder changes without a restart.
        services
            .AddOptions<Meridian.Application.SecurityMaster.SecurityMasterWorkbenchOptions>()
            .BindConfiguration(Meridian.Application.SecurityMaster.SecurityMasterWorkbenchOptions.SectionName);
        // The governance requirements seam: SecurityMasterService enforces the governed-amendment
        // policy over it on its operator-direct path, the command service reads independent review
        // from it, and the routes consult it so they can refuse before reading the request's security.
        services.AddSecurityMasterGovernanceRequirements();
        services.AddSecurityMasterOperatorWorkflows();
        // Phase 3 period-aware propagation: the ledger accounting-period status is the lock
        // authority (default-deny → HardClosed when indeterminate). The restatement resolver routes a
        // closed-period edit into a governed restatement proposal rather than a silent mutation; the
        // canonical reporting governance does not yet expose a security-to-released-run candidate
        // query. Fail closed as indeterminate instead of consulting the retired, empty report-pack
        // workflow authority and incorrectly reporting no soft-closed restatement.
        services.TryAddScoped<
            Meridian.Application.SecurityMaster.ILedgerPeriodLockReader,
            Meridian.Application.SecurityMaster.LedgerPeriodLockReader>();
        services.TryAddScoped<
            Meridian.Application.SecurityMaster.IRestatementCandidateResolver,
            Meridian.Application.SecurityMaster.IndeterminateRestatementCandidateResolver>();
        services.TryAddScoped<
            Meridian.Application.SecurityMaster.IPeriodAwareRestatementResolver,
            Meridian.Application.SecurityMaster.PeriodAwareRestatementResolver>();
        // Publish-time feed for SecurityMasterRevisionPublishedEvent.AffectedLedgerBookIds: maps an
        // impacted fund profile to its durable ledger books so period-aware routing has books to check.
        services.TryAddScoped<
            Meridian.Application.SecurityMaster.IAffectedLedgerBookResolver,
            Meridian.Application.SecurityMaster.LedgerBookAffectedResolver>();
        // Ordered published-revision side-effect fan-out: canonical merge (Order=5) then projection
        // rebuild (Order=10) then coverage invalidation (Order=20). The merge emits a complete
        // economic-definition amendment for approved assetSpecificTerms.* field edits so the
        // correction reaches the golden record (and therefore cash flow, amortization, pricing, and
        // NAV) before the rebuild refreshes the projection. The period-aware restatement decision is
        // resolved separately by the command service (it returns candidates the void handler seam
        // cannot). The coverage read path is currently uncached, so the invalidator defaults to a no-op.
        services.TryAddScoped<
            Meridian.Application.SecurityMaster.IMultiAssetCoverageInvalidator,
            Meridian.Application.SecurityMaster.NullMultiAssetCoverageInvalidator>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            Meridian.Application.SecurityMaster.ISecurityMasterRevisionPublishedHandler,
            Meridian.Application.SecurityMaster.ApprovedFieldEditCanonicalMergeHandler>());
        // Order=6: applies an approved historical identifier window proposal through the same
        // governed publication amender, keeping the proposed ValidFrom.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            Meridian.Application.SecurityMaster.ISecurityMasterRevisionPublishedHandler,
            Meridian.Application.SecurityMaster.ApprovedHistoricalIdentifierWindowHandler>());
        // Order=7: applies an approved identifier change (ticker rename, CUSIP change) as a primary-
        // identifier rotation through the same governed publication amender.
        // Review Priority 3: an approved creation draft creates the security (Order 4, before every
        // handler that needs the canonical record).
        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            Meridian.Application.SecurityMaster.ISecurityMasterRevisionPublishedHandler,
            Meridian.Application.SecurityMaster.ApprovedSecurityCreationHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            Meridian.Application.SecurityMaster.ISecurityMasterRevisionPublishedHandler,
            Meridian.Application.SecurityMaster.ApprovedIdentifierChangeHandler>());
        // Accepted SymbolChange/NameChange corporate actions open identifier-change proposals for an
        // independent operator to approve (review Priority 2 step 2). Absent without a Security Master store.
        services.TryAddScoped(sp => sp.GetService<Meridian.Storage.SecurityMaster.ISecurityMasterStore>() is { } routerStore
            ? new Meridian.Application.SecurityMaster.CorporateActions.CorporateActionIdentifierChangeRouter(
                sp.GetRequiredService<Meridian.Application.SecurityMaster.ISecurityMasterWorkbenchCommandService>(),
                sp.GetRequiredService<Meridian.Application.SecurityMaster.ISecurityMasterRevisionStore>(),
                routerStore,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meridian.Application.SecurityMaster.CorporateActions.CorporateActionIdentifierChangeRouter>>())
            : null!);
        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            Meridian.Application.SecurityMaster.ISecurityMasterRevisionPublishedHandler,
            Meridian.Application.SecurityMaster.Rebuild.SecurityProjectionRebuildHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            Meridian.Application.SecurityMaster.ISecurityMasterRevisionPublishedHandler,
            Meridian.Application.SecurityMaster.CoverageInvalidationHandler>());
        services.TryAddSingleton<NavAttributionService>();
        // Client-grade PDF/XLSX report rendering (QuestPDF/ClosedXML). Registering the concrete
        // renderer for the ILedgerReportBinaryRenderer seam flips governed ledger exports off the
        // dependency-free plain-text fallback so the governed pack is the client deliverable. The
        // shared export service is the single seam both the browser and WPF workstations route
        // through when turning a governed report pack into client deliverables.
        services.AddFinancialReportDocumentRenderer();
        services.TryAddSingleton(sp => new LedgerClientReportExportService(
            sp.GetService<Meridian.Ledger.ILedgerReportBinaryRenderer>()));
        services.TryAddSingleton<ReportGenerationService>();
        services.TryAddSingleton<InvestmentAccountingTransactionLabService>();
        services.TryAddSingleton<ReportPackValidationService>();
        var reportingConnectionString = configuration["MERIDIAN_REPORTING_CONNECTION_STRING"]
            ?? configuration.GetConnectionString("MERIDIAN_LEDGER_CONNECTION_STRING");
        if (isProductionComposition && string.IsNullOrWhiteSpace(reportingConnectionString))
        {
            throw new InvalidOperationException(
                "Production reporting authority requires MERIDIAN_REPORTING_CONNECTION_STRING " +
                "or MERIDIAN_LEDGER_CONNECTION_STRING. File-backed reporting runs and schedules " +
                "are supported only by non-production local/development composition.");
        }

        if (!string.IsNullOrWhiteSpace(reportingConnectionString))
        {
            services.TryAddSingleton(new ReportingArtifactStoreOptions
            {
                ConnectionString = reportingConnectionString,
                Schema = configuration["MERIDIAN_REPORTING_SCHEMA"] ?? "reporting"
            });
            services.TryAddSingleton<ReportingMigrationRunner>();
            services.TryAddSingleton<IReportingMigrationStartup, ReportingMigrationStartup>();
            services.TryAddSingleton<PostgresReportingDeploymentProbe>();
            services.TryAddSingleton<IReportingDeploymentProbe>(sp =>
                sp.GetRequiredService<PostgresReportingDeploymentProbe>());
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<
                    IHostedService,
                    WorkstationReportingMigrationHostedService>());
            services.TryAddSingleton<IReportingArtifactStore>(sp =>
                new PostgresReportingArtifactStore(sp.GetRequiredService<ReportingArtifactStoreOptions>()));
            if (!services.Any(static descriptor =>
                    descriptor.ServiceType
                    == typeof(IStatementReconciliationReportAuthorityStore)))
            {
                services.AddSingleton<IStatementReconciliationReportAuthorityStore>(sp =>
                    new PostgresStatementReconciliationReportAuthorityStore(
                        sp.GetRequiredService<ReportingArtifactStoreOptions>(),
                        sp.GetRequiredService<IReportingArtifactStore>()));
                services.TryAddSingleton<DurableStatementReconciliationAuthorityRegistration>();
            }
            services.TryAddSingleton<IReportingArtifactCatalog>(sp =>
                new PostgresReportingArtifactCatalog(sp.GetRequiredService<ReportingArtifactStoreOptions>()));
            services.TryAddSingleton<IReportingArtifactAuditStore>(sp =>
                new PostgresReportingArtifactAuditStore(sp.GetRequiredService<ReportingArtifactStoreOptions>()));
            services.TryAddSingleton<ReportingArtifactVaultService>();
            services.TryAddSingleton<IReportingGovernanceRepository>(sp =>
                new PostgresReportingGovernanceRepository(
                    sp.GetRequiredService<ReportingArtifactStoreOptions>()));
            // Retained comparisons require both the durable artifact store and governance graph.
            // Local hosts still start without Reporting authority; readiness-gated routes stay unavailable.
            services.TryAddSingleton<ReportingIncomeComparisonService>();
            services.TryAddSingleton<IFinancialDependencyIndex, PostgresFinancialDependencyIndex>();
            services.TryAddSingleton<IFinancialSecurityReportLookup, FinancialSecurityReportLookup>();
            services.TryAddSingleton<IFinancialCorrectionAuthority, ReportingFinancialCorrectionAuthority>();
            services.TryAddSingleton<ReportingFinancialImpactService>();
            services.TryAddSingleton<IReportingReviewMaterialityPolicyProvider, ConfiguredReportingReviewMaterialityPolicyProvider>();
            services.TryAddSingleton<ReportingRunReviewService>();
            services.TryAddSingleton<PostgresReportingReleaseConsistencyGate>(sp =>
                new PostgresReportingReleaseConsistencyGate(
                    sp.GetRequiredService<ReportingArtifactStoreOptions>()));
            services.TryAddSingleton<IReportingReleaseConsistencyGate>(sp =>
                sp.GetRequiredService<PostgresReportingReleaseConsistencyGate>());
            services.TryAddSingleton<ReportingGovernanceService>();
            services.TryAddSingleton<PostgresReportingReconciliationEvidenceStore>(sp =>
                new PostgresReportingReconciliationEvidenceStore(
                    sp.GetRequiredService<ReportingArtifactStoreOptions>()));
            services.TryAddSingleton<IReportingReconciliationEvidenceStore>(sp =>
                sp.GetRequiredService<PostgresReportingReconciliationEvidenceStore>());
            services.TryAddSingleton<IReportingReconciliationEvidenceRetentionStore>(sp =>
                sp.GetRequiredService<PostgresReportingReconciliationEvidenceStore>());
            services.TryAddSingleton<IReportingReconciliationEvidenceSource, ReportingReconciliationEvidenceSource>();
            services.TryAddSingleton<ReportingReconciliationEvidenceRetentionService>();
            services.TryAddSingleton<IReportingPrimaryDocumentRenderer>(sp =>
                new DocumentsReportingPrimaryDocumentRenderer(
                    sp.GetRequiredService<LedgerClientReportExportService>()));
            services.TryAddSingleton<IReportingCertifiedArtifactProducer>(sp =>
                new DeterministicReportingCertifiedArtifactProducer(
                    sp.GetRequiredService<IReportingPrimaryDocumentRenderer>(),
                    sp.GetRequiredService<IReportingCertifiedLedgerPresentationSource>()));
            services.TryAddSingleton<IReportingArtifactRetentionAuthorityProvider, ReportingArtifactRetentionAuthorityProvider>();
            services.TryAddSingleton<IReportingRestatementChangedLineResolver, GovernedReportingRestatementChangedLineResolver>();
            services.TryAddSingleton<IReportingRestatementCertificationInputProvider, GovernedReportingRestatementCertificationInputProvider>();
            services.TryAddSingleton<ReportingGovernanceCoordinatorService>();
            services.TryAddSingleton<IReportingGovernanceEndpointCoordinator>(sp =>
                sp.GetRequiredService<ReportingGovernanceCoordinatorService>());
            services.TryAddSingleton<IReportingAccessGrantStore>(sp =>
                new PostgresReportingAccessGrantStore(
                    sp.GetRequiredService<ReportingArtifactStoreOptions>()));
            services.TryAddSingleton<ReportingAccessGrantService>();
            services.TryAddSingleton<IReportingDeliveryStore>(sp =>
                new PostgresReportingDeliveryStore(
                    sp.GetRequiredService<ReportingArtifactStoreOptions>()));
            services.TryAddSingleton<IReportingRunStore>(sp =>
                new PostgresReportingRunStore(
                    sp.GetRequiredService<ReportingArtifactStoreOptions>()));
            services.TryAddSingleton<Meridian.Reporting.IReportingScheduleStore>(sp =>
                new PostgresReportingScheduleStore(
                    sp.GetRequiredService<ReportingArtifactStoreOptions>()));
            services.AddSecureReportingDistribution();
        }
        else
        {
            // Local/development compatibility only. The reporting capability and deployment
            // readiness gates identify these stores as non-authoritative and fail material
            // reporting closed until the complete PostgreSQL graph is configured.
            services.TryAddSingleton<ReportingRunStoreOptions>(sp =>
                new ReportingRunStoreOptions(Path.Combine(
                    ResolveWorkstationDataDirectory(sp),
                    "reporting",
                    "runs")));
            services.TryAddSingleton<IReportingRunStore>(sp =>
                new FileReportingRunStore(
                    sp.GetRequiredService<ReportingRunStoreOptions>(),
                    sp.GetRequiredService<ILogger<FileReportingRunStore>>()));
            services.TryAddSingleton<ReportingScheduleStoreOptions>(sp =>
                new ReportingScheduleStoreOptions(Path.Combine(
                    ResolveWorkstationDataDirectory(sp),
                    "reporting",
                    "reporting-schedules.json")));
            services.TryAddSingleton<Meridian.Reporting.IReportingScheduleStore>(sp =>
                new FileReportingScheduleStore(
                    sp.GetRequiredService<ReportingScheduleStoreOptions>(),
                    sp.GetRequiredService<ILogger<FileReportingScheduleStore>>()));
        }
        // Resolve the durable ledger dependencies only when a certification attempt is made. This
        // keeps lightweight hosts startable while preserving fail-closed behavior: a run cannot be
        // certified from fixtures or synthesized rows when the production ledger graph is absent.
        services.TryAddSingleton<ServiceProviderReportingAuthoritativeSource>();
        services.TryAddSingleton<IReportingAuthoritativeSource>(sp =>
            sp.GetRequiredService<ServiceProviderReportingAuthoritativeSource>());
        services.TryAddSingleton<IReportingCertifiedLedgerPresentationSource>(sp =>
            sp.GetRequiredService<ServiceProviderReportingAuthoritativeSource>());
        // The legacy report-pack workflow and query-token delivery stores are intentionally not
        // registered. Their mutation endpoints are retired; canonical lifecycle state belongs to
        // ReportingGovernanceService and canonical delivery state/receipts belong to
        // IReportingDeliveryStore.
        if (!isProductionComposition)
        {
            services.TryAddSingleton<ReportTemplateGovernanceStoreOptions>(sp =>
                new ReportTemplateGovernanceStoreOptions(Path.Combine(ResolveWorkstationDataDirectory(sp), "reporting", "report-templates.json")));
            services.TryAddSingleton<IReportTemplateGovernanceStore>(sp =>
                new FileReportTemplateGovernanceStore(
                    sp.GetRequiredService<ReportTemplateGovernanceStoreOptions>(),
                    sp.GetRequiredService<ILogger<FileReportTemplateGovernanceStore>>()));
        }
        services.TryAddSingleton<ReportTemplateRegistryService>();
        services.TryAddSingleton<DefaultReportingTemplateCatalog>();
        services.TryAddSingleton<IReportingStarterKitCatalog, DefaultReportingStarterKitCatalog>();
        services.TryAddSingleton(sp =>
            new GovernedReportingTemplateCatalog(
                sp.GetRequiredService<DefaultReportingTemplateCatalog>(),
                sp.GetRequiredService<ReportTemplateRegistryService>()));
        services.TryAddSingleton<IReportingTemplateCatalog>(sp =>
            sp.GetRequiredService<GovernedReportingTemplateCatalog>());
        // Derived security→report-line index backing the report-pack restatement candidate lookup. A
        // singleton so it shares the lifetime of the (singleton) workflow service that keeps it current;
        // it is rebuilt from the persisted workflow records on construction.
        services.TryAddSingleton<IReportPackSecurityLineIndex, InMemoryReportPackSecurityLineIndex>();
        services.TryAddSingleton<ReportPackWorkflowService>();
        services.TryAddSingleton<ReportWriterDatasetSourceService>();
        services.TryAddSingleton<ReportWriterGridArtifactService>();
        // Retained as a compatibility service for callers compiled against the earlier projection
        // seam. Canonical capital-account primary documents use the exact certified ledger pack.
        services.TryAddSingleton<IReportingPartnersCapitalSource>(sp =>
            new LedgerReportingPartnersCapitalSource(sp.GetService<ILedgerJournalStore>()));
        services.TryAddSingleton<ReportingOrchestrationRetentionOptions>();
        services.TryAddSingleton<IReportingOrchestrationService>(sp =>
            new ReportingOrchestrationService(
                sp.GetRequiredService<IReportingTemplateCatalog>(),
                new DeterministicReportingSectionRenderer(),
                () => DateTimeOffset.UtcNow,
                sp.GetRequiredService<IReportingRunStore>(),
                // Null until the report-run stream broadcaster is registered (D1d); the null-object
                // default keeps run execution unaffected in the meantime.
                sp.GetService<IReportingRunNotifier>(),
                partnersCapitalSource: null,
                retentionOptions: sp.GetRequiredService<ReportingOrchestrationRetentionOptions>()));
        if (!isProductionComposition)
        {
            services.TryAddSingleton<ReportingStarterKitStoreOptions>(sp =>
                new ReportingStarterKitStoreOptions(Path.Combine(ResolveWorkstationDataDirectory(sp), "reporting", "reporting-starter-kit.json")));
            services.TryAddSingleton<IReportingStarterKitStore>(sp =>
                new FileReportingStarterKitStore(
                    sp.GetRequiredService<ReportingStarterKitStoreOptions>(),
                    sp.GetRequiredService<ILogger<FileReportingStarterKitStore>>()));
        }
        services.TryAddSingleton<IReportingRunReadinessDependencyEvaluator, ReportingRunReadinessDependencyEvaluator>();
        services.TryAddSingleton<ReportingRunReadinessService>();
        services.TryAddSingleton<ReportingRunCertificationService>();
        services.TryAddSingleton<ReportingRunCommandService>();
        services.TryAddSingleton(sp =>
            new ReportingScheduleService(
                sp.GetRequiredService<IReportingOrchestrationService>(),
                sp.GetService<Meridian.Reporting.IReportingScheduleStore>(),
                deliveryService: null,
                sp.GetService<GovernedReportingTemplateCatalog>(),
                sp.GetService<ReportWriterDatasetSourceService>(),
                sp.GetRequiredService<ReportingRunReadinessService>(),
                sp.GetRequiredService<ReportingRunCertificationService>(),
                sp.GetService<IReportingGovernanceEndpointCoordinator>(),
                sp.GetService<IReportingRecipientDestinationResolver>(),
                sp.GetRequiredService<IReportingDeploymentReadinessService>())
            {
                // Period-close schedules take their accounting period from the durable ledger.
                PeriodResolver = sp.GetService<ILedgerJournalStore>() is { } journalStore
                    ? new LedgerReportingSchedulePeriodResolver(journalStore)
                    : null
            });
        services.TryAddSingleton(ReportingScheduleWorkerOptions.Default);
        services.TryAddSingleton<ReportingScheduleWorkerReadinessState>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, ReportingScheduleHostedService>());
        services.TryAddSingleton<ReportingStarterKitService>();
        services.TryAddSingleton<ReportPackRunReadService>();
        services.TryAddSingleton<ReportingMigrationReadinessState>();
        services.TryAddSingleton<ReconciliationCaseworkAuthorityReadinessState>();
        services.TryAddSingleton<IReportingDeploymentReadinessService, ReportingDeploymentReadinessService>();
        services.TryAddSingleton<W4AcceptanceFilter>();
        if (!isProductionComposition)
        {
            services.TryAddSingleton<IGovernanceReportPackRepository>(sp =>
            {
                var logger = sp.GetRequiredService<ILogger<FileGovernanceReportPackRepository>>();
                return new FileGovernanceReportPackRepository(ResolveWorkstationDataDirectory(sp), logger);
            });
        }
        services.TryAddSingleton<LedgerAmountProvenanceService>();
        services.TryAddSingleton<FundOperationsWorkspaceReadService>();
        services.AddPrivateCapitalRecords();
        services.AddOptionVisualizationServices();
        services.TryAddSingleton<Meridian.Application.SecurityMaster.CorporateActions.CorporateActionCalendarService>();
        services.TryAddSingleton<IPrivateCapitalLifecycleSource>(sp =>
            new FilePrivateCapitalLifecycleSource(ResolveWorkstationDataDirectory(sp)));
        services.TryAddSingleton(sp => new FamilyOfficeReadService(
            sp.GetService<IFundStructureService>(),
            sp.GetService<Meridian.PortfolioRecords.FundAccounts.IFundAccountService>(),
            sp.GetService<StrategyRunReadService>(),
            privateCapitalSource: sp.GetService<IPrivateCapitalLifecycleSource>()));
        services.TryAddSingleton<IOperationsStatusDerivationService, OperationsStatusDerivationService>();
        services.TryAddSingleton<IOperationsContinuityRepository>(sp =>
        {
            var logger = sp.GetRequiredService<ILogger<FileOperationsContinuityRepository>>();
            return new FileOperationsContinuityRepository(
                ResolveWorkstationDataDirectory(sp),
                sp.GetRequiredService<IOperationsStatusDerivationService>(),
                logger);
        });
        services.TryAddSingleton<IOperationsWorkflowAuditStore>(sp =>
        {
            var logger = sp.GetRequiredService<ILogger<FileOperationsWorkflowAuditStore>>();
            return new FileOperationsWorkflowAuditStore(ResolveWorkstationDataDirectory(sp), logger);
        });
        AddOperationsContinuityWorkflow(services);
        services.TryAddSingleton<IOperationsApprovalPolicyMatrixService, OperationsApprovalPolicyMatrixService>();
        services.TryAddSingleton<IOperationsCloseCalendarService, OperationsCloseCalendarService>();
        services.TryAddSingleton<IAccountingCloseManagementService, AccountingCloseManagementService>();
        services.TryAddSingleton<IAccountingClosePreparationService>(sp => new AccountingClosePreparationService(
            sp.GetRequiredService<IAccountingCloseManagementService>(),
            sp.GetRequiredService<IOperationsContinuityWorkflowService>(),
            sp.GetRequiredService<ILedgerBookService>(),
            sp.GetRequiredService<ILedgerJournalStore>(),
            new StorageOptions { RootPath = ResolveWorkstationDataDirectory(sp) }));
        services.TryAddSingleton<IAccountingReportPackageService, AccountingReportPackageService>();
        services.TryAddSingleton<IAutomatedJournalCapitalAccountReconciliationResolver>(sp =>
            new LedgerCapitalAccountReconciliationResolver(
                sp.GetService<ILedgerJournalStore>(),
                sp.GetService<IFundProfileTenancyRegistry>()));

        services.TryAddSingleton<IReconciliationRunRepository>(sp =>
            new FileReconciliationRunRepository(
                ResolveWorkstationDataDirectory(sp),
                sp.GetRequiredService<ILogger<FileReconciliationRunRepository>>()));
        services.TryAddSingleton<IStrategyLedgerReconciliationSourceAdapter, StrategyLedgerReconciliationSourceAdapter>();
        services.TryAddSingleton<IStrategyPortfolioReconciliationSourceAdapter, StrategyPortfolioReconciliationSourceAdapter>();
        services.TryAddSingleton<IInternalCashReconciliationSourceAdapter, BankInternalCashReconciliationSourceAdapter>();
        services.TryAddSingleton<IExternalStatementSource, NullExternalStatementSource>();
        services.TryAddSingleton<IExternalStatementReconciliationSourceAdapter, ExternalStatementReconciliationSourceAdapter>();
        services.TryAddSingleton<ISecurityMasterAccountingEventService, SecurityMasterAccountingEventService>();
        // ADR-033: issuer-level concentration on the portfolio exposure report.
        services.TryAddSingleton(sp => new Meridian.Application.EntityMaster.IssuerConcentrationService(
            sp.GetService<Meridian.Contracts.EntityMaster.IEntityMasterStore>(),
            sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityResolver>()));
        services.TryAddSingleton<ISecurityMasterAccountingEventSourceAdapter>(sp =>
        {
            var securities = sp.GetService<ContractSecurityMasterQueryService>();
            var terms = sp.GetService<ISecurityTermsValidTimeReader>();
            var canReadCoupons = securities is not null && terms is not null;
            return new SecurityMasterAccountingEventSourceAdapter(
                securities,
                sp.GetService<IAssetOperationsQueryService>(),
                sp.GetService<ISecurityActualCashActivitySource>()
                    ?? (sp.GetService<BrokeragePortfolioSyncService>() is { } brokerageSync
                        ? new BrokerageSyncActualCashActivitySource(brokerageSync.GetActivityForActiveLinkAsync, loadWindow: brokerageSync.GetCashFlowAsync)
                        : null),
                terms,
                canReadCoupons ? sp.GetService<Meridian.Contracts.FixedIncome.IBondWorkflowService>() : null,
                canReadCoupons ? sp.GetService<IAccountBondHoldingsSource>() : null);
        });
        services.TryAddSingleton<FileAccountingConfigurationStore>(sp =>
            new FileAccountingConfigurationStore(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "accounting-configuration.json")));
        services.TryAddSingleton<IAccountingConfigurationStore>(sp => sp.GetRequiredService<FileAccountingConfigurationStore>());
        // W9-GOV-008 criterion 3: the configuration store and the audit store are separate artifacts
        // with no transaction to share, so the mutation and its audit append are made recoverable as a
        // pair through a marker declared before the mutation and cleared after the append.
        services.TryAddSingleton<IAccountingAuditPendingMarkerStore>(sp =>
            new FileAccountingAuditPendingMarkerStore(
                FileAccountingAuditPendingMarkerStore.MarkerPathFor(
                    Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "accounting-configuration.json"))));
        services.TryAddSingleton<IAccountingActionAuditStore>(sp =>
            sp.GetRequiredService<IAccountingConfigurationStore>() is IAccountingActionAuditStore auditStore
                ? auditStore
                : sp.GetRequiredService<FileAccountingConfigurationStore>());
        // Activated configuration revisions live beside the workspace they retain.
        services.TryAddSingleton<IAccountingConfigurationRevisionStore>(sp =>
            sp.GetRequiredService<IAccountingConfigurationStore>() is IAccountingConfigurationRevisionStore revisionStore
                ? revisionStore
                : sp.GetRequiredService<FileAccountingConfigurationStore>());
        services.TryAddSingleton<FileFundProfileTenancyRegistry>(sp =>
            new FileFundProfileTenancyRegistry(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "tenancy", "fund-profile-tenancy.json")));
        services.TryAddSingleton<IFundProfileTenancyRegistry>(sp => sp.GetRequiredService<FileFundProfileTenancyRegistry>());
        services.TryAddSingleton<IFundProfileTenantGuard, RegistryFundProfileTenantGuard>();
        services.TryAddSingleton<IAccountingConfigurationService, AccountingConfigurationService>();
        services.AddPostingRuleEvidence();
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
                sp.GetService<ContractSecurityMasterQueryService>(),
                sp.GetService<ILedgerBookService>(),
                sp.GetService<IAccountingPolicyService>(),
                sp.GetService<IAccountingConfigurationService>(),
                sp.GetService<IAccountingPostingCandidateAuthorityBuilder>(),
                sp.GetService<ILedgerJournalStore>(),
                sp.GetService<Meridian.Storage.SecurityMaster.ISecurityMasterStore>(),
                bondIncomeService: sp.GetService<Meridian.Contracts.Accounting.Lots.IBondIncomeService>(),
                couponRecognitionAuthority: () => sp.GetService<Meridian.Contracts.Accounting.Lots.IBondCouponRecognitionService>())!);
        services.TryAddSingleton<IAccountingPostingCandidatePostService>(sp =>
            new AccountingPostingCandidatePostService(
                sp.GetRequiredService<IAccountingPostingCandidateWriteBuilder>(),
                sp.GetService<ILedgerJournalStore>(),
                sp.GetService<IAtomicTaxLotJournalStore>(),
                sp.GetService<IAssetAccountingEventProjectionStore>(),
                sp.GetRequiredService<IAccountingPostingCandidateAuthorityBuilder>(),
                instrumentPositions: sp.GetService<IInstrumentPositionProjectionStore>(), activationOptions: sp.GetRequiredService<PostingRuleActivationOptions>()));
        services.TryAddSingleton<IAccountingBasisProjectionSetService, AccountingBasisProjectionSetService>();
        services.TryAddSingleton<IManualJournalEntryDraftStore>(sp =>
            new FileManualJournalEntryDraftStore(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "manual-journal-drafts.json")));
        // Command receipts and the mutation lease must live beside the drafts they serialize.
        services.TryAddSingleton<IManualJournalMutationRecoveryStore>(sp =>
            sp.GetRequiredService<IManualJournalEntryDraftStore>() is PostgresManualJournalEntryDraftStore postgresDrafts
                ? new PostgresManualJournalMutationRecoveryStore(postgresDrafts.Options)
                : new FileManualJournalMutationRecoveryStore(
                    Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "manual-journal-drafts.json.mutations")));
        services.TryAddSingleton<FileDailyValuationPortfolioSource>(sp =>
            new FileDailyValuationPortfolioSource(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "daily-valuation-schedules.json")));
        services.TryAddSingleton<IDailyValuationPortfolioSource>(sp =>
            sp.GetRequiredService<FileDailyValuationPortfolioSource>());
        services.TryAddSingleton<IDailyValuationScheduleStatusSource>(sp =>
            sp.GetRequiredService<FileDailyValuationPortfolioSource>());
        services.TryAddSingleton(sp =>
            new DailyValuationPositionService(
                sp.GetService<IPositionSnapshotStore>(),
                sp.GetService<ICanonicalSymbolRegistry>(),
                sp.GetService<ContractSecurityMasterQueryService>(),
                sp.GetService<ILedgerJournalStore>()));
        services.TryAddSingleton<FileAutomatedJournalScheduleStore>(sp =>
            new FileAutomatedJournalScheduleStore(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "monthly-automated-journal-schedules.json")));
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
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddIntercompanyP1P2Services();
        services.AddPrivateCapitalWorkstationServices();
        services.TryAddSingleton<ConsolidationService>(sp =>
            sp.GetService<IFundStructureService>() is PostgresFundStructureService structure &&
            sp.GetService<ILedgerJournalStore>() is PostgresLedgerJournalStore ledger &&
            sp.GetService<IAccountingPolicyService>() is { } policy &&
            sp.GetService<IAccountingJournalDraftService>() is { } journalDrafts
                ? new ConsolidationService(new ConsolidationPerimeterResolver(structure), ledger, policy, journalDrafts,
                    sp.GetService<IIntercompanyAccountBindingStore>(), sp.GetService<IConsolidationFxAuthority>(),
                    sp.GetService<ILegacyIntercompanyAttributionStore>(), sp.GetService<IConsolidationTransitionStore>(),
                    sp.GetService<IntercompanyAccountingArrangementService>())
                : null!);
        services.TryAddSingleton<IConsolidationDraftGuard>(sp => sp.GetService<ConsolidationService>()!);
        services.TryAddSingleton<IConsolidationPostingAuthority>(sp =>
            sp.GetService<ConsolidationService>() is { } consolidation &&
            sp.GetService<Meridian.Storage.FundStructure.IFundStructureStore>() is
                Meridian.Storage.FundStructure.PostgresFundStructureStore structure &&
            sp.GetService<IAccountingPolicyService>() is { } policies
                ? new PostgresConsolidationPostingAuthority(consolidation, structure, policies,
                    sp.GetService<IIntercompanyAccountBindingStore>(), sp.GetService<IConsolidationFxAuthority>(),
                    sp.GetService<ILegacyIntercompanyAttributionStore>(), sp.GetService<IConsolidationTransitionStore>(),
                        sp.GetService<Meridian.Storage.FundStructure.IIntercompanyAccountingArrangementStore>(),
                        sp.GetService<IIntercompanyAccountingArrangementLegalAuthority>()) : null!);
        services.TryAddSingleton<ConsolidationWorkbenchService>(sp =>
            sp.GetService<ConsolidationService>() is { } consolidation &&
            sp.GetService<IManualJournalEntryWorkbenchService>() is ManualJournalEntryWorkbenchService workbench
                ? new ConsolidationWorkbenchService(consolidation, sp.GetRequiredService<IManualJournalEntryDraftStore>(),
                    workbench, sp.GetRequiredService<IAccountingConfigurationService>()) : null!);
        services.TryAddSingleton<IManualJournalEntryWorkbenchService>(sp =>
            new ManualJournalEntryWorkbenchService(
                sp.GetRequiredService<IManualJournalEntryDraftStore>(),
                sp.GetRequiredService<IAccountingConfigurationService>(),
                sp.GetRequiredService<IAccountingActionAuditStore>(),
                sp.GetService<ContractSecurityMasterQueryService>(),
                sp.GetService<ILedgerJournalStore>(),
                sp.GetService<ReportPackWorkflowService>(),
                sp.GetService<Meridian.Contracts.Banking.IBankTransactionSource>(),
                sp.GetService<IGovernedLedgerPostingTarget>(),
                sp.GetRequiredService<IManualJournalMutationRecoveryStore>(),
                sp.GetRequiredService<Meridian.FinancialOperations.FundAdministration.IRecurringJournalStore>(),
                sp.GetService<IConsolidationDraftGuard>(),
                sp.GetService<Meridian.Ui.Shared.Evidence.IEvidenceArtifactStore>(),
                assetCandidatePostingFactory: () => sp.GetService<Meridian.FinancialOperations.Ledger.IAccountingPostingCandidatePostService>(),
                assetAccountingSourceFactory: () => sp.GetService<Meridian.FinancialOperations.Ledger.IAssetAccountingEventSpineService>(),
                privateCapitalStore: sp.GetService<IPrivateCapitalStore>(),
                controlledCloseAuthorizations: sp.GetService<IControlledCloseAuthorizationStore>(),
                lifecycleCloseAuthority: sp.GetService<LifecycleLedgerPostingAuthority>(),
                intercompanyFxAuthority: sp.GetService<IConsolidationFxAuthority>(),
                intercompanyPostingAuthority: sp.GetService<IntercompanyLedgerPostingAuthority>(),
                unitRegister: sp.GetService<Meridian.FinancialOperations.PrivateCapital.FundUnitRegisterService>(),
                accountQueriesFactory: () => sp.GetService<IAccountQueryService>(),
                classificationGuard: () => sp.GetService<IStatementClassificationDraftGuard>()));
        services.TryAddSingleton<ManualJournalEntryWorkbenchService>(sp =>
            sp.GetRequiredService<IManualJournalEntryWorkbenchService>() as ManualJournalEntryWorkbenchService ?? null!);
        services.TryAddSingleton<IEntityTimelineAccessAuthority, HttpContextEntityTimelineAccessAuthority>();
        services.TryAddSingleton<EntityTimelineService>(sp =>
            sp.GetService<IFundStructureService>() is { } structure && sp.GetService<ILedgerJournalStore>() is { } journals &&
            sp.GetService<IIntercompanyAgreementService>() is { } legalAgreements
                ? new EntityTimelineService(structure, sp.GetRequiredService<Meridian.Storage.FundStructure.IEntityLifecycleStore>(),
                    sp.GetRequiredService<IntercompanyAccountingArrangementService>(), journals, legalAgreements,
                    sp.GetRequiredService<IEntityTimelineAccessAuthority>()) : null!);
        services.TryAddSingleton<IntercompanyProposalDeliveryService>(sp =>
            sp.GetService<IIntercompanyProposalStore>() is { } proposals &&
            sp.GetService<ILedgerJournalStore>() is { } journals &&
            sp.GetService<IIntercompanyAccountBindingStore>() is { } bindings &&
            sp.GetService<ManualJournalEntryWorkbenchService>() is { } workbench
                ? new IntercompanyProposalDeliveryService(proposals, sp.GetRequiredService<IntercompanyAccountingArrangementService>(),
                    journals, bindings, sp.GetRequiredService<IAccountingConfigurationService>(),
                    sp.GetRequiredService<IManualJournalEntryDraftStore>(), workbench,
                    sp.GetRequiredService<IFundProfileTenancyRegistry>(), sp.GetRequiredService<IConsolidationFxAuthority>(),
                    sp.GetRequiredService<TimeProvider>()) : null!);
        services.TryAddSingleton<IIntercompanyAccrualPreviewService>(sp =>
            sp.GetService<Meridian.Contracts.Calendars.IBusinessDayCalendarSource>() is { } calendars
                ? new Meridian.Application.FundStructure.IntercompanyAccrualPreviewService(calendars) : null!);
        services.TryAddSingleton<IIntercompanyFeeAccrualPreviewService>(sp =>
            sp.GetService<Meridian.Contracts.Calendars.IBusinessDayCalendarSource>() is { } calendars
                ? new Meridian.Application.FundStructure.IntercompanyFeeAccrualPreviewService(calendars) : null!);
        services.TryAddSingleton<IntercompanyFeeAccrualDraftService>(sp =>
            sp.GetService<IIntercompanyProposalStore>() is not null &&
            sp.GetService<ILedgerJournalStore>() is { } journals &&
            sp.GetService<IIntercompanyAccountBindingStore>() is { } bindings &&
            sp.GetService<ManualJournalEntryWorkbenchService>() is { } workbench &&
            sp.GetService<IIntercompanyFeeAccrualPreviewService>() is { } calculator
                ? new IntercompanyFeeAccrualDraftService(sp.GetRequiredService<IntercompanyAccountingArrangementService>(),
                    journals, bindings, sp.GetRequiredService<IAccountingConfigurationService>(),
                    sp.GetRequiredService<IManualJournalEntryDraftStore>(), workbench, calculator,
                    sp.GetService<IConsolidationFxAuthority>(), sp.GetRequiredService<TimeProvider>()) : null!);
        // Accrual drafting needs the same durable authorities as counterpart delivery; without them it is unavailable.
        services.TryAddSingleton<IntercompanyAccrualDraftService>(sp =>
            sp.GetService<IIntercompanyProposalStore>() is not null &&
            sp.GetService<ILedgerJournalStore>() is { } journals &&
            sp.GetService<IIntercompanyAccountBindingStore>() is { } bindings &&
            sp.GetService<ManualJournalEntryWorkbenchService>() is { } workbench &&
            sp.GetService<IIntercompanyAccrualPreviewService>() is { } calculator
                ? new IntercompanyAccrualDraftService(sp.GetRequiredService<IntercompanyAccountingArrangementService>(),
                    journals, bindings, sp.GetRequiredService<IAccountingConfigurationService>(),
                    sp.GetRequiredService<IManualJournalEntryDraftStore>(), workbench, calculator,
                    sp.GetService<IConsolidationFxAuthority>(), sp.GetRequiredService<TimeProvider>(),
                    sp.GetService<Meridian.Application.FundStructure.IntercompanyRateFixingService>()) : null!);
        // Adjustments from a resolved confirmation dispute are prepared in FinancialOperations and saved as ordinary
        // workbench drafts by the endpoint; without the confirmation service or binding store they are unavailable rather
        // than prepared without the posting identities.
        services.TryAddSingleton<Meridian.FinancialOperations.Intercompany.IntercompanyConfirmationAdjustmentDraftService>(sp =>
            sp.GetService<Meridian.FinancialOperations.Intercompany.IntercompanyBalanceConfirmationService>() is { } adjustmentConfirmations &&
            sp.GetService<ILedgerJournalStore>() is { } adjustmentJournals &&
            sp.GetService<IIntercompanyAccountBindingStore>() is { } adjustmentBindings
                ? new Meridian.FinancialOperations.Intercompany.IntercompanyConfirmationAdjustmentDraftService(adjustmentConfirmations,
                    adjustmentJournals, adjustmentBindings, sp.GetRequiredService<IAccountingConfigurationService>(),
                    sp.GetRequiredService<IManualJournalEntryDraftStore>(), sp.GetRequiredService<TimeProvider>()) : null!);
        // Settlement drafts are prepared in FinancialOperations after both sides approve and saved by the endpoint as
        // ordinary workbench drafts (ADR-039); without the settlement service or binding store they are unavailable.
        services.TryAddSingleton<Meridian.FinancialOperations.Intercompany.IntercompanySettlementDraftService>(sp =>
            sp.GetService<Meridian.FinancialOperations.Intercompany.IntercompanySettlementService>() is { } settlementService &&
            sp.GetService<Meridian.FinancialOperations.Intercompany.IntercompanyBalanceConfirmationService>() is { } settlementConfirmations &&
            sp.GetService<ILedgerJournalStore>() is { } settlementJournals &&
            sp.GetService<IIntercompanyAccountBindingStore>() is { } settlementBindings
                ? new Meridian.FinancialOperations.Intercompany.IntercompanySettlementDraftService(settlementService, settlementConfirmations,
                    settlementJournals, settlementBindings, sp.GetRequiredService<IAccountingConfigurationService>(),
                    sp.GetRequiredService<IManualJournalEntryDraftStore>(), sp.GetRequiredService<TimeProvider>()) : null!);
        // Opt-in accrual schedules draft through the same interest drafting service, so they exist only beside it.
        services.TryAddSingleton<IntercompanyAccrualScheduleService>(sp =>
            sp.GetService<IIntercompanyAccrualScheduleStore>() is { } schedules &&
            sp.GetService<IntercompanyAccrualDraftService>() is { } drafter &&
            sp.GetService<Meridian.Contracts.Calendars.IBusinessDayCalendarSource>() is { } scheduleCalendars &&
            sp.GetService<ILedgerJournalStore>() is { } scheduleJournals
                ? new IntercompanyAccrualScheduleService(schedules, drafter, sp.GetRequiredService<IntercompanyAccountingArrangementService>(),
                    scheduleCalendars, scheduleJournals, sp.GetRequiredService<IManualJournalEntryDraftStore>(), sp.GetRequiredService<TimeProvider>()) : null!);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, IntercompanyAccrualScheduleRunner>());
        if (services.Any(item => item.ServiceType == typeof(IIntercompanyProposalStore)
            && item.ImplementationType == typeof(PostgresIntercompanyProposalStore)))
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, IntercompanyProposalHostedService>());
        services.TryAddSingleton<IManualJournalEntryLifecycleService>(sp =>
            (IManualJournalEntryLifecycleService)sp.GetRequiredService<IManualJournalEntryWorkbenchService>());
        services.TryAddSingleton<DailyValuationBatchLifecycleService>();
        services.TryAddSingleton<Meridian.Application.Subscriptions.Services.WatchlistService>();
        services.TryAddSingleton<Meridian.Application.Subscriptions.Services.PortfolioImportService>();
        services.TryAddSingleton<Meridian.Application.Subscriptions.Services.PortfolioImportRunService>(sp =>
            new Meridian.Application.Subscriptions.Services.PortfolioImportRunService(
                sp.GetRequiredService<Meridian.Application.UI.ConfigStore>(),
                sp.GetRequiredService<Meridian.Application.Subscriptions.Services.PortfolioImportService>(),
                sp.GetRequiredService<Meridian.Application.Subscriptions.Services.WatchlistService>(),
                sp.GetService<ILedgerJournalStore>() is { } importStore
                    ? new PortfolioOpeningBalanceQueue(sp.GetRequiredService<AutomatedJournalDraftIntakeService>(),
                        sp.GetRequiredService<ConfigStore>(), importStore, sp.GetService<ContractSecurityMasterQueryService>(), sp.GetService<IFundAccountService>(),
                        sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityResolver>())
                    : null));
        services.AddHoldingsMigrationExchangeServices();
        services.AddStatementAccountingServices();
        services.TryAddSingleton(AutomatedJournalEvidencePolicy.Default);
        services.TryAddSingleton(sp =>
            new AutomatedJournalDraftIntakeService(
                sp.GetRequiredService<IManualJournalEntryWorkbenchService>(),
                sp.GetRequiredService<IManualJournalEntryDraftStore>(),
                sp.GetRequiredService<IAccountingConfigurationService>()));
        services.TryAddSingleton<Meridian.FinancialOperations.PrivateCapital.FundUnitJournalIntakeService>(sp =>
            sp.GetService<Meridian.FinancialOperations.PrivateCapital.FundUnitRegisterService>() is { } unitRegister
                ? new Meridian.FinancialOperations.PrivateCapital.FundUnitJournalIntakeService(unitRegister, sp.GetRequiredService<AutomatedJournalDraftIntakeService>().AdmitCapitalDraftsAsync,
                    sp.GetRequiredService<IManualJournalEntryDraftStore>(), sp.GetRequiredService<TimeProvider>()) : null!);
        services.TryAddSingleton(sp =>
        {
            var securityMaster = sp.GetService<ContractSecurityMasterQueryService>();
            var providerRegistry = sp.GetService<ProviderRegistry>();
            var journalStore = sp.GetService<ILedgerJournalStore>();
            var positionService = sp.GetRequiredService<DailyValuationPositionService>();
            return new AutomatedJournalIntakeRunner(
                sp.GetRequiredService<AutomatedJournalDraftIntakeService>(),
                new FeeScheduleAccrualEventProducer(),
                securityMaster is null ? null : new CorporateActionDividendEventProducer(securityMaster),
                sp.GetService<Meridian.Contracts.Ledger.ILedgerBookService>(),
                providerRegistry is null || journalStore is null
                    ? null
                    : new DailyMarkToMarketService(
                        CrossCheckedMarkPriceSource.ForRegistry(providerRegistry),
                        new LedgerMarkToMarketCarryingValueSource(
                            journalStore, sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityResolver>())),
                positionService,
                sp.GetRequiredService<AutomatedJournalEvidencePolicy>(),
                sp.GetService<IAutomatedJournalCapitalAccountReconciliationResolver>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<IManualJournalEntryWorkbenchService>(),
                sp.GetService<IPrivateCapitalStore>(),
                sp.GetService<Meridian.Contracts.Banking.IBankTransactionSource>(),
                sp.GetService<Meridian.FinancialOperations.FundAdministration.IDistributionRegister>(),
                journalStore, DividendSettlementEventProducer.CreateOrNull(sp.GetRequiredService<IManualJournalEntryDraftStore>(), securityMaster));
        });
        // Durable ledger and reporting-evidence services are present only when persistence-backed
        // storage is configured. Resolve them optionally so lightweight hosts still compose; when
        // present, the bridge must hand hard-close evidence to reporting before close completion is
        // represented as certifiable.
        services.TryAddSingleton<IAccountingClosePostingWorkbench>(sp =>
            new AccountingClosePostingWorkbenchBridge(
                sp.GetRequiredService<AutomatedJournalIntakeRunner>(),
                sp.GetRequiredService<IManualJournalEntryWorkbenchService>(),
                sp.GetRequiredService<IManualJournalEntryLifecycleService>(),
                sp.GetService<Meridian.Contracts.Ledger.ILedgerBookService>(),
                sp.GetService<ReportingReconciliationEvidenceRetentionService>(),
                sp.GetService<IFundProfileTenancyRegistry>(),
                sp.GetService<IReconciliationBreakQueueRepository>(),
                sp.GetService<IOperationsContinuityWorkflowService>(),
                sp.GetService<IReportingReleaseConsistencyGate>(),
                sp.GetService<IExternalGlConfirmationGate>()));
        services.TryAddSingleton<DailyValuationScheduledWorker>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, DailyValuationSchedulerHostedService>());
        Meridian.Application.SecurityMaster.AccountingClosePriceFeedServiceCollectionExtensions.AddAccountingClosePriceFeed(services);
        services.TryAddSingleton<Meridian.FinancialOperations.FundAdministration.FileRecurringJournalStore>(sp =>
            new Meridian.FinancialOperations.FundAdministration.FileRecurringJournalStore(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "recurring-journals")));
        services.TryAddSingleton<Meridian.FinancialOperations.FundAdministration.IRecurringJournalStore>(sp =>
            sp.GetRequiredService<Meridian.FinancialOperations.FundAdministration.FileRecurringJournalStore>());
        services.TryAddSingleton<IRecurringJournalSubjectAuthority, RecurringJournalSubjectAuthority>();
        services.TryAddSingleton<Meridian.FinancialOperations.FundAdministration.IRecurringJournalPeriodAuthority, RecurringJournalPeriodAuthority>();
        // Posting calculations a calculated recurring template can name. Each reads authoritative
        // inputs and yields one approval draft per occurrence; none submits, approves or posts.
        services.TryAddSingleton<IRecurringJournalCalculationInputs>(sp =>
            new LedgerRecurringJournalCalculationInputs(sp.GetService<Meridian.Storage.Ledger.ILedgerJournalStore>(), sp.GetService<TimeProvider>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRecurringJournalCalculation, ManagementFeeAccrualCalculation>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRecurringJournalCalculation, PerformanceFeeAccrualCalculation>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRecurringJournalCalculation, FundExpenseAccrualCalculation>());
        services.TryAddSingleton<Meridian.FinancialOperations.FundAdministration.IFixedAssetRegister>(sp =>
            new Meridian.FinancialOperations.FundAdministration.FileFixedAssetRegister(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "registers")));
        services.TryAddSingleton<Meridian.FinancialOperations.FundAdministration.IDistributionRegister>(sp =>
            new Meridian.FinancialOperations.FundAdministration.FileDistributionRegister(
                Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "registers")));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRecurringJournalCalculation, FixedAssetDepreciationCalculation>(sp =>
            new FixedAssetDepreciationCalculation(sp.GetService<Meridian.FinancialOperations.FundAdministration.IFixedAssetRegister>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRecurringJournalCalculation, FixedIncomeAccrualCalculation>(sp =>
            new FixedIncomeAccrualCalculation(
                sp.GetRequiredService<IRecurringJournalCalculationInputs>(),
                sp.GetService<Meridian.Application.SecurityMaster.ISecurityMasterAmortizationLedgerBridge>(),
                sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterCashFlowService>(),
                sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>())));
        // Governed bond coupon income: prepares spine candidates for review; never approves or posts.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRecurringJournalCalculation, BondCouponIncomeCalculation>(sp =>
            new BondCouponIncomeCalculation(
                sp.GetService<Meridian.Contracts.Accounting.Lots.IBondCouponRecognitionService>(),
                sp.GetService<Meridian.FinancialOperations.Ledger.IAssetAccountingEventSpineService>(),
                sp.GetService<Meridian.Storage.FixedIncome.BondWorkspaceSnapshotStore>(),
                sp.GetService<Meridian.Contracts.Accounting.Lots.IBondCouponRecognitionStore>(),
                sp.GetService<Meridian.Contracts.Accounting.Lots.IBondIncomeService>(),
                sp.GetService<Meridian.FinancialOperations.Ledger.IBondIncomePreparationService>(),
                sp.GetService<ILogger<BondCouponIncomeCalculation>>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRecurringJournalCalculation, FxRevaluationCalculation>(sp =>
            new FxRevaluationCalculation(
                sp.GetRequiredService<IRecurringJournalCalculationInputs>(),
                sp.GetService<Meridian.FinancialOperations.Reconciliation.IReconciliationFxRateProvider>())));
        services.TryAddSingleton<RecurringJournalRunner>();
        services.TryAddSingleton<Meridian.FinancialOperations.FundAdministration.FixedAssetDepreciationService>();
        services.TryAddSingleton<Meridian.FinancialOperations.FundAdministration.IFundFeeCalculator>(sp => sp.GetRequiredService<RecurringJournalRunner>());
        services.TryAddSingleton<Meridian.FinancialOperations.FundAdministration.FundFeeScheduleService>();
        services.TryAddSingleton<IRecurringJournalQueueSource>(sp => sp.GetRequiredService<RecurringJournalRunner>());
        services.TryAddSingleton<AutomatedJournalScheduledWorker>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, AutomatedJournalSchedulerHostedService>());
        services.TryAddSingleton<ICapitalAccountWorkbenchService>(sp =>
            new CapitalAccountWorkbenchService(
                sp.GetRequiredService<IManualJournalEntryWorkbenchService>(),
                sp.GetService<ReportPackWorkflowService>()));
        services.TryAddSingleton<IPrivateCapitalFundEventCommandCenterService>(sp =>
            new PrivateCapitalFundEventCommandCenterService(
                sp.GetRequiredService<IManualJournalEntryWorkbenchService>()));
        services.TryAddSingleton<IPrivateCapitalCloseCockpitService>(sp =>
            new PrivateCapitalCloseCockpitService(
                sp.GetService<IManualJournalEntryWorkbenchService>(),
                sp.GetService<IOperationsContinuityWorkflowService>(),
                sp.GetService<IDailyValuationScheduleStatusSource>(),
                sp.GetService<IAutomatedJournalScheduleStatusSource>(),
                sp.GetService<IRecurringJournalQueueSource>(),
                sp.GetService<IntercompanyBalanceScheduleService>()));
        services.AddCloseReadinessReadServices();
        services.TryAddSingleton<SecurityMasterExceptionSlaConfig>();
        services.TryAddSingleton<IReconciliationSlaPolicyProvider>(sp =>
            new SecurityMasterReconciliationSlaPolicyProvider(
                sp.GetService<SecurityMasterExceptionSlaConfig>()));
        services.TryAddSingleton<IReconciliationSlaCalendarResolver>(sp =>
            new FileReconciliationSlaCalendarResolver(ResolveConfigDataRoot(sp)));
        services.AddReconciliationBreakQueueStorage(configuration, ResolveWorkstationDataDirectory);
        services.TryAddSingleton<IStatementReconciliationCaseworkHandoffService>(sp =>
            new StatementReconciliationCaseworkHandoffService(
                sp.GetRequiredService<IReconciliationBreakQueueRepository>(),
                sp.GetService<Meridian.DataIntegration.Reconciliation.IReconciliationBreakStore>(),
                sp.GetService<Meridian.DataIntegration.Reconciliation.IReconciliationCaseStore>(),
                sp.GetService<IStatementRunWorkflowService>(),
                sp.GetService<IOperationsContinuityWorkflowService>(),
                sp.GetService<ILedgerJournalStore>(),
                sp.GetRequiredService<Meridian.DataIntegration.Reconciliation.IStatementCaseworkCommitStore>()));
        services.TryAddSingleton<SecurityMasterExceptionCaseworkService>(sp =>
            new SecurityMasterExceptionCaseworkService(
                sp.GetService<IReconciliationBreakQueueRepository>(),
                sp.GetRequiredService<ILogger<SecurityMasterExceptionCaseworkService>>()));
        services.AddStrategyReconciliationChecks();
        services.TryAddSingleton<IReconciliationRunService, ReconciliationRunService>();
        services.TryAddSingleton<Meridian.Contracts.Reconciliation.IReconciliationApiService>(sp =>
            new ReconciliationApiService(
                sp.GetRequiredService<IStatementRunWorkflowService>(),
                sp.GetService<IAccountQueryService>(),
                sp.GetService<IFundProfileTenancyRegistry>(),
                sp.GetService<IReconciliationBreakQueueRepository>()));
        services.TryAddSingleton(sp => new FileBrokerStatementCashStore(ResolveWorkstationDataDirectory(sp)));
        services.TryAddSingleton<IBrokerStatementCashSource>(sp => sp.GetRequiredService<BrokeragePortfolioSyncService>());
        services.TryAddSingleton<BrokerStatementCashService>();
        services.TryAddSingleton<IStatementReconciliationIntakeAuthority>(sp =>
            new StatementReconciliationIntakeAuthority(
                sp.GetService<IAccountQueryService>(),
                sp.GetService<IFundProfileTenancyRegistry>(),
                sp.GetService<ILedgerBookService>(),
                sp.GetService<IOperationsContinuityWorkflowService>(),
                sp.GetService<IStatementRunWorkflowService>(),
                sp.GetService<Meridian.Contracts.Reconciliation.IReconciliationApiService>(),
                sp.GetService<IReconciliationBreakQueueRepository>(),
                sp.GetRequiredService<Meridian.DataIntegration.Reconciliation.ICanonicalStatementStore>(),
                sp.GetRequiredService<Meridian.DataIntegration.Reconciliation.IStatementRunMatchArtifactStore>(),
                sp.GetRequiredService<IStatementRunRecoveryRepository>()));
        services.TryAddSingleton<IOperationsContinuityReconciliationBridge>(sp =>
            new OperationsContinuityReconciliationBridge(
                sp.GetRequiredService<IOperationsContinuityWorkflowService>(),
                sp.GetService<IReconciliationRunService>(),
                sp.GetService<IReconciliationBreakQueueRepository>(),
                sp.GetService<Meridian.Contracts.Reconciliation.IReconciliationApiService>()));
        services.TryAddSingleton<CollateralIngestionBuffer>();
        services.TryAddSingleton<CollateralExposureService>();

        services.TryAddSingleton<Meridian.Core.Contracts.IProviderCredentialStore>(sp =>
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            var dataRoot = configStore.GetDataRoot();
            return new ProviderCredentialStore(
                sp.GetRequiredService<LegacyProviderRuntimeCredentialStore>(),
                dataRoot);
        });
        services.TryAddSingleton<IProviderModuleSetupService, ProviderModuleSetupService>();

        services.AddWorkflowLibrary();
        services.TryAddSingleton<IExtensibilityConfigurationStore>(sp =>
            new FileExtensibilityConfigurationStore(
                ResolveWorkstationDataDirectory(sp),
                sp.GetRequiredService<ILogger<FileExtensibilityConfigurationStore>>()));
        services.AddExtensibilityCatalog();
        services.AddEvidenceWorkflowFabric(isProductionComposition);
        services.TryAddSingleton<WorkstationWorkflowSummaryService>();
        services.TryAddSingleton<Meridian.Ui.Shared.Contracts.Integrations.IOmsIntegrationApiHandler, OmsIntegrationApiHandler>();
        services.AddCoveredCallBacktestServices();

        services.AddWorkstationStreams(configuration);

        services.AddBondWorkflowServices();
        services.AddReferenceRateSources();
        return services;
    }

    public static IServiceCollection AddLeanAutoExportHostedService(this IServiceCollection services)
    {
        services.TryAddSingleton<LeanAutoExportService>();
        services.AddHostedService(sp => sp.GetRequiredService<LeanAutoExportService>());
        return services;
    }

    private static string ResolveConfigDataRoot(IServiceProvider services)
    {
        var configStore = services.GetRequiredService<ConfigStore>();
        return configStore.GetDataRoot(configStore.Load());
    }
}

internal sealed class WorkstationScopedAccessMigrationHostedService(
    PostgresScopedAccessAssignmentStore store) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
        => store.EnsureMigratedAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;
}

/// <summary>
/// Completes the existing checksummed reporting migration workflow before services that query
/// the reporting authority are constructed.
/// </summary>
public interface IReportingMigrationStartup
{
    Task EnsureReadyAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Idempotent process-local startup gate over <see cref="ReportingMigrationRunner"/>.
/// </summary>
internal sealed class ReportingMigrationStartup(
    ReportingMigrationRunner runner,
    ReportingMigrationReadinessState readiness,
    ReconciliationCaseworkAuthorityReadinessState caseworkReadiness,
    IReconciliationBreakQueueRepository breakQueue) : IReportingMigrationStartup
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task EnsureReadyAsync(CancellationToken cancellationToken = default)
    {
        if (readiness.IsReady && caseworkReadiness.IsReady)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (readiness.IsReady && caseworkReadiness.IsReady)
            {
                return;
            }

            if (!readiness.IsReady)
            {
                readiness.MarkNotReady();
                await runner.EnsureMigratedAsync(cancellationToken).ConfigureAwait(false);
                readiness.MarkReady();
            }

            caseworkReadiness.MarkNotReady();
            if (breakQueue is not IReconciliationBreakQueueAuthorityProbe authorityProbe)
            {
                throw new InvalidOperationException(
                    "The configured reconciliation casework authority cannot verify its durable queue state.");
            }

            await authorityProbe.VerifyAsync(cancellationToken).ConfigureAwait(false);
            caseworkReadiness.MarkReady();
        }
        finally
        {
            _gate.Release();
        }
    }
}

internal sealed class WorkstationReportingMigrationHostedService(
    IReportingMigrationStartup startup,
    ReportingMigrationReadinessState readiness,
    ReconciliationCaseworkAuthorityReadinessState caseworkReadiness) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        startup.EnsureReadyAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken)
    {
        readiness.MarkNotReady();
        caseworkReadiness.MarkNotReady();
        return Task.CompletedTask;
    }
}

/// <summary>
/// Defers construction of the production ledger adapter until an actual certification request.
/// Missing host capabilities therefore block the material operation with an explicit reporting
/// availability error instead of either synthesizing data or preventing unrelated read-only hosts
/// from starting.
/// </summary>
internal sealed class ServiceProviderReportingAuthoritativeSource :
    IReportingAuthoritativeSource,
    IReportingCertifiedLedgerPresentationSource
{
    private readonly IServiceProvider _services;

    public ServiceProviderReportingAuthoritativeSource(IServiceProvider services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
    }

    internal bool IsConfigured =>
        _services.GetService<DatabaseMigrationReadinessReceipt>() is
        {
            LedgerReady: true,
            FundAccountsReady: true,
            FundStructureReady: true
        }
        && _services.GetService<ILedgerJournalStore>() is PostgresLedgerJournalStore
        && _services.GetService<IFundProfileTenancyRegistry>() is PostgresFundProfileTenancyRegistry
        && _services.GetService<IFundAccountService>() is PostgresFundAccountService
        && _services.GetService<IFundStructureService>() is PostgresFundStructureService;

    public ValueTask<ReportingAuthoritativeSourceCapture> CaptureAsync(
        ReportingRunParametersDto parameters,
        ReportAccessQueryContext accessContext,
        CancellationToken cancellationToken = default)
    {
        var source = ResolveSource();
        return source.CaptureAsync(parameters, accessContext, cancellationToken);
    }

    public ValueTask<ReportingAuthoritativeSourceCapture> CaptureAsync(
        ReportingRunParametersDto parameters,
        ReportAccessQueryContext accessContext,
        ReportingAuthoritativeSourceCaptureIntent intent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(intent);
        var source = ResolveSource();
        return source.CaptureAsync(parameters, accessContext, intent, cancellationToken);
    }

    public ValueTask<ReportingCertifiedLedgerPresentationInput?> ResolveExactAsync(
        ReportingOutputManifest manifest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReportingCertifiedLedgerPresentationBinding.IsRequired(manifest))
        {
            return ValueTask.FromResult<ReportingCertifiedLedgerPresentationInput?>(null);
        }

        var parameters = manifest.ResolvedParameters
            ?? throw new ReportingGovernanceException(
                $"Reporting manifest '{manifest.RunId}' has no retained parameters for canonical ledger presentation.");
        var scope = manifest.OperationalScope
            ?? throw new ReportingGovernanceException(
                $"Reporting manifest '{manifest.RunId}' has no retained operational scope for canonical ledger presentation.");
        var sourceCheckpoint = manifest.AuthoritativeSource
            ?? throw new ReportingGovernanceException(
                $"Reporting manifest '{manifest.RunId}' has no retained authoritative checkpoint for canonical ledger presentation.");
        if (string.IsNullOrWhiteSpace(scope.CompanyId))
        {
            throw new ReportingGovernanceException(
                $"Reporting manifest '{manifest.RunId}' has no company scope for canonical ledger presentation.");
        }
        var certifiedPresentationEvidence =
            ReportingCertifiedLedgerPresentationBinding.GetSingleEvidenceId(sourceCheckpoint);
        if (certifiedPresentationEvidence is null)
        {
            throw new ReportingGovernanceException(
                $"Reporting manifest '{manifest.RunId}' has no unique retained signed ledger-presentation checksum for canonical partners-capital resolution.");
        }

        // Artifact rendering replays the frozen population. Release readiness separately
        // revalidates current authorities; new postings cannot replace this run's calculations.
        var snapshot = ReportingLedgerPopulationSnapshot.Decode(sourceCheckpoint);
        if (!string.Equals(
                DeterministicReportingCertifiedArtifactProducer.ComputeCertifiedRowsHash(snapshot.DatasetRows),
                DeterministicReportingCertifiedArtifactProducer.ComputeCertifiedRowsHash(manifest.CertifiedDatasetRows),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ReportingGovernanceException(
                $"Reporting manifest '{manifest.RunId}' activity rows do not match its retained ledger population.");
        }
        var reportPack = snapshot.Replay();
        var resolvedPresentationEvidence =
            ReportingCertifiedLedgerPresentationBinding.BuildEvidenceId(reportPack);
        if (!string.Equals(resolvedPresentationEvidence, certifiedPresentationEvidence, StringComparison.OrdinalIgnoreCase))
        {
            throw new ReportingGovernanceException(
                $"Reporting manifest '{manifest.RunId}' retained ledger replay does not reproduce its certified presentation checksum.");
        }
        var presentation = new ReportingCertifiedLedgerPresentationInput(
            sourceCheckpoint.CheckpointId,
            sourceCheckpoint.CheckpointHash,
            DeterministicReportingCertifiedArtifactProducer.ComputeCertifiedRowsHash(manifest.CertifiedDatasetRows),
            reportPack);

        return ValueTask.FromResult<ReportingCertifiedLedgerPresentationInput?>(presentation);
    }

    private LedgerReportingAuthoritativeSource ResolveSource()
    {
        var journalStore = _services.GetService<ILedgerJournalStore>() as PostgresLedgerJournalStore;
        var tenancyRegistry =
            _services.GetService<IFundProfileTenancyRegistry>() as PostgresFundProfileTenancyRegistry;
        var fundStructure = _services.GetService<IFundStructureService>() as PostgresFundStructureService;
        if (journalStore is null || tenancyRegistry is null || fundStructure is null)
        {
            throw new ReportingAuthoritativeSourceUnavailableException(
                "The PostgreSQL ledger journal, fund tenancy registry, and fund structure authorities are required for certified reporting.");
        }

        return new LedgerReportingAuthoritativeSource(
            journalStore,
            tenancyRegistry,
            fundStructure,
            _services.GetService<TimeProvider>(),
            journalStore,
            capitalCallNotices: _services.GetService<CapitalCallNoticeSourceValidator>());
    }
}
