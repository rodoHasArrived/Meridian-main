using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Application.SecurityMaster.Curves;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Application.Services;
using Meridian.Application.UI;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Ledger;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Ledger;
using Meridian.ReferenceData.SecurityMaster;
using Meridian.Storage;
using Meridian.Storage.Ledger;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Meridian.Application.Composition.Features;

/// <summary>Composes Security Master persistence, read models and optional host workers.</summary>
internal static class SecurityMasterServiceRegistration
{
    internal static SecurityMasterOptions BindOptions(CompositionConfiguration configuration)
    {
        var connection = configuration.BindPostgresConnection<SecurityMasterOptions>(SecurityMasterStartup.ConnectionStringVariable);
        var options = new SecurityMasterOptions
        {
            ConnectionString = connection,
            Schema = configuration.GetSchema(SecurityMasterStartup.SchemaVariable, SecurityMasterStartup.DefaultSchema),
            SnapshotIntervalVersions = ReadCount("MERIDIAN_SECURITY_MASTER_SNAPSHOT_INTERVAL", 50),
            ProjectionReplayBatchSize = ReadCount("MERIDIAN_SECURITY_MASTER_REPLAY_BATCH_SIZE", 500),
            PreloadProjectionCache = configuration.GetBoolean("MERIDIAN_SECURITY_MASTER_PRELOAD_CACHE", true),
            IdentifierHistoryMigrationWritersStopped = configuration.GetBoolean("MERIDIAN_SECURITY_MASTER_IDENTIFIER_HISTORY_WRITERS_STOPPED", false),
            IdentifierHistoryMigrationLegacyWritersRetired = configuration.GetBoolean("MERIDIAN_SECURITY_MASTER_IDENTIFIER_HISTORY_LEGACY_WRITERS_RETIRED", false),
            TermsFormatBackfillLegacyWritersRetired = configuration.GetBoolean("MERIDIAN_SECURITY_MASTER_TERMS_FORMAT_BACKFILL_LEGACY_WRITERS_RETIRED", false),
            EnableCorporateActionRefresh = configuration.GetBoolean("MERIDIAN_SECURITY_MASTER_CORPORATE_ACTION_REFRESH", true),
            ProjectionCacheNotificationsEnabled = configuration.GetBoolean("MERIDIAN_SECURITY_MASTER_PROJECTION_NOTIFICATIONS", true),
            EnableSinglePrincipalCashDividendAttestations = configuration.GetBoolean("SinglePrincipalAttestation:EnableCashDividends", false)
        };

        if (!string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            var result = new SecurityMasterOptionsValidator().Validate(null, options);
            if (result.Failed)
                throw new OptionsValidationException(nameof(SecurityMasterOptions), typeof(SecurityMasterOptions), result.Failures);
        }

        return options;

        int ReadCount(string key, int fallback)
        {
            var value = configuration[key];
            if (string.IsNullOrWhiteSpace(connection) || string.IsNullOrWhiteSpace(value))
                return fallback;
            if (int.TryParse(value, out var count) && count >= 1)
                return count;
            throw new OptionsValidationException(nameof(SecurityMasterOptions), typeof(SecurityMasterOptions),
                [$"{key} must be a positive integer."]);
        }
    }

    internal static void AddValidation(IServiceCollection services)
    {
        services.TryAddSingleton<ISecurityValidationSnapshotStore, FileSecurityValidationSnapshotStore>();
        InstrumentServiceRegistration.AddCashFlowEvidence(services);
        services.TryAddSingleton<ISecurityValidationGateService, SecurityValidationGateService>();
    }

    internal static void AddProfileGovernance(IServiceCollection services)
    {
        // Registered before the profile governance service so its composed constructor, which reads
        // the effective independent-approver requirement, is the one the container selects.
        services.AddSecurityMasterGovernanceRequirements();
        services.TryAddSingleton<ISecurityAssetProfileGovernanceService, SecurityAssetProfileGovernanceService>();
        services.TryAddSingleton<ISecurityAssetProfileCatalog>(sp => sp.GetRequiredService<ISecurityAssetProfileGovernanceService>());
        services.TryAddSingleton(sp => AssetClassValidatorRegistry.CreateDefault(sp.GetRequiredService<ISecurityAssetProfileCatalog>()));
    }

    internal static void AddPersistence(IServiceCollection services, CompositionOptions options, SecurityMasterOptions securityMasterOptions)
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
        services.AddSingleton<ISecurityIdentifierHistoryStore>(sp =>
            (ISecurityIdentifierHistoryStore)sp.GetRequiredService<ISecurityMasterStore>());
        services.AddSingleton<ISecurityUnderlyingGraphStore, PostgresSecurityUnderlyingGraphStore>();
        services.AddSingleton<IOtcContractStore, PostgresOtcContractStore>();
        services.AddSingleton<IOtcCollateralStore, PostgresOtcCollateralStore>();
        InstrumentServiceRegistration.AddProjectionStores(services);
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
        AddServices(services);
        AddWorkers(services, options, securityMasterOptions);
        AddDataQualityAndIngest(services);
    }

    private static void AddServices(IServiceCollection services)
    {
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
        InstrumentServiceRegistration.AddReferenceServices(services);
        // Keep a caller-supplied resolver.
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(Meridian.Contracts.SecurityMaster.ISecurityResolver)))
        {
            services.AddSingleton<SecurityResolver>();
            services.AddSingleton<Meridian.Contracts.SecurityMaster.ISecurityResolver>(sp =>
                sp.GetRequiredService<SecurityResolver>());
        }
    }

    internal static bool HasCorporateActionFetcher(IServiceProviderIsService services) =>
        services.IsService(typeof(IPolygonCorporateActionFetcher)) && services.IsService(typeof(IHttpClientFactory));

    private static void AddWorkers(IServiceCollection services, CompositionOptions options, SecurityMasterOptions securityMasterOptions)
    {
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
            // Request-driven refresh has an owned lifetime in each opted-in host. The scheduled
            // full backfill below remains exclusive to the process-wide worker.
            if (securityMasterOptions.EnableCorporateActionRefresh)
            {
                services.TryAddSingleton<ICorporateActionRefreshAdapter, PolygonCorporateActionRefreshAdapter>();
                services.TryAddSingleton<ICorporateActionRefreshQueue, CorporateActionRefreshQueue>();
            }

            services.AddSingleton<PolygonCorporateActionFetcher>(
                sp => (PolygonCorporateActionFetcher)sp.GetRequiredService<IPolygonCorporateActionFetcher>());
            if (options.EnableProcessWideHostedServices)
            {
                services.AddHostedService<PolygonCorporateActionFetcher>(
                    sp => sp.GetRequiredService<PolygonCorporateActionFetcher>());
            }
        }
    }

    private static void AddDataQualityAndIngest(IServiceCollection services)
    {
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

    internal static void AddDefaults(IServiceCollection services)
    {
        // Register null/stub implementations as fallbacks when Security Master is not configured.
        // These ensure that ASP.NET Core Minimal API routing initialises correctly (unregistered
        // service parameters cause startup crashes) while returning sensible empty / error responses.
        services.TryAddSingleton<ISecurityMasterQueryService, NullSecurityMasterQueryService>();
        services.AddSecurityMasterContractAdapters();
        // Share the inactive implementation without promoting a custom operator
        // service into an ingest or governed-publication authority.
        var inactive = new NullSecurityMasterService();
        services.TryAddSingleton<ISecurityMasterService>(inactive);
        services.TryAddSingleton<ISecurityMasterCorporateActionCommandService, NullSecurityMasterCorporateActionCommandService>();
        InstrumentServiceRegistration.AddReferenceDefaults(services);
        services.TryAddSingleton<ISecurityMasterAmender>(inactive);
        services.TryAddSingleton<IGovernedPublicationAmender>(inactive);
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
    }

}
