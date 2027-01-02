namespace Meridian.Contracts.Api;

/// <summary>
/// Shared UI API routes for the web dashboard and desktop clients.
/// </summary>
public static class UiApiRoutes
{
    public const string IntercompanyAgreements = "/api/fund-structure/intercompany-agreements";
    public const string IntercompanyAgreementOverview = "/api/fund-structure/intercompany-agreements/{id:guid}/overview";

    // Settlement of confirmed intercompany balances and netting (ADR-039); approval prepares drafts and nothing posts.
    public const string IntercompanySettlements = "/api/ledger/intercompany/settlements";
    public const string IntercompanySettlement = "/api/ledger/intercompany/settlements/{instructionId:guid}";
    public const string IntercompanySettlementActions = "/api/ledger/intercompany/settlements/{instructionId:guid}/actions";
    public const string IntercompanySettlementDrafts = "/api/ledger/intercompany/settlements/{instructionId:guid}/drafts";
    public const string IntercompanyNettingPermissions = "/api/ledger/intercompany/settlements/netting-permissions";
    public const string IntercompanyNettingPermissionActions = "/api/ledger/intercompany/settlements/netting-permissions/{permissionId:guid}/actions";
    public const string IntercompanyNettingRuns = "/api/ledger/intercompany/settlements/netting-runs";
    public const string IntercompanyNettingRunPreview = "/api/ledger/intercompany/settlements/netting-runs/preview";
    public const string IntercompanyNettingRun = "/api/ledger/intercompany/settlements/netting-runs/{runId:guid}";

    // Bounded accounting onboarding; retained comparisons and readiness never transfer authority.
    public const string OnboardingWorkspaces = "/api/accounting/onboarding/workspaces";
    public const string OnboardingWorkspace = "/api/accounting/onboarding/workspaces/{workspaceId:guid}";
    public const string OnboardingCriteria = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/criteria";
    public const string OnboardingSources = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/sources";
    public const string OnboardingComparisons = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/comparisons";
    public const string OnboardingDifferenceAssignment = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/differences/{differenceKey}/assignment";
    public const string OnboardingReviews = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/reviews";
    public const string OnboardingPackets = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/packets";
    public const string OnboardingPacket = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/packets/{packetId:guid}";
    public const string OnboardingPacketExport = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/packets/{packetId:guid}/download";
    public const string OnboardingReplay = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/comparisons/{comparisonId}/replay";

    // Shadow-mode onboarding (W11-SHADOW-001): parallel run, certificate and the audited promotion decision.
    public const string OnboardingShadowDesignation = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/shadow-designation";
    public const string OnboardingShadowWithdrawal = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/shadow-designation/withdraw";
    public const string OnboardingOpeningBalances = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/opening-balances";
    public const string OnboardingOpeningBalanceReport = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/opening-balances/report";
    public const string OnboardingDifferenceExplanation = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/differences/{differenceKey}/explanation";
    public const string OnboardingCertificates = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/certificates";
    public const string OnboardingCertificate = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/certificates/{certificateId:guid}";
    public const string OnboardingPromotion = "/api/accounting/onboarding/workspaces/{workspaceId:guid}/promotion";
    public const string OnboardingBookOfRecordStatus = "/api/accounting/onboarding/ledger-books/{ledgerBookId:guid}/book-of-record";

    // Health and status endpoints served by the ASP.NET Core workstation host
    public const string Health = "/health";
    public const string HealthDetailed = "/health/detailed";
    public const string Ready = "/ready";
    public const string Live = "/live";
    public const string Metrics = "/metrics";
    public const string Status = "/api/status";
    public const string Errors = "/api/errors";
    public const string Backpressure = "/api/backpressure";
    public const string ProvidersLatency = "/api/providers/latency";
    public const string Connections = "/api/connections";

    // Configuration endpoints
    public const string Config = "/api/config";
    public const string ConfigEffective = "/api/config/effective";
    public const string ConfigDataSource = "/api/config/datasource";
    public const string ConfigAlpaca = "/api/config/alpaca";
    public const string ConfigAlpacaFeed = "/api/config/alpaca/feed";
    public const string ConfigStorage = "/api/config/storage";
    public const string ConfigSymbols = "/api/config/symbols";
    public const string ConfigDataSources = "/api/config/datasources";
    public const string ConfigDataSourcesDefaults = "/api/config/datasources/defaults";
    public const string ConfigDataSourcesFailover = "/api/config/datasources/failover";
    public const string ConfigDerivatives = "/api/config/derivatives";

    // Backfill endpoints
    public const string BackfillProviders = "/api/backfill/providers";
    public const string BackfillStatus = "/api/backfill/status";
    public const string BackfillRun = "/api/backfill/run";
    public const string BackfillRunPreview = "/api/backfill/run/preview";
    public const string BackfillClone = "/api/backfill/receipts/{receiptId:guid}/clone";
    public const string BackfillReceipts = "/api/backfill/receipts";
    public const string BackfillReceipt = "/api/backfill/receipts/{receiptId:guid}";
    public const string BackfillProgress = "/api/backfill/progress";
    public const string BackfillHealth = "/api/backfill/health";
    public const string BackfillResolve = "/api/backfill/resolve/{symbol}";
    public const string BackfillGapFill = "/api/backfill/gap-fill";
    public const string BackfillPresets = "/api/backfill/presets";
    public const string BackfillExecutions = "/api/backfill/executions";
    public const string BackfillExecutionReceipt = "/api/backfill/executions/{executionId}/receipts/{revisionId}";
    public const string BackfillExecutionInterruption = "/api/backfill/executions/{executionId}/interruption";
    public const string BackfillStatistics = "/api/backfill/statistics";
    public const string BackfillSchedules = "/api/backfill/schedules";
    public const string BackfillSchedulesById = "/api/backfill/schedules/{id}";
    public const string BackfillSchedulesDelete = "/api/backfill/schedules/{id}/delete";
    public const string BackfillSchedulesEnable = "/api/backfill/schedules/{id}/enable";
    public const string BackfillSchedulesDisable = "/api/backfill/schedules/{id}/disable";
    public const string BackfillSchedulesRun = "/api/backfill/schedules/{id}/run";
    public const string BackfillSchedulesHistory = "/api/backfill/schedules/{id}/history";
    public const string BackfillSchedulesTemplates = "/api/backfill/schedules/templates";

    // Backfill checkpoint/resume endpoints (P0: expose checkpoint semantics to users)
    public const string BackfillCheckpoints = "/api/backfill/checkpoints";
    public const string BackfillCheckpointsResumable = "/api/backfill/checkpoints/resumable";
    public const string BackfillCheckpointsValidation = "/api/backfill/checkpoints/validation";
    public const string BackfillCheckpointById = "/api/backfill/checkpoints/{jobId}";
    public const string BackfillCheckpointResume = "/api/backfill/checkpoints/{jobId}/resume";
    public const string BackfillCheckpointPending = "/api/backfill/checkpoints/{jobId}/pending";

    // Ingestion job endpoints (P0: unified job contract)
    public const string IngestionJobs = "/api/ingestion/jobs";
    public const string IngestionJobById = "/api/ingestion/jobs/{jobId}";
    public const string IngestionJobTransition = "/api/ingestion/jobs/{jobId}/transition";

    // Governed Data workspace operations and assurance endpoints
    public const string WorkstationIngestionOperations = "/api/workstation/data/ingestion-operations";
    public const string WorkstationIngestionOperationById = "/api/workstation/data/ingestion-operations/{jobId}";
    public const string WorkstationIngestionOperationAction = "/api/workstation/data/ingestion-operations/{jobId}/actions/{action}";
    public const string WorkstationStorageAssurance = "/api/workstation/data/storage-assurance";
    public const string WorkstationStorageMaintenancePreview = "/api/workstation/data/storage-assurance/actions/preview";
    public const string WorkstationStorageMaintenanceExecute = "/api/workstation/data/storage-assurance/actions/execute";

    // Backfill provider metadata and status endpoints
    public const string BackfillProviderMetadata = "/api/backfill/providers/metadata";
    public const string BackfillProviderStatuses = "/api/backfill/providers/statuses";
    public const string BackfillFallbackChain = "/api/backfill/providers/fallback-chain";
    public const string BackfillDryRunPlan = "/api/backfill/providers/dry-run-plan";
    public const string BackfillProviderConfigAudit = "/api/backfill/providers/audit";

    // Provider endpoints
    public const string ProviderDataProjection = "/api/providers/data-projection";
    public const string ProviderComparison = "/api/providers/comparison";
    public const string ProviderStatus = "/api/providers/status";
    public const string ProviderMetrics = "/api/providers/metrics";
    public const string ProviderConfigure = "/api/providers/configure";
    public const string ProviderConnections = "/api/providers/connections";
    public const string ProviderConnectionTemplates = "/api/provider-routing/templates";
    public const string ProviderConnectionTemplateExport = "/api/provider-routing/templates/export";
    public const string ProviderConnectionTemplateImport = "/api/provider-routing/templates/import";
    public const string ProviderConnectionTemplateSetups = "/api/provider-routing/templates/setups";
    public const string ProviderConnectionTemplateSetup = "/api/provider-routing/templates/setups/{setupId}";
    public const string ProviderConnectionTemplateSetupTest = "/api/provider-routing/templates/setups/{setupId}/test";
    public const string ProviderCredentialMutation = "/api/providers/{providerId}/credentials";
    public const string ProviderCredentialVerify = "/api/providers/{providerId}/verify";
    public const string ProviderCredentialVerifyDraft = "/api/providers/{providerId}/verify-draft";
    public const string ProviderCatalog = "/api/providers/catalog";
    public const string ProviderCatalogById = "/api/providers/catalog/{providerId}";
    public const string ProviderById = "/api/providers/{providerName}";
    public const string ProviderFailover = "/api/providers/failover";
    public const string ProviderFailoverTrigger = "/api/providers/failover/trigger";
    public const string ProviderFailoverReset = "/api/providers/failover/reset";
    public const string ProviderRateLimits = "/api/providers/rate-limits";
    public const string ProviderQuota = "/api/providers/{providerId}/quota";
    public const string ProviderRateLimitHistory = "/api/providers/{providerName}/rate-limit-history";
    public const string ProviderCapabilities = "/api/providers/capabilities";
    public const string ProviderCapabilityMatrix = "/api/providers/capability-matrix";
    public const string ProviderSwitch = "/api/providers/switch";
    public const string ProviderTest = "/api/providers/{providerName}/test";
    public const string ProviderFailoverThresholds = "/api/providers/failover-thresholds";
    public const string ProviderHealth = "/api/providers/health";
    public const string ProviderReadiness = "/api/providers/readiness";
    public const string ProviderInstrumentAvailability = "/api/providers/instrument-availability";
    public const string ProviderRoutingConnections = "/api/provider-routing/connections";
    public const string ProviderRoutingConnectionRuntimeCredentialStatus = "/api/provider-routing/connections/{connectionId}/runtime-credentials/status";
    public const string ProviderRoutingConnectionRuntimeCredentialApply = "/api/provider-routing/connections/{connectionId}/runtime-credentials/apply";
    public const string ProviderRoutingConnectionRuntimeCredentials = "/api/provider-routing/connections/{connectionId}/runtime-credentials";
    public const string ProviderRoutingConnectionCredentialMigrationPreview = "/api/provider-routing/connections/{connectionId}/credentials/migration-preview";
    public const string ProviderRoutingConnectionCredentialMigrate = "/api/provider-routing/connections/{connectionId}/credentials/migrate";
    public const string ProviderRoutingConnectionCredentialRollback = "/api/provider-routing/connections/{connectionId}/credentials/rollback";
    public const string ProviderRoutingConnectionCredentialFinalize = "/api/provider-routing/connections/{connectionId}/credentials/finalize";
    public const string ProviderRoutingConnectionCapabilities = "/api/provider-routing/connection-capabilities";
    public const string ProviderRoutingInstitutions = "/api/provider-routing/institutions";
    public const string ProviderRoutingConnectionEntitlements = "/api/provider-routing/connection-entitlements";
    public const string ProviderRoutingConnectionInstitution = "/api/provider-routing/connections/{connectionId}/institution";
    public const string ProviderRoutingConnectionBindings = "/api/provider-routing/connections/{connectionId}/bindings";
    public const string ProviderRoutingConnectionBinding = "/api/provider-routing/connections/{connectionId}/bindings/{bindingId}";
    public const string ProviderRoutingConnectionAccounts = "/api/provider-routing/connections/{connectionId}/accounts";
    public const string ProviderRoutingConnectionAccountDiscovery = "/api/provider-routing/connections/{connectionId}/accounts/discover";
    public const string ProviderRoutingAccountLookup = "/api/provider-routing/account-lookup";
    public const string ProviderRoutingManifestConnectionLink = "/api/provider-routing/manifest-connections/{connectionId}/link";
    public const string ProviderRoutingBindings = "/api/provider-routing/bindings";
    public const string PortfolioBrokerReportedAccounts = "/api/portfolio/broker-reported-accounts";
    public const string PortfolioBrokerFinancingCapacity = "/api/portfolio/broker-financing-capacity";
    public const string PortfolioBrokerAccountChanges = "/api/portfolio/broker-account-changes";
    public const string PortfolioMarginLoanHistory = "/api/portfolio/margin-loan-history";
    public const string PortfolioMarginInterestEvents = "/api/portfolio/margin-loan-history/interest-events";
    public const string PortfolioMarginRateComparison = "/api/portfolio/margin-loan-history/rate-comparison";
    public const string ProviderRoutingTrustSnapshots = "/api/provider-routing/trust-snapshots";
    public const string ProviderRoutingPreview = "/api/provider-routing/preview";

    // Plaid governed provider endpoints
    public const string FinancialSyncConnections = "/api/financial-sync/connections";
    public const string FinancialSyncRuns = "/api/financial-sync/runs";
    public const string FinancialSyncRun = "/api/financial-sync/runs/{runId:guid}";
    public const string FinancialSyncExceptions = "/api/financial-sync/runs/{runId:guid}/exceptions";
    public const string FinancialSyncRetry = "/api/financial-sync/runs/{runId:guid}/retry";
    public const string FinancialSyncRevalidate = "/api/financial-sync/runs/{runId:guid}/revalidate";
    public const string FinancialSyncResolve = "/api/financial-sync/exceptions/{exceptionId:guid}/resolve";
    public const string PlaidItems = "/api/plaid/items";
    public const string PlaidAccounts = "/api/plaid/accounts";
    public const string PlaidInstitutionSearch = "/api/plaid/institutions/search";
    public const string PlaidLinkToken = "/api/plaid/link-token";
    public const string PlaidPublicTokenExchange = "/api/plaid/public-token/exchange";
    public const string PlaidInvestmentReviews = "/api/plaid/investment-reviews";
    public const string PlaidInvestmentReview = "/api/plaid/items/{itemId}/investment-review";
    public const string PlaidForgetInvestmentReview = "/api/plaid/items/{itemId}/forget-investment-review";
    public const string PlaidPendingLinks = "/api/plaid/pending-links";
    public const string PlaidRecoverPending = "/api/plaid/items/{itemId}/recover-pending";
    public const string PlaidRemovePending = "/api/plaid/items/{itemId}/remove-pending";
    public const string PlaidApproveMapping = "/api/plaid/items/{itemId}/approve-mapping";
    public const string PlaidItemSync = "/api/plaid/items/{itemId}/sync";
    public const string PlaidItemRestoreAccess = "/api/plaid/items/{itemId}/restore-access";
    public const string PlaidWebhook = "/api/plaid/webhook";
    public const string PlaidSandboxTransfer = "/api/plaid/transfers/sandbox";
    public const string PlaidTransfer = "/api/plaid/transfers/{pendingPaymentId:guid}";
    public const string PlaidTransferStatusRead = "/api/plaid/transfers/{pendingPaymentId:guid}/status";
    public const string PlaidTransferResolution = "/api/plaid/transfers/{pendingPaymentId:guid}/resolution";

    // Accounting system / external GL provider endpoints
    public const string AccountingSystemProviders = "/api/accounting-system/providers";
    public const string AccountingSystemProductionReadiness = "/api/accounting-system/production-readiness";
    public const string AccountingSystemImportPreview = "/api/accounting-system/import/preview";
    public const string ExternalGlReviewWorkspace = "/api/accounting-system/review";
    public const string ExternalGlReviewRevision = "/api/accounting-system/review/revision";
    public const string ExternalGlReviewRun = "/api/accounting-system/review/run";
    public const string ExternalGlReviewVerifications = "/api/accounting-system/review/verifications";
    public const string ExternalGlReviewDownload = "/api/accounting-system/review/download";
    public const string ExternalGlReviewDraftPolicy = "/api/accounting-system/review/policies/draft";
    public const string ExternalGlReviewCertifyPolicy = "/api/accounting-system/review/policies/certify";
    public const string ExternalGlReviewCapture = "/api/accounting-system/review/imports";
    public const string ExternalGlReviewStart = "/api/accounting-system/review/runs";
    public const string ExternalGlReviewResume = "/api/accounting-system/review/runs/resume";
    public const string ExternalGlReviewPrepareTransfer = "/api/accounting-system/review/transfers/prepare";
    public const string ExternalGlReviewApproveTransfer = "/api/accounting-system/review/transfers/approve";
    public const string ExternalGlReviewVerifyTransfer = "/api/accounting-system/review/transfers/verify";
    public const string AccountingSystemImportLatest = "/api/accounting-system/import/latest";
    public const string AccountingSystemReconciliationLatest = "/api/accounting-system/reconciliation/latest";
    public const string AccountingSystemTrialBalanceFilePreview = "/api/accounting-system/trial-balance-files/preview";
    public const string AccountingSystemTrialBalanceFileInspect = "/api/accounting-system/trial-balance-files/inspect";
    public const string AccountingSystemTrialBalanceFileAccept = "/api/accounting-system/trial-balance-files/accept";
    public const string AccountingSystemTrialBalanceFileReceipts = "/api/accounting-system/trial-balance-files/receipts";
    public const string AccountingSystemTrialBalanceFileExport = "/api/accounting-system/trial-balance-files/export";
    public const string AccountingSystemMappingProfiles = "/api/accounting-system/mapping-profiles";
    public const string ExternalGlPosting = "/api/accounting-system/posting/{fundProfileId}/{ledgerBookId:guid}";
    public const string AccountingSystemExportPackages = "/api/accounting-system/export-packages";
    public const string AccountingSystemExportPackageManifest = "/api/accounting-system/export-packages/{exportPackageId}/manifest";
    public const string AccountingSystemExportPackageCertification = "/api/accounting-system/export-packages/certification";
    public const string AccountingSystemMigrationRuns = "/api/accounting-system/migration-runs";
    public const string AccountingSystemMigrationRunArtifacts = "/api/accounting-system/migration-run-artifacts";
    public const string AccountingSystemMigrationWorkerPlans = "/api/accounting-system/migration-worker-plans";
    public const string AccountingSystemTenantAdministrationProfile = "/api/accounting-system/tenant-administration-profile";
    public const string AccountingSystemProductionCertificationProfile = "/api/accounting-system/production-certification-profile";
    public const string AccountingSystemQuickBooksOAuthStart = "/api/accounting-system/quickbooks/oauth/start";
    public const string AccountingSystemQuickBooksOAuthCallback = "/api/accounting-system/quickbooks/oauth/callback";

    /// <summary>
    /// Unified traffic-light health dashboard across all providers.
    /// Returns green/yellow/red overall status with per-provider detail.
    /// </summary>
    public const string ProvidersDashboard = "/api/providers/dashboard";

    // Interactive Brokers specific endpoints
    public const string IBStatus = "/api/providers/ib/status";
    public const string IBErrorCodes = "/api/providers/ib/error-codes";
    public const string IBLimits = "/api/providers/ib/limits";
    public const string IBResults = "/api/workstation/ib/results";

    // Failover endpoints
    public const string FailoverConfig = "/api/failover/config";
    public const string FailoverRules = "/api/failover/rules";
    public const string FailoverForce = "/api/failover/force/{ruleId}";
    public const string FailoverHealth = "/api/failover/health";

    // Symbol management endpoints
    public const string Symbols = "/api/symbols";
    public const string SymbolsMonitored = "/api/symbols/monitored";
    public const string SymbolsArchived = "/api/symbols/archived";
    public const string SymbolStatus = "/api/symbols/{symbol}/status";
    public const string SymbolsAdd = "/api/symbols/add";
    public const string SymbolRemove = "/api/symbols/{symbol}/remove";
    public const string SymbolTrades = "/api/symbols/{symbol}/trades";
    public const string SymbolDepth = "/api/symbols/{symbol}/depth";
    public const string SymbolsStatistics = "/api/symbols/statistics";
    public const string SymbolsValidate = "/api/symbols/validate";
    public const string SymbolArchive = "/api/symbols/{symbol}/archive";
    public const string SymbolsBulkAdd = "/api/symbols/bulk-add";
    public const string SymbolsBulkRemove = "/api/symbols/bulk-remove";
    public const string SymbolsSearch = "/api/symbols/search";
    public const string SymbolsBatch = "/api/symbols/batch";
    public const string SymbolMappings = "/api/symbols/mappings";
    public const string CanonicalSymbolRegistry = "/api/symbols/registry";

    // Catalog search and discovery endpoints
    public const string CatalogSearch = "/api/catalog/search";
    public const string CatalogTimeline = "/api/catalog/timeline";
    public const string CatalogSymbols = "/api/catalog/symbols";
    public const string CatalogCoverage = "/api/catalog/coverage";

    // Storage endpoints
    public const string StorageProfiles = "/api/storage/profiles";
    public const string StorageStats = "/api/storage/stats";
    public const string StorageBreakdown = "/api/storage/breakdown";
    public const string StorageSymbolInfo = "/api/storage/symbol/{symbol}/info";
    public const string StorageSymbolStats = "/api/storage/symbol/{symbol}/stats";
    public const string StorageSymbolFiles = "/api/storage/symbol/{symbol}/files";
    public const string StorageSymbolPath = "/api/storage/symbol/{symbol}/path";
    public const string StorageHealth = "/api/storage/health";
    public const string StorageCleanupCandidates = "/api/storage/cleanup/candidates";
    public const string StorageCleanup = "/api/storage/cleanup";
    public const string StorageArchiveStats = "/api/storage/archive/stats";
    public const string StorageCatalog = "/api/storage/catalog";
    public const string StorageSearchFiles = "/api/storage/search/files";
    public const string StorageHealthCheck = "/api/storage/health/check";
    public const string StorageHealthOrphans = "/api/storage/health/orphans";
    public const string StorageTiersMigrate = "/api/storage/tiers/migrate";
    public const string StorageTiersStatistics = "/api/storage/tiers/statistics";
    public const string StorageTiersPlan = "/api/storage/tiers/plan";
    public const string StorageMaintenanceDefrag = "/api/storage/maintenance/defrag";
    public const string StorageConvertParquet = "/api/storage/convert-parquet";
    public const string StorageCapacityForecast = "/api/storage/capacity-forecast";
    public const string StorageLifecycleHolds = "/api/storage/lifecycle/holds";
    public const string StorageLifecycleHoldRelease = "/api/storage/lifecycle/holds/{holdId}/release";
    public const string StorageLifecycleScopePreview = "/api/storage/lifecycle/scope/preview";
    public const string StorageLifecycleScopeExecute = "/api/storage/lifecycle/scope/execute";
    public const string StorageLifecycleDispositionPreview = "/api/storage/lifecycle/disposition-preview";
    public const string StorageLifecycleOrphanPreview = "/api/storage/lifecycle/orphan-preview";
    public const string StorageLifecycleDispositionReceipts = "/api/storage/lifecycle/disposition-receipts";
    public const string StorageLifecycleArchiveIntegrity = "/api/storage/lifecycle/archive-integrity";
    public const string StorageLifecycleArchiveRetrievalPreview = "/api/storage/lifecycle/archive-retrieval/preview";
    public const string StorageLifecycleArchiveRetrieval = "/api/storage/lifecycle/archive-retrieval";
    public const string StorageLifecycleArchiveRetrievals = "/api/storage/lifecycle/archive-retrievals";
    public const string StorageLifecycleStorageUsage = "/api/storage/lifecycle/storage-usage";
    public const string StorageWorkingSets = "/api/storage/working-sets";
    public const string StorageWorkingSetById = "/api/storage/working-sets/{workingSetId}";
    public const string StorageWorkingSetVerify = "/api/storage/working-sets/{workingSetId}/verify";
    public const string StorageWorkingSetRetire = "/api/storage/working-sets/{workingSetId}/retire";

    // Historical data query endpoints
    public const string HistoricalData = "/api/historical";

    // Quality/drops endpoints
    public const string QualityDrops = "/api/quality/drops";
    public const string QualityDropsBySymbol = "/api/quality/drops/{symbol}";

    // Quality monitoring endpoints (DataQualityMonitoringService)
    public const string QualityDashboard = "/api/quality/dashboard";
    public const string QualityMetrics = "/api/quality/metrics";
    public const string QualityCompleteness = "/api/quality/completeness";
    public const string QualityCompletenessBySymbol = "/api/quality/completeness/{symbol}";
    public const string QualityCompletenessSummary = "/api/quality/completeness/summary";
    public const string QualityCompletenessLow = "/api/quality/completeness/low";
    public const string QualityGaps = "/api/quality/gaps";
    public const string QualityGapAnalysis = "/api/quality/gap-analysis";
    public const string QualityGapsBySymbol = "/api/quality/gaps/{symbol}";
    public const string QualityGapsTimeline = "/api/quality/gaps/timeline/{symbol}";
    public const string QualityGapsStatistics = "/api/quality/gaps/statistics";
    public const string QualityErrors = "/api/quality/errors";
    public const string QualityErrorsBySymbol = "/api/quality/errors/{symbol}";
    public const string QualityErrorsStatistics = "/api/quality/errors/statistics";
    public const string QualityErrorsTopSymbols = "/api/quality/errors/top-symbols";
    public const string QualityAnomalies = "/api/quality/anomalies";
    public const string QualityAnomaliesBySymbol = "/api/quality/anomalies/{symbol}";
    public const string QualityAnomaliesUnacknowledged = "/api/quality/anomalies/unacknowledged";
    public const string QualityAnomaliesAcknowledge = "/api/quality/anomalies/{anomalyId}/acknowledge";
    public const string QualityAnomaliesStatistics = "/api/quality/anomalies/statistics";
    public const string QualityAnomaliesStale = "/api/quality/anomalies/stale";
    public const string QualityLatency = "/api/quality/latency";
    public const string QualityLatencyBySymbol = "/api/quality/latency/{symbol}";
    public const string QualityLatencyHistogram = "/api/quality/latency/{symbol}/histogram";
    public const string QualityLatencyStatistics = "/api/quality/latency/statistics";
    public const string QualityLatencyHigh = "/api/quality/latency/high";
    public const string QualityComparison = "/api/quality/comparison/{symbol}";
    public const string QualityComparisonDiscrepancies = "/api/quality/comparison/discrepancies";
    public const string QualityComparisonStatistics = "/api/quality/comparison/statistics";
    public const string QualitySourceAgreement = "/api/quality/source-agreement/{symbol}";
    public const string QualityCrossProviderPolicy = "/api/quality/cross-provider/policy";
    public const string QualityCrossProviderPreview = "/api/quality/cross-provider/preview";
    public const string QualityReportsDaily = "/api/quality/reports/daily";
    public const string QualityReportsWeekly = "/api/quality/reports/weekly";
    public const string QualityReportsExport = "/api/quality/reports/export";
    public const string QualityHealth = "/api/quality/health";
    public const string QualityHealthBySymbol = "/api/quality/health/{symbol}";
    public const string QualityHealthUnhealthy = "/api/quality/health/unhealthy";

    // SLA monitoring endpoints
    public const string SlaStatus = "/api/sla/status";
    public const string SlaStatusBySymbol = "/api/sla/status/{symbol}";
    public const string SlaViolations = "/api/sla/violations";
    public const string SlaHealth = "/api/sla/health";
    public const string SlaMetrics = "/api/sla/metrics";

    // Storage quality endpoints
    public const string StorageQualitySummary = "/api/storage/quality/summary";
    public const string StorageQualityScores = "/api/storage/quality/scores";
    public const string StorageQualitySymbol = "/api/storage/quality/symbol/{symbol}";
    public const string StorageQualityAlerts = "/api/storage/quality/alerts";
    public const string StorageQualityAlertAcknowledge = "/api/storage/quality/alerts/{alertId}/acknowledge";
    public const string StorageQualityRankings = "/api/storage/quality/rankings/{symbol}";
    public const string StorageQualityTrends = "/api/storage/quality/trends";
    public const string StorageQualityAnomalies = "/api/storage/quality/anomalies";
    public const string StorageQualityCheck = "/api/storage/quality/check";

    // Diagnostics endpoints
    public const string DiagnosticsDryRun = "/api/diagnostics/dry-run";
    public const string DiagnosticsProviders = "/api/diagnostics/providers";
    public const string DiagnosticsStorage = "/api/diagnostics/storage";
    public const string DiagnosticsConfig = "/api/diagnostics/config";
    public const string DiagnosticsBundle = "/api/diagnostics/bundle";
    public const string DiagnosticsBundles = "/api/diagnostics/bundles";
    public const string DiagnosticsBundleDownload = "/api/diagnostics/bundles/{bundleId}/download";
    public const string DiagnosticsAutomation = "/api/diagnostics/automation";
    public const string DiagnosticsRecovery = "/api/diagnostics/recovery";
    public const string DiagnosticsMetrics = "/api/diagnostics/metrics";
    public const string DiagnosticsValidate = "/api/diagnostics/validate";
    public const string DiagnosticsProviderTest = "/api/diagnostics/providers/{providerName}/test";
    public const string DiagnosticsQuickCheck = "/api/diagnostics/quick-check";
    public const string DiagnosticsShowConfig = "/api/diagnostics/show-config";
    public const string DiagnosticsErrorCodes = "/api/diagnostics/error-codes";
    public const string DiagnosticsSelftest = "/api/diagnostics/selftest";
    public const string DiagnosticsValidateCredentials = "/api/diagnostics/validate-credentials";
    public const string DiagnosticsTestConnectivity = "/api/diagnostics/test-connectivity";
    public const string DiagnosticsValidateConfig = "/api/diagnostics/validate-config";
    public const string DiagnosticsCoordination = "/api/diagnostics/coordination";

    // Admin/Maintenance endpoints
    public const string AdminMaintenanceSchedule = "/api/admin/maintenance/schedule";
    public const string AdminMaintenanceRun = "/api/admin/maintenance/run";
    public const string AdminMaintenanceRunById = "/api/admin/maintenance/run/{runId}";
    public const string AdminMaintenanceHistory = "/api/admin/maintenance/history";
    public const string AdminStorageTiers = "/api/admin/storage/tiers";
    public const string AdminStorageMigrate = "/api/admin/storage/migrate/{targetTier}";
    public const string AdminStorageUsage = "/api/admin/storage/usage";
    public const string AdminRetention = "/api/admin/retention";
    public const string AdminRetentionDelete = "/api/admin/retention/{policyId}/delete";
    public const string AdminRetentionApply = "/api/admin/retention/apply";
    public const string AdminCleanupPreview = "/api/admin/cleanup/preview";
    public const string AdminCleanupExecute = "/api/admin/cleanup/execute";
    public const string AdminStoragePermissions = "/api/admin/storage/permissions";
    public const string AdminSelftest = "/api/admin/selftest";
    public const string AdminErrorCodes = "/api/admin/error-codes";
    public const string AdminShowConfig = "/api/admin/show-config";
    public const string AdminQuickCheck = "/api/admin/quick-check";

    // Maintenance schedules
    public const string MaintenanceSchedules = "/api/maintenance/schedules";
    public const string MaintenanceSchedulesById = "/api/maintenance/schedules/{id}";
    public const string MaintenanceSchedulesDelete = "/api/maintenance/schedules/{id}/delete";
    public const string MaintenanceSchedulesEnable = "/api/maintenance/schedules/{id}/enable";
    public const string MaintenanceSchedulesDisable = "/api/maintenance/schedules/{id}/disable";
    public const string MaintenanceSchedulesRun = "/api/maintenance/schedules/{id}/run";
    public const string MaintenanceSchedulesHistory = "/api/maintenance/schedules/{id}/history";

    // Cron schedule validation
    public const string SchedulesCronValidate = "/api/schedules/cron/validate";
    public const string SchedulesCronNextRuns = "/api/schedules/cron/next-runs";

    // Analytics endpoints
    public const string AnalyticsGaps = "/api/analytics/gaps";
    public const string AnalyticsGapsRepair = "/api/analytics/gaps/repair";
    public const string AnalyticsCompare = "/api/analytics/compare";
    public const string AnalyticsLatency = "/api/analytics/latency";
    public const string AnalyticsLatencyStats = "/api/analytics/latency/stats";
    public const string AnalyticsAnomalies = "/api/analytics/anomalies";
    public const string AnalyticsQualityReport = "/api/analytics/quality-report";
    public const string AnalyticsCompleteness = "/api/analytics/completeness";
    public const string AnalyticsThroughput = "/api/analytics/throughput";
    public const string AnalyticsRateLimits = "/api/analytics/rate-limits";

    // System health endpoints
    public const string HealthSummary = "/api/health/summary";
    public const string HealthProviders = "/api/health/providers";
    public const string HealthProviderDiagnostics = "/api/health/providers/{provider}/diagnostics";
    public const string HealthStorage = "/api/health/storage";
    public const string HealthEvents = "/api/health/events";
    public const string HealthObjectives = "/api/health/objectives";
    public const string HealthMetrics = "/api/health/metrics";
    public const string HealthProviderTest = "/api/health/providers/{provider}/test";
    public const string HealthDiagnosticsBundle = "/api/health/diagnostics/bundle";

    // Trading calendar endpoints
    public const string CalendarStatus = "/api/calendar/status";
    public const string CalendarHolidays = "/api/calendar/holidays";
    public const string CalendarTradingDays = "/api/calendar/trading-days";


    // Security Master endpoints
    public const string SecurityMasterById = "/api/security-master/{securityId:guid}";
    public const string SecurityMasterValidation = "/api/security-master/{securityId:guid}/validation";
    public const string SecurityMasterResolveRecorded = "/api/security-master/resolve/recorded";
    public const string SecurityMasterUniverse = "/api/security-master/universe";
    public const string SecurityMasterResolve = "/api/security-master/resolve";
    public const string SecurityMasterSearch = "/api/security-master/search";
    public const string SecurityMasterAssetClasses = "/api/security-master/asset-classes";
    public const string SecurityMasterAssetClassDefinition = "/api/security-master/asset-classes/{assetClass}";
    public const string SecurityMasterRegistryProjection = "/api/security-master/projections/{assetClass}/{securityId:guid}";
    public const string SecurityMasterAssetProfiles = "/api/security-master/asset-profiles";
    public const string SecurityMasterAssetProfilePromotionCandidates = "/api/security-master/asset-profiles/promotion-candidates";
    public const string SecurityMasterAssetProfileLineage = "/api/security-master/asset-profiles/{profileId}/lineage";
    public const string SecurityMasterAssetProfileDrafts = "/api/security-master/asset-profiles/drafts";
    public const string SecurityMasterAssetProfileApprove = "/api/security-master/asset-profiles/approve";
    public const string SecurityMasterAssetProfileRollback = "/api/security-master/asset-profiles/rollback";
    public const string SecurityMasterHistory = "/api/security-master/{securityId:guid}/history";
    public const string SecurityMasterRevisionUsage = "/api/security-master/{securityId:guid}/revisions/{version:long}/usage";
    public const string SecurityMasterCreate = "/api/security-master";
    public const string SecurityMasterAmend = "/api/security-master/amend";
    public const string SecurityMasterDeactivate = "/api/security-master/deactivate";
    public const string SecurityMasterAliasesUpsert = "/api/security-master/aliases/upsert";
    public const string SecurityMasterTradingParameters = "/api/security-master/{securityId:guid}/trading-parameters";
    public const string SecurityMasterPreferredEquityTerms = "/api/security-master/{securityId:guid}/preferred-equity-terms";
    public const string SecurityMasterConvertibleEquityTerms = "/api/security-master/{securityId:guid}/convertible-equity-terms";
    public const string SecurityMasterTermBlock = "/api/security-master/{securityId:guid}/terms/{blockKey}";
    public const string SecurityMasterCorporateActions = "/api/security-master/{securityId:guid}/corporate-actions";
    public const string SecurityMasterIncomeCashFlows = "/api/security-master/{securityId:guid}/income-cash-flows";
    public const string SecurityMasterInstrumentTerms = "/api/security-master/{securityId:guid}/instrument-terms";
    public const string SecurityMasterFactorHistory = "/api/security-master/{securityId:guid}/factor-history";
    public const string SecurityMasterFactorDrift = "/api/security-master/factor-drift";
    public const string SecurityMasterUnderlyings = "/api/security-master/{securityId:guid}/underlyings";
    public const string SecurityMasterUnderlyingLink = "/api/security-master/{securityId:guid}/underlyings/{linkId:guid}";
    public const string SecurityMasterContracts = "/api/security-master/{securityId:guid}/contracts";
    public const string SecurityMasterOtcMasterAgreements = "/api/security-master/otc/master-agreements";
    public const string SecurityMasterOtcMasterAgreement = "/api/security-master/otc/master-agreements/{agreementId:guid}";
    public const string SecurityMasterOtcCounterpartyConcentration = "/api/security-master/otc/counterparty-concentration";
    public const string SecurityMasterOtcCollateralAgreements = "/api/security-master/otc/collateral-agreements";
    public const string SecurityMasterOtcCollateralAgreement = "/api/security-master/otc/collateral-agreements/{collateralAgreementId:guid}";
    public const string SecurityMasterOtcNettingSets = "/api/security-master/otc/netting-sets";
    public const string SecurityMasterOtcNettingSet = "/api/security-master/otc/netting-sets/{nettingSetId:guid}";
    public const string SecurityMasterOtcContracts = "/api/security-master/otc/contracts";
    public const string SecurityMasterOtcContract = "/api/security-master/otc/contracts/{contractId:guid}";
    public const string SecurityMasterOtcContractLifecycle = "/api/security-master/otc/contracts/{contractId:guid}/lifecycle";
    public const string SecurityMasterOtcNettingSetExposureSnapshots = "/api/security-master/otc/netting-sets/{nettingSetId:guid}/exposure-snapshots";
    public const string SecurityMasterOtcExposureSnapshot = "/api/security-master/otc/exposure-snapshots/{snapshotId:guid}";
    public const string SecurityMasterOtcCollateralBalances = "/api/security-master/otc/collateral-balances";
    public const string SecurityMasterOtcCollateralAgreementBalances = "/api/security-master/otc/collateral-agreements/{collateralAgreementId:guid}/collateral-balances";
    public const string SecurityMasterOtcMarginCalls = "/api/security-master/otc/margin-calls";
    public const string SecurityMasterOtcMarginCall = "/api/security-master/otc/margin-calls/{callId:guid}";
    public const string SecurityMasterOtcMarginCallTransition = "/api/security-master/otc/margin-calls/{callId:guid}/transition";
    public const string SecurityMasterOtcNettingSetMarginCalls = "/api/security-master/otc/netting-sets/{nettingSetId:guid}/margin-calls";
    public const string SecurityMasterCorporateActionsIngest = "/api/security-master/corporate-actions/ingest";
    public const string SecurityMasterCorporateActionsInbox = "/api/security-master/corporate-actions/inbox";
    public const string SecurityMasterCorporateActionsInboxApply = "/api/security-master/corporate-actions/inbox/apply";
    public const string SecurityMasterCorporateActionSourceProposals = "/api/security-master/corporate-actions/source-proposals";
    public const string SecurityMasterCorporateActionSourceProposal = "/api/security-master/corporate-actions/source-proposals/{proposalId:guid}";
    public const string SecurityMasterCorporateActionSourceProposalAccept = "/api/security-master/corporate-actions/source-proposals/{proposalId:guid}/accept";
    public const string SecurityMasterCorporateActionSourceProposalReject = "/api/security-master/corporate-actions/source-proposals/{proposalId:guid}/reject";
    public const string SecurityMasterCorporateActionSourceProposalImpact = "/api/security-master/corporate-actions/source-proposals/{proposalId:guid}/impact";
    public const string SecurityMasterCorporateActionCases = "/api/security-master/corporate-actions/cases";
    public const string SecurityMasterCorporateActionCase = "/api/security-master/corporate-actions/cases/{caseId:guid}";
    public const string SecurityMasterCorporateActionCaseEvidence = "/api/security-master/corporate-actions/cases/{caseId:guid}/evidence";
    public const string SecurityMasterCorporateActionCaseLotPlanProposal = "/api/security-master/corporate-actions/cases/{caseId:guid}/lot-plan-proposal";
    public const string SecurityMasterCorporateActionsCalendar = "/api/security-master/corporate-actions/calendar";
    public const string SecurityMasterCorporateActionCaseDeadlines = "/api/security-master/corporate-actions/cases/{caseId:guid}/deadlines";
    public const string SecurityMasterCorporateActionDeadlineImportPreview = "/api/security-master/corporate-actions/cases/{caseId:guid}/deadlines/import-preview";
    public const string SecurityMasterCorporateActionDeadlineImport = "/api/security-master/corporate-actions/cases/{caseId:guid}/deadlines/import";
    public const string SecurityMasterCorporateActionCaseConflicts = "/api/security-master/corporate-actions/cases/{caseId:guid}/conflicts";
    public const string SecurityMasterCorporateActionCaseConflict = "/api/security-master/corporate-actions/cases/{caseId:guid}/conflicts/{conflictId:guid}";
    public const string SecurityMasterCorporateActionCaseConflictResolution = "/api/security-master/corporate-actions/cases/{caseId:guid}/conflicts/{conflictId:guid}/resolution";
    public const string SecurityMasterCorporateActionCaseOptions = "/api/security-master/corporate-actions/cases/{caseId:guid}/options";
    public const string SecurityMasterCorporateActionCaseTransition = "/api/security-master/corporate-actions/cases/{caseId:guid}/transition";
    public const string SecurityMasterCorporateActionCaseAccountingProjection = "/api/security-master/corporate-actions/cases/{caseId:guid}/accounting-projection";
    public const string SecurityMasterCorporateActionCaseAccountingApproval = "/api/security-master/corporate-actions/cases/{caseId:guid}/accounting-approval";
    public const string SecurityMasterCorporateActionCaseAccountingPosting = "/api/security-master/corporate-actions/cases/{caseId:guid}/accounting-posting";
    public const string SecurityMasterCoverageDraft = "/api/security-master/coverage/draft/{symbol}";
    public const string SecurityMasterOperatorOverrides = "/api/security-master/{securityId:guid}/operator-overrides";
    public const string SecurityMasterFieldProvenance = "/api/security-master/{securityId:guid}/field-provenance";
    public const string SecurityMasterOperatorOverrideDecision = "/api/security-master/{securityId:guid}/operator-overrides/decision";
    public const string SecurityMasterConflicts = "/api/security-master/conflicts";
    public const string SecurityMasterConflictResolve = "/api/security-master/conflicts/{conflictId:guid}/resolve";
    public const string SecurityMasterHeldAmendments = "/api/security-master/held-amendments";
    public const string SecurityMasterMerge = "/api/security-master/{securityId:guid}/merge";
    public const string SecurityMasterTermsAsOf = "/api/security-master/{securityId:guid}/terms-as-of";
    public const string SecurityMasterCashFlowShadowCompare = "/api/security-master/cash-flows/shadow-compare";
    public const string SecurityMasterFactorObservations = "/api/security-master/{securityId:guid}/factor-observations";
    public const string SecurityMasterFactorRecovery = "/api/security-master/{securityId:guid}/factor-observations/recovery";
    public const string SecurityMasterFactorRecoverCase = "/api/security-master/{securityId:guid}/factor-observations/recovery/{observationId:guid}";
    public const string SecurityMasterExceptionCases = "/api/security-master/exception-cases";
    public const string SecurityMasterChangeBacklog = "/api/security-master/exception-cases/change-backlog";
    public const string SecurityMasterRestatementReview = "/api/security-master/exception-cases/{caseId:guid}/review";
    public const string SecurityMasterExceptionCasesSync = "/api/security-master/exception-cases/sync";
    public const string SecurityMasterExceptionCaseAssign = "/api/security-master/exception-cases/{caseId:guid}/assign";
    public const string EntityMasterEntities = "/api/entity-master/entities";
    public const string EntityMasterEntity = "/api/entity-master/entities/{entityId:guid}";
    public const string EntityMasterEntityParent = "/api/entity-master/entities/{entityId:guid}/parent";
    public const string EntityMasterSecurityIssuer = "/api/entity-master/securities/{securityId:guid}/issuer";
    public const string SecurityMasterHeldAmendmentDiscard = "/api/security-master/held-amendments/{heldAmendmentId:guid}/discard";

    // Passport Workbench governed-write surface (see docs/engineering/blueprints/security-master-passport-workbench.md).
    public const string SecurityMasterWorkbenchField = "/api/security-master/{securityId:guid}/workbench/field";
    public const string SecurityMasterWorkbenchHistoricalIdentifierWindow = "/api/security-master/{securityId:guid}/workbench/historical-identifier-window";
    public const string SecurityMasterWorkbenchCreate = "/api/security-master/workbench/create";
    public const string SecurityMasterWorkbenchIdentifierChange = "/api/security-master/{securityId:guid}/workbench/identifier-change";
    public const string SecurityMasterWorkbenchLifecycle = "/api/security-master/{securityId:guid}/workbench/lifecycle";
    public const string SecurityMasterWorkbenchResolveConflict = "/api/security-master/{securityId:guid}/workbench/resolve-conflict";
    public const string SecurityMasterWorkbenchSubmit = "/api/security-master/{securityId:guid}/workbench/submit";
    public const string SecurityMasterWorkbenchApprove = "/api/security-master/{securityId:guid}/workbench/approve";
    public const string SecurityMasterWorkbenchDiscard = "/api/security-master/{securityId:guid}/workbench/discard";
    public const string SecurityMasterWorkbenchPublish = "/api/security-master/{securityId:guid}/workbench/publish";
    public const string SecurityMasterRevisionImpactPreview = "/api/security-master/{securityId:guid}/revisions/{revisionId:guid}/impact-preview";
    public const string SecurityMasterWorkbenchCorrectionWindow = "/api/security-master/{securityId:guid}/workbench/revisions/{revisionId:guid}/correction-window";
    public const string SecurityMasterWorkbenchPendingRevisions = "/api/security-master/workbench/revisions";
    public const string SecurityMasterImport = "/api/security-master/import";
    public const string SecurityMasterImportPlan = "/api/security-master/import/plan";
    public const string SecurityMasterImportBatches = "/api/security-master/import/batches";
    public const string SecurityMasterExchangePackage = "/api/security-master/exchange/package";
    public const string SecurityMasterExchangeReconcile = "/api/security-master/exchange/reconcile";
    public const string SecurityMasterIngestStatus = "/api/security-master/ingest/status";
    public const string SecurityMasterEdgarIngest = "/api/security-master/ingest/edgar";

    // Pricing hierarchy & golden copy
    public const string SecurityMasterPricingHierarchy = "/api/security-master/{securityId:guid}/pricing-hierarchy";
    public const string SecurityMasterPriceGoldenCopy = "/api/security-master/{securityId:guid}/price-golden-copy";
    public const string SecurityMasterRetainedPriceObservations = "/api/security-master/{securityId:guid}/price-golden-copy/observations";
    public const string SecurityMasterRateObservations = "/api/security-master/rates/observations";
    public const string ReferenceRateSources = "/api/reference-rates/sources";
    public const string ReferenceFxFixings = "/api/reference-rates/fx/fixings";
    public const string ReferenceFxResolve = "/api/reference-rates/fx/resolve";
    public const string SecurityMasterRateIngest = "/api/security-master/rates/ingest";
    public const string SecurityMasterObservedBondFixings = "/api/security-master/{securityId:guid}/observed-bond-fixings";
    public const string SecurityMasterPriceComparison = "/api/security-master/{securityId:guid}/price-comparison";
    public const string SecurityMasterRecordRawPrice = "/api/security-master/{securityId:guid}/raw-price";

    // Structured cash flow source assignments
    public const string SecurityMasterCashFlowSource = "/api/security-master/{securityId:guid}/cashflow-source";
    public const string SecurityMasterCashFlowProjections = "/api/security-master/{securityId:guid}/cashflow-projections";
    public const string SecurityMasterCashFlowProjectionPreview = "/api/security-master/{securityId:guid}/cashflow-projections/preview";
    // Financial arrangement builder: hypothetical, template-bounded contracts calculated by the shared engine (never persisted or posted)
    public const string FinancialArrangementTemplates = "/api/financial-arrangements/templates";
    public const string FinancialArrangementPreview = "/api/financial-arrangements/preview";
    public const string FinancialArrangementComparison = "/api/financial-arrangements/compare";
    public const string FinancialArrangementAmendmentPreview = "/api/financial-arrangements/amendments/preview";
    public const string FinancialArrangementEvidenceExport = "/api/financial-arrangements/evidence/export";
    public const string FinancialArrangementEvidenceReplay = "/api/financial-arrangements/evidence/replay";
    public const string FinancialArrangementPeriodComparison = "/api/financial-arrangements/compare/periods";
    public const string FinancialArrangementObligationLadder = "/api/financial-arrangements/obligation-ladder";
    public const string FinancialArrangementStudyExport = "/api/financial-arrangements/study/export";
    public const string FinancialArrangementStudyReplay = "/api/financial-arrangements/study/replay";
    public const string FinancialArrangementValuationExport = "/api/financial-arrangements/value/export";
    public const string FinancialArrangementValuationReplay = "/api/financial-arrangements/value/replay";
    public const string FinancialArrangementInterim = "/api/financial-arrangements/interim";
    public const string FinancialArrangementCoverage = "/api/financial-arrangements/coverage";
    public const string FinancialArrangementCallScenarios = "/api/financial-arrangements/call-scenarios";
    public const string FinancialArrangementFixingRequirements = "/api/financial-arrangements/fixing-requirements";
    public const string FinancialArrangementPrepaymentScenario = "/api/financial-arrangements/prepayment-scenario";
    public const string FinancialArrangementBreakEven = "/api/financial-arrangements/break-even";
    public const string FinancialArrangementPutScenarios = "/api/financial-arrangements/put-scenarios";
    public const string FinancialArrangementRateShifts = "/api/financial-arrangements/rate-shifts";
    public const string FinancialArrangementRevisionHistory = "/api/financial-arrangements/revisions/history";
    public const string FinancialArrangementValuation = "/api/financial-arrangements/valuation";
    public const string FinancialArrangementRisk = "/api/financial-arrangements/risk";
    public const string FinancialArrangementAccounting = "/api/financial-arrangements/accounting-preview";
    public const string SecurityMasterCashFlowProjectionRuns = "/api/security-master/{subjectId:guid}/cashflow-projections/runs";
    public const string SecurityMasterCashFlowProjectionRun = "/api/security-master/{subjectId:guid}/cashflow-projections/runs/{runId:guid}";
    public const string SecurityMasterCashFlowProjectionRunCompare = "/api/security-master/{subjectId:guid}/cashflow-projections/runs/{runId:guid}/compare/{otherRunId:guid}";
    public const string SecurityMasterExerciseNotices = "/api/security-master/{securityId:guid}/exercise-notices";
    public const string SecurityMasterExerciseNoticeDecision = "/api/security-master/{securityId:guid}/exercise-notices/{noticeId:guid}/decision";

    // Market curves and valuation (G4)
    public const string SecurityMasterCurves = "/api/security-master/curves";
    public const string SecurityMasterCurve = "/api/security-master/curves/{curveId:guid}";
    public const string SecurityMasterCurveVersions = "/api/security-master/curves/{curveId:guid}/versions";
    public const string SecurityMasterCurveVersion = "/api/security-master/curves/{curveId:guid}/versions/{version:long}";
    public const string SecurityMasterValuation = "/api/security-master/{securityId:guid}/valuation";

    // Data vendor entitlements
    public const string DataVendorEntitlements = "/api/security-master/data-entitlements";
    public const string DataVendorEntitlementsExpiring = "/api/security-master/data-entitlements/expiring";
    public const string DataVendorEntitlementById = "/api/security-master/data-entitlements/{entitlementId:guid}";

    // Data quality reports
    public const string SecurityMasterQualityReportRun = "/api/security-master/quality-report/run";
    public const string SecurityMasterQualityReportLatest = "/api/security-master/quality-report/latest";

    // Contract dates that need attention in the next 1-180 days (read-only)
    public const string SecurityMasterContractNotices = "/api/security-master/contract-notices";

    // Structured-credit reclassification report (ADR-022, report first)
    public const string SecurityMasterStructuredCreditReclassificationReport = "/api/security-master/structured-credit-reclassification/report";

    // Classification drift report (taxonomy revisions; report only, retained events are append-only)
    public const string SecurityMasterClassificationDriftReport = "/api/security-master/classification-drift/report";

    // CustomAsset profile promotion report (ADR-022, report first; promotion is an envelope amendment)
    public const string SecurityMasterProfilePromotionReport = "/api/security-master/profile-promotion/{profileId}/report";

    // Exception aging / SLA
    public const string SecurityMasterExceptionsAging = "/api/security-master/exceptions/aging";
    public const string ReferenceDataEdgarFiler = "/api/reference-data/edgar/filers/{cik}";
    public const string ReferenceDataEdgarFacts = "/api/reference-data/edgar/facts/{cik}";
    public const string ReferenceDataEdgarSecurityData = "/api/reference-data/edgar/security-data/{cik}";
    public const string ReferenceDataBondDiscovery = "/api/reference-data/bonds/discovery";
    public const string ReferenceDataBondReference = "/api/reference-data/bonds/{securityId:guid}";
    public const string ReferenceDataBondLifecycle = "/api/reference-data/bonds/{securityId:guid}/lifecycle";
    public const string ReferenceDataBondAccrualConvention = "/api/reference-data/bonds/{securityId:guid}/accrual-convention";
    public const string ReferenceDataBondIssuerLadder = "/api/reference-data/bonds/issuer-ladder";
    public const string ReferenceDataBondMaturityLadder = "/api/reference-data/bonds/maturity-ladder";
    public const string ReferenceDataBondAnalytics = "/api/reference-data/bonds/{securityId:guid}/analytics";
    public const string ReferenceDataBondWorkflow = "/api/reference-data/bonds/{securityId:guid}/workflow";
    public const string ReferenceDataBondScreen = "/api/reference-data/bonds/screen";
    public const string ReferenceDataBondOpportunityScreen = "/api/reference-data/bonds/opportunities/screen";
    public const string ReferenceDataBondOpportunityStudies = "/api/reference-data/bonds/opportunities/studies";
    public const string ReferenceDataBondOpportunityStudy = "/api/reference-data/bonds/opportunities/studies/{studyId:guid}";
    public const string ReferenceDataBondOpportunityStudyRecheck = "/api/reference-data/bonds/opportunities/studies/{studyId:guid}/recheck";
    public const string ReferenceDataBondOpportunityStudyMonitor = "/api/reference-data/bonds/opportunities/studies/{studyId:guid}/monitor";
    public const string ReferenceDataBondOpportunityStudyMonitorReview = "/api/reference-data/bonds/opportunities/studies/{studyId:guid}/monitor/review";
    public const string ReferenceDataBondMarketObservations = "/api/reference-data/bonds/market-observations";
    public const string ReferenceDataBondMarketObservationsCsv = "/api/reference-data/bonds/market-observations/csv";
    public const string ReferenceDataBondConnectionReadiness = "/api/reference-data/bonds/connection-readiness";
    public const string ReferenceDataBondComparisonPreview = "/api/reference-data/bonds/comparisons/preview";
    public const string ReferenceDataBondIdentifierDiscovery = "/api/reference-data/bonds/identifier-discovery";
    public const string ReferenceDataBondFredImport = "/api/reference-data/bonds/fred-observations/import";
    public const string ReferenceDataBondProviderResponse = "/api/reference-data/bonds/provider-responses/{contentSha256}";
    public const string ReferenceDataBondExerciseNotices = "/api/reference-data/bonds/{securityId:guid}/exercise-notices";
    public const string ReferenceDataBondSettlementConsideration = "/api/reference-data/bonds/settlement-consideration";
    public const string ReferenceDataBondIssuerLadderPage = "/api/reference-data/bonds/issuer-ladder/page";
    public const string ReferenceDataBondMaturityLadderPage = "/api/reference-data/bonds/maturity-ladder/page";
    public const string ReferenceDataBondMigrationPreview = "/api/reference-data/bonds/migration-preview";
    public const string ReferenceDataBondMigrationSubmit = "/api/reference-data/bonds/migration-submit";
    public const string ReferenceDataBondCutoverReadiness = "/api/reference-data/bonds/cutover-readiness";
    public const string ReferenceDataBondCutover = "/api/reference-data/bonds/cutover";
    public const string ReferenceDataBondMigrationBatchPreview = "/api/reference-data/bonds/migration-preview/batch";
    public const string WorkstationAssetOperations = "/api/workstation/assets/{securityId:guid}/operations";
    public const string WorkstationAssetMarketValuation = "/api/workstation/assets/{securityId:guid}/market-valuation";
    public const string WorkstationAssetMarketValuationsRetained = "/api/workstation/assets/{securityId:guid}/market-valuation/retained";
    public const string WorkstationAssetMarketValuationRetained = "/api/workstation/assets/{securityId:guid}/market-valuation/retained/{calculationId}";
    public const string ReferenceDataOptionContract = "/api/reference-data/options/contracts/{contractSymbol}";
    public const string ReferenceDataOptionSeries = "/api/reference-data/options/series/{optionChainId}";
    public const string ReferenceDataOptionUnderlyingLinkage = "/api/reference-data/options/contracts/{contractSymbol}/underlying-linkage";
    public const string ReferenceDataOptionExpiryLadder = "/api/reference-data/options/expiry-ladder";
    public const string ReferenceDataOptionChainImport = "/api/reference-data/options/chains/import";
    public const string ReferenceDataOptionChainSnapshot = "/api/reference-data/options/chains/snapshot";

    public const string ReferenceDataEquityReference = "/api/reference-data/equities/{securityId:guid}";
    public const string ReferenceDataEquityByExchange = "/api/reference-data/equities/by-exchange";
    public const string ReferenceDataEquityByIssuer = "/api/reference-data/equities/by-issuer";

    public const string ReferenceDataFutureReference = "/api/reference-data/futures/{securityId:guid}";
    public const string ReferenceDataFuturesByRoot = "/api/reference-data/futures/by-root";
    public const string ReferenceDataFutureExpiryLadder = "/api/reference-data/futures/expiry-ladder";
    public const string ReferenceDataFutureFrontMonth = "/api/reference-data/futures/front-month";

    public const string ReferenceDataFxSpotReference = "/api/reference-data/fxspot/{securityId:guid}";
    public const string ReferenceDataFxSpotByPairCode = "/api/reference-data/fxspot/pairs/{pairCode}";
    public const string ReferenceDataFxSpotByCurrency = "/api/reference-data/fxspot/by-currency";

    public const string ReferenceDataSwapReference = "/api/reference-data/swaps/{securityId:guid}";
    public const string ReferenceDataSwapsByType = "/api/reference-data/swaps/by-type";
    public const string ReferenceDataSwapsMaturingBefore = "/api/reference-data/swaps/maturing-before";

    public const string ReferenceDataCommodityReference = "/api/reference-data/commodities/{securityId:guid}";
    public const string ReferenceDataCommoditiesByType = "/api/reference-data/commodities/by-type";
    public const string ReferenceDataCommoditiesByExchange = "/api/reference-data/commodities/by-exchange";

    public const string ReferenceDataCryptoReference = "/api/reference-data/crypto/{securityId:guid}";
    public const string ReferenceDataCryptoByNetwork = "/api/reference-data/crypto/by-network";
    public const string ReferenceDataCryptoByBaseCurrency = "/api/reference-data/crypto/by-base-currency";

    public const string ReferenceDataDepositReference = "/api/reference-data/deposits/{securityId:guid}";
    public const string ReferenceDataDepositsByInstitution = "/api/reference-data/deposits/by-institution";
    public const string ReferenceDataDepositsMaturingBefore = "/api/reference-data/deposits/maturing-before";

    public const string ReferenceDataMoneyMarketFundReference = "/api/reference-data/money-market-funds/{securityId:guid}";
    public const string ReferenceDataMoneyMarketFundsByFamily = "/api/reference-data/money-market-funds/by-family";
    public const string ReferenceDataMoneyMarketFundsBySweepEligibility = "/api/reference-data/money-market-funds/by-sweep-eligibility";

    public const string ReferenceDataCertificateOfDepositReference = "/api/reference-data/certificates-of-deposit/{securityId:guid}";
    public const string ReferenceDataCertificatesOfDepositByIssuer = "/api/reference-data/certificates-of-deposit/by-issuer";
    public const string ReferenceDataCertificatesOfDepositMaturingBefore = "/api/reference-data/certificates-of-deposit/maturing-before";

    // Messaging endpoints
    public const string MessagingConfig = "/api/messaging/config";
    public const string MessagingStatus = "/api/messaging/status";
    public const string MessagingStats = "/api/messaging/stats";
    public const string MessagingActivity = "/api/messaging/activity";
    public const string MessagingConsumers = "/api/messaging/consumers";
    public const string MessagingEndpoints = "/api/messaging/endpoints";
    public const string MessagingTest = "/api/messaging/test";
    public const string MessagingPublishing = "/api/messaging/publishing";
    public const string MessagingQueuePurge = "/api/messaging/queues/{queueName}/purge";
    public const string MessagingErrors = "/api/messaging/errors";
    public const string MessagingErrorRetry = "/api/messaging/errors/{messageId}/retry";

    // Time series alignment endpoints
    public const string AlignmentCreate = "/api/alignment/create";
    public const string AlignmentPreview = "/api/alignment/preview";

    // Sampling endpoints
    public const string SamplingCreate = "/api/sampling/create";
    public const string SamplingEstimate = "/api/sampling/estimate";
    public const string SamplingSaved = "/api/sampling/saved";
    public const string SamplingById = "/api/sampling/{sampleId}";

    // Live data endpoints
    public const string DataTrades = "/api/data/trades/{symbol}";
    public const string DataQuotes = "/api/data/quotes/{symbol}";
    public const string DataQuotesSnapshot = "/api/data/quotes-snapshot";
    public const string DataOrderbook = "/api/data/orderbook/{symbol}";
    public const string DataL3Orderbook = "/api/data/l3-orderbook/{symbol}";
    public const string DataBbo = "/api/data/bbo/{symbol}";
    public const string DataOrderflow = "/api/data/orderflow/{symbol}";
    public const string DataHealth = "/api/data/health";

    // Subscription endpoints
    public const string SubscriptionsActive = "/api/subscriptions/active";
    public const string SubscriptionsSubscribe = "/api/subscriptions/subscribe";
    public const string SubscriptionsUnsubscribe = "/api/subscriptions/unsubscribe/{symbol}";

    // Replay endpoints
    public const string ReplayFiles = "/api/replay/files";
    public const string ReplayStart = "/api/replay/start";
    public const string ReplayPause = "/api/replay/{sessionId}/pause";
    public const string ReplayResume = "/api/replay/{sessionId}/resume";
    public const string ReplayStop = "/api/replay/{sessionId}/stop";
    public const string ReplaySeek = "/api/replay/{sessionId}/seek";
    public const string ReplaySpeed = "/api/replay/{sessionId}/speed";
    public const string ReplayStatus = "/api/replay/{sessionId}/status";
    public const string ReplayPreview = "/api/replay/preview";
    public const string ReplayStats = "/api/replay/stats";

    // Export endpoints
    public const string ExportAnalysis = "/api/export/analysis";
    public const string ExportPreview = "/api/export/preview";
    public const string ExportFormats = "/api/export/formats";
    public const string ExportUsageRights = "/api/export/usage-rights";
    public const string ExportQualityReport = "/api/export/quality-report";
    public const string ExportOrderflow = "/api/export/orderflow";
    public const string ExportIntegrity = "/api/export/integrity";
    public const string ExportStrategyPackage = "/api/export/strategy-package";
    public const string ExportResearchPackage = "/api/export/research-package";

    // Lean integration endpoints
    public const string LeanStatus = "/api/lean/status";
    public const string LeanConfig = "/api/lean/config";
    public const string LeanVerify = "/api/lean/verify";
    public const string LeanAlgorithms = "/api/lean/algorithms";
    public const string LeanSync = "/api/lean/sync";
    public const string LeanSyncStatus = "/api/lean/sync/status";
    public const string LeanBacktestStart = "/api/lean/backtest/start";
    public const string LeanBacktestStatus = "/api/lean/backtest/{backtestId}/status";
    public const string LeanBacktestResults = "/api/lean/backtest/{backtestId}/results";
    public const string LeanBacktestStop = "/api/lean/backtest/{backtestId}/stop";
    public const string LeanBacktestHistory = "/api/lean/backtest/history";
    public const string LeanBacktestDelete = "/api/lean/backtest/{backtestId}/delete";
    public const string LeanAutoExportStatus = "/api/lean/auto-export";
    public const string LeanAutoExportConfigure = "/api/lean/auto-export/configure";
    public const string LeanResultsIngest = "/api/lean/results/ingest";
    public const string LeanSymbolMap = "/api/lean/symbol-map";

    // Options / Derivatives endpoints
    public const string OptionsChains = "/api/options/chains/{underlyingSymbol}";
    public const string OptionsExpirations = "/api/options/expirations/{underlyingSymbol}";
    public const string OptionsScreen = "/api/options/screen";
    public const string OptionAssessments = "/api/options/assessments/accounts/{accountId:guid}";
    public const string OptionAssessmentPreview = "/api/options/assessments/accounts/{accountId:guid}/preview";
    public const string OptionAssessmentAccept = "/api/options/assessments/accounts/{accountId:guid}/accept";
    public const string OptionAssessmentSource = "/api/options/assessments/accounts/{accountId:guid}/{assessmentId}/source";
    public const string PrivateCapitalRecords = "/api/private-capital/records";
    public const string PrivateCapitalRecordChoices = "/api/private-capital/choices";
    public const string PrivateCapitalRecordCommitments = "/api/private-capital/commitments";
    public const string PrivateCapitalRecordImportPreview = "/api/private-capital/preview";
    public const string PrivateCapitalRecordImportAccept = "/api/private-capital/accept";
    public const string PrivateCapitalRecordImportInspection = "/api/private-capital/imports/{batchId:guid}";
    public const string OptionsStrikes = "/api/options/strikes/{underlyingSymbol}/{expiration}";
    public const string OptionsQuote = "/api/options/quote";
    public const string OptionsQuotesByUnderlying = "/api/options/quotes/{underlyingSymbol}";
    public const string OptionsTrades = "/api/options/trades";
    public const string OptionsGreeks = "/api/options/greeks";
    public const string OptionsOpenInterest = "/api/options/open-interest";
    public const string OptionsSummary = "/api/options/summary";
    public const string OptionsTrackedUnderlyings = "/api/options/underlyings";
    public const string OptionsRefresh = "/api/options/refresh";

    // Index endpoints
    public const string IndicesConstituents = "/api/indices/{indexName}/constituents";

    // Canonicalization parity endpoints (Phase 2)
    public const string CanonicalizationStatus = "/api/canonicalization/status";
    public const string CanonicalizationParity = "/api/canonicalization/parity";
    public const string CanonicalizationParityByProvider = "/api/canonicalization/parity/{provider}";
    public const string CanonicalizationConfig = "/api/canonicalization/config";

    // Authentication endpoints
    public const string AuthLoginPage = "/login";
    public const string AuthApiLogin = "/api/auth/login";
    public const string AuthApiLogout = "/api/auth/logout";
    public const string AuthApiMe = "/api/auth/me";
    public const string AuthApiRoles = "/api/auth/roles";
    public const string AuthApiRoleProfiles = "/api/auth/role-profiles";
    public const string AuthApiAccounts = "/api/auth/accounts";
    public const string AuthApiAccountByUsername = "/api/auth/accounts/{username}";
    public const string AuthApiAccountPasswordReset = "/api/auth/accounts/{username}/password-reset";
    public const string AuthApiAccountDisable = "/api/auth/accounts/{username}/disable";
    public const string AuthApiSessionsRevoke = "/api/auth/sessions/revoke";
    public const string AuthApiAudit = "/api/auth/audit";
    public const string AuthApiAccessAssignments = "/api/auth/access-assignments";
    public const string AuthApiAccessAssignmentRevoke = "/api/auth/access-assignments/{assignmentId}/revoke";

    // Execution / Paper Trading Cockpit endpoints
    public const string ExecutionAccount = "/api/execution/account";
    public const string ExecutionPositions = "/api/execution/positions";
    public const string ExecutionBlotterPositions = "/api/execution/positions/blotter";
    public const string ExecutionOrders = "/api/execution/orders";
    public const string ExecutionOrderById = "/api/execution/orders/{orderId}";
    public const string ExecutionOrderSubmit = "/api/execution/orders/submit";
    /// <summary>A smaller size of a blocked ticket that passes the checks, if one is found. Reserves and sends nothing.</summary>
    public const string ExecutionOrderPreviewSize = "/api/execution/orders/preview/size";
    public const string ExecutionOrderCancel = "/api/execution/orders/{orderId}/cancel";
    // Mapped on the execution group but absent from this catalogue until now, so a
    // route-constant search for the kill switch's cancel-all found nothing and every
    // client following the house pattern had nothing to reference.
    public const string ExecutionOrdersCancelAll = "/api/execution/orders/cancel-all";
    public const string ExecutionPositionActionClose = "/api/execution/positions/actions/close";
    public const string ExecutionPositionActionUpsize = "/api/execution/positions/actions/upsize";
    public const string ExecutionPortfolio = "/api/execution/portfolio";
    public const string ExecutionHealth = "/api/execution/health";
    public const string ExecutionCapabilities = "/api/execution/capabilities";
    public const string ExecutionOrderTerms = "/api/execution/order-terms";
    public const string ExecutionAudit = "/api/execution/audit";
    /// <summary>Adds the operator's reason to a kill switch or position close they already took. Changes nothing else.</summary>
    public const string ExecutionActionReasons = "/api/execution/audit/action-reasons";

    /// <summary>What a broker said, by phone or on its portal, about an order whose outcome is unknown. Resolves nothing.</summary>
    public const string ExecutionBrokerNotes = "/api/execution/recovery/broker-notes";
    public const string ExecutionControls = "/api/execution/controls";
    public const string ExecutionControlsCircuitBreaker = "/api/execution/controls/circuit-breaker";
    public const string ExecutionControlsDefaultPositionLimit = "/api/execution/controls/position-limits/default";
    public const string ExecutionControlsSymbolPositionLimit = "/api/execution/controls/position-limits/{symbol}";
    public const string ExecutionControlsManualOverrides = "/api/execution/controls/manual-overrides";
    public const string ExecutionControlsManualOverrideClear = "/api/execution/controls/manual-overrides/{overrideId}/clear";
    public static readonly string ExecutionManualOverrides = ExecutionControlsManualOverrides;
    public static readonly string ExecutionManualOverrideClear = ExecutionControlsManualOverrideClear;
    public const string ExecutionSessions = "/api/execution/sessions";
    public const string ExecutionSessionById = "/api/execution/sessions/{sessionId}";
    public const string ExecutionSessionCreate = "/api/execution/sessions/create";
    public const string ExecutionSessionClose = "/api/execution/sessions/{sessionId}/close";
    public const string ExecutionSessionReplay = "/api/execution/sessions/{sessionId}/replay";
    public const string ExecutionSessionReconciliation = "/api/execution/sessions/{sessionId}/reconciliation";
    public const string ExecutionSessionTca = "/api/execution/sessions/{sessionId}/tca";

    // Multi-account execution endpoints
    public const string ExecutionAccounts = "/api/execution/accounts";
    public const string ExecutionAccountById = "/api/execution/accounts/{accountId}";
    public const string ExecutionAccountPositions = "/api/execution/accounts/{accountId}/positions";
    public const string ExecutionAccountReconciliationReports = "/api/execution/accounts/{accountId}/reconciliation-reports";
    public const string ExecutionPortfolioAggregate = "/api/execution/portfolio/aggregate";

    // Cross-strategy portfolio workstation endpoints
    public const string PortfolioAggregate = "/api/portfolio/aggregate";
    public const string PortfolioExposure = "/api/portfolio/exposure";
    public const string PortfolioSymbolExposure = "/api/portfolio/symbols/{symbol}/exposure";
    public const string PortfolioLossStudy = "/api/portfolio/loss-study";
    public const string PortfolioScenario = "/api/portfolio/scenario";
    public const string PortfolioScenarioChoices = "/api/portfolio/scenario/choices";
    public const string PortfolioScenarioRecords = "/api/portfolio/scenario/records";
    public const string PortfolioScenarioRecordById = "/api/portfolio/scenario/records/{recordId}";
    public const string PortfolioScenarioRecordSince = "/api/portfolio/scenario/records/{recordId}/since";
    public const string PortfolioPeriodReplay = "/api/portfolio/period-replay";
    public const string PortfolioReplayRecords = "/api/portfolio/period-replay/records";
    public const string PortfolioReplayRecordById = "/api/portfolio/period-replay/records/{recordId}";
    public const string PortfolioReplayRecordSince = "/api/portfolio/period-replay/records/{recordId}/since";
    public const string PortfolioWatchConditions = "/api/portfolio/watch-conditions";
    public const string PortfolioWatchConditionById = "/api/portfolio/watch-conditions/{conditionId}";
    public const string PortfolioWatchConditionRestore = "/api/portfolio/watch-conditions/{conditionId}/restore";
    public const string PortfolioWatchConditionArchive = "/api/portfolio/watch-conditions/{conditionId}/archive";
    public const string PortfolioWatchConditionPreview = "/api/portfolio/watch-conditions/preview";
    public const string PortfolioWatchConditionEvaluate = "/api/portfolio/watch-conditions/evaluate";

    // Whole tradable quantities for target weights within available cash (calculation only)
    public const string PortfolioWholeUnitAllocationPreview = "/api/portfolio/whole-unit-allocation/preview";

    // User-defined analytical classifications (sleeves, themes) and the exposure they group
    public const string PortfolioClassifications = "/api/portfolio/classifications";
    public const string PortfolioClassificationById = "/api/portfolio/classifications/{schemeId}";
    public const string PortfolioClassificationRestore = "/api/portfolio/classifications/{schemeId}/restore";
    public const string PortfolioClassificationArchive = "/api/portfolio/classifications/{schemeId}/archive";
    public const string PortfolioClassificationPreview = "/api/portfolio/classifications/{schemeId}/preview";
    public const string PortfolioClassifiedExposure = "/api/portfolio/classifications/{schemeId}/exposure";

    // File-based holdings migration: profiles and stages are retained evidence, acceptance runs the governed account import
    public const string PortfolioHoldingsMigrationProfile = "/api/portfolio/holdings-migrations/profiles/{profileId}";
    public const string PortfolioHoldingsMigrationStages = "/api/portfolio/holdings-migrations/stages";
    public const string PortfolioHoldingsMigrationStage = "/api/portfolio/holdings-migrations/stages/{stageId}";
    public const string PortfolioHoldingsMigrationStageRejectionsCsv = "/api/portfolio/holdings-migrations/stages/{stageId}/rejections.csv";
    public const string PortfolioHoldingsMigrationStageHoldingsCsv = "/api/portfolio/holdings-migrations/stages/{stageId}/holdings.csv";
    public const string PortfolioHoldingsMigrationStageHoldingsXlsx = "/api/portfolio/holdings-migrations/stages/{stageId}/holdings.xlsx";
    public const string PortfolioHoldingsMigrationStageAccept = "/api/portfolio/holdings-migrations/stages/{stageId}/accept";
    public const string PortfolioHoldingsMigrationReconciliations = "/api/portfolio/holdings-migrations/reconciliations";
    public const string PortfolioHoldingsMigrationRunHoldingsCsv = "/api/portfolio/holdings-migrations/runs/{runId}/holdings.csv";
    public const string PortfolioHoldingsMigrationRunHoldingsXlsx = "/api/portfolio/holdings-migrations/runs/{runId}/holdings.xlsx";
    public const string PortfolioImportRunById = "/api/portfolio/import-runs/{runId}";

    // File-based account-activity exchange: stages and the activity register are evidence; nothing here posts to a ledger
    public const string PortfolioActivityExchangeProfiles = "/api/portfolio/activity-exchange/profiles";
    public const string PortfolioActivityExchangeProfile = "/api/portfolio/activity-exchange/profiles/{profileId}";
    public const string PortfolioActivityExchangeStages = "/api/portfolio/activity-exchange/stages";
    public const string PortfolioActivityExchangeStage = "/api/portfolio/activity-exchange/stages/{stageId}";
    public const string PortfolioActivityExchangeStageRetention = "/api/portfolio/activity-exchange/stages/{stageId}/retention";
    public const string PortfolioActivityExchangeStageRetain = "/api/portfolio/activity-exchange/stages/{stageId}/retain";
    public const string PortfolioActivityExchangeStageRejectionsCsv = "/api/portfolio/activity-exchange/stages/{stageId}/rejections.csv";
    public const string PortfolioActivityExchangeStageActivityCsv = "/api/portfolio/activity-exchange/stages/{stageId}/activity.csv";
    public const string PortfolioActivityExchangeStageActivityXlsx = "/api/portfolio/activity-exchange/stages/{stageId}/activity.xlsx";
    public const string PortfolioActivityExchangeStageRowJournalPreview = "/api/portfolio/activity-exchange/stages/{stageId}/rows/{rowNumber}/journal-preview";
    public const string PortfolioActivityExchangeRegisterCsv = "/api/portfolio/activity-exchange/registers/activity.csv";
    public const string PortfolioActivityExchangeRegisterXlsx = "/api/portfolio/activity-exchange/registers/activity.xlsx";
    public const string PortfolioActivityExchangeRollForwards = "/api/portfolio/activity-exchange/roll-forwards";

    // Retained activity as journal drafts: preview is read-only; accept creates workbench drafts and never approves or posts
    public const string PortfolioActivityExchangeJournalsPreview = "/api/portfolio/activity-exchange/journals/preview";
    public const string PortfolioActivityExchangeJournalsAccept = "/api/portfolio/activity-exchange/journals/accept";

    // File-based open-lot exchange: stages are evidence; tie-out, comparison and export are read-only
    public const string PortfolioLotExchangeProfiles = "/api/portfolio/lot-exchange/profiles";
    public const string PortfolioLotExchangeProfile = "/api/portfolio/lot-exchange/profiles/{profileId}";
    public const string PortfolioLotExchangeStages = "/api/portfolio/lot-exchange/stages";
    public const string PortfolioLotExchangeStage = "/api/portfolio/lot-exchange/stages/{stageId}";
    public const string PortfolioLotExchangeStageRejectionsCsv = "/api/portfolio/lot-exchange/stages/{stageId}/rejections.csv";
    public const string PortfolioLotExchangeStageLotsCsv = "/api/portfolio/lot-exchange/stages/{stageId}/lots.csv";
    public const string PortfolioLotExchangeStageLotsXlsx = "/api/portfolio/lot-exchange/stages/{stageId}/lots.xlsx";
    public const string PortfolioLotExchangeTieOuts = "/api/portfolio/lot-exchange/tie-outs";
    public const string PortfolioLotExchangeComparisons = "/api/portfolio/lot-exchange/comparisons";

    // Promotion workflow endpoints (Backtest → Paper → Live)
    public const string PromotionEvaluate = "/api/promotion/evaluate/{runId}";
    public const string PromotionApprove = "/api/promotion/approve";
    public const string PromotionApprovalReadiness = "/api/promotion/readiness";
    public const string PromotionReject = "/api/promotion/reject";
    public const string PromotionHistory = "/api/promotion/history";
    public const string PromotionLiveAuthorizationRevoke = "/api/promotion/live-authorizations/{id}/revoke";
    public const string PromotionWalkForwardReports = "/api/promotion/runs/{runId}/walk-forward-reports";
    public const string PromotionWalkForwardEvidence = "/api/promotion/runs/{runId}/walk-forward-evidence";

    // Workstation root and compatibility workspace endpoints
    public const string WorkstationSession = "/api/workstation/session";
    public const string WorkstationProviderVerificationHistory = "/api/workstation/provider-verification-history/{connectionId}";
    public const string WorkstationAccountBalanceHistory = "/api/workstation/accounts/{accountId}/balance-history";
    public const string WorkstationStream = "/api/workstation/stream";
    public const string WorkstationResearch = "/api/workstation/research";
    public const string WorkstationStrategy = "/api/workstation/strategy";
    public const string WorkstationStrategyRunById = "/api/workstation/strategy/runs/{runId}";
    public const string WorkstationResearchBriefing = "/api/workstation/research/briefing";
    public const string WorkstationStrategyBriefing = "/api/workstation/strategy/briefing";
    public const string WorkstationTrading = "/api/workstation/trading";
    public const string WorkstationDataOperations = "/api/workstation/data-operations";
    public const string WorkstationData = "/api/workstation/data";
    public const string WorkstationDataQuery = "/api/workstation/data/query";
    public const string WorkstationDataReplacementCost = "/api/workstation/data/replacement-cost";
    public const string WorkstationDataUploadTemplates = "/api/workstation/data/uploads/templates";
    public const string WorkstationDataUploadPreview = "/api/workstation/data/uploads/preview";
    public const string WorkstationDataUploadWorkbook = "/api/workstation/data/uploads/templates/workbook";
    public const string WorkstationDataUploadWorkbookPreview = "/api/workstation/data/uploads/workbook/preview";
    public const string WorkstationBankStatementImport = "/api/workstation/data/uploads/bank-statements/import";
    public const string WorkstationBankStatementPublications = "/api/workstation/data/uploads/bank-statements/{accountId:guid}/publications";
    public const string WorkstationBankStatementRetry = "/api/workstation/data/uploads/bank-statements/{accountId:guid}/publications/{runId:guid}/retry";
    public const string WorkstationProviderIntegrationTemplates = "/api/workstation/provider-integrations/templates";
    public const string WorkstationProviderIntegrationTemplateById = "/api/workstation/provider-integrations/templates/{manifestId}";
    public const string WorkstationProviderIntegrationOpenApiImport = "/api/workstation/provider-integrations/import/openapi";
    public const string WorkstationProviderIntegrationSetupSave = "/api/workstation/provider-integrations/setup";
    public const string WorkstationProviderIntegrationManifestReadiness = "/api/workstation/provider-integrations/manifests/{manifestId}/readiness";
    public const string WorkstationProviderIntegrationManualCsvDryRun = "/api/workstation/provider-integrations/dry-runs/manual-csv";
    public const string WorkstationProviderIntegrationRestDryRun = "/api/workstation/provider-integrations/dry-runs/rest";
    public const string WorkstationProviderIntegrationActivate = "/api/workstation/provider-integrations/activate";
    public const string WorkstationProviderIntegrationConnectionMonitor = "/api/workstation/provider-integrations/connections/{connectionId}/monitor";
    public const string WorkstationProviderIntegrationConnectionSyncRuns = "/api/workstation/provider-integrations/connections/{connectionId}/sync-runs";
    public const string WorkstationProviderIntegrationConnectionSyncPlan = "/api/workstation/provider-integrations/connections/{connectionId}/sync-plan";
    public const string WorkstationProviderIntegrationConnectionRunDueSync = "/api/workstation/provider-integrations/connections/{connectionId}/sync/run-due";
    public const string WorkstationProviderIntegrationSchemaDriftCheck = "/api/workstation/provider-integrations/schema-drift/check";
    public const string WorkstationProviderIntegrationStagingReview = "/api/workstation/provider-integrations/connections/{connectionId}/staging";
    public const string WorkstationProviderIntegrationIdentityResolution = "/api/workstation/provider-integrations/connections/{connectionId}/identity-resolution";
    public const string WorkstationProviderIntegrationPromotionReadiness = "/api/workstation/provider-integrations/connections/{connectionId}/promotion-readiness";
    public const string WorkstationProviderIntegrationReconciliationHandoffHistory = "/api/workstation/provider-integrations/connections/{connectionId}/reconciliation-handoffs";
    public const string WorkstationProviderIntegrationReconciliationHandoff = "/api/workstation/provider-integrations/reconciliation/handoff";
    public const string WorkstationProviderIntegrationQuarantineReview = "/api/workstation/provider-integrations/connections/{connectionId}/quarantine";
    public const string WorkstationProviderIntegrationQuarantineResolve = "/api/workstation/provider-integrations/quarantine/resolve";
    public const string WorkstationProviderIntegrationQuarantineReplay = "/api/workstation/provider-integrations/quarantine/replay";
    public const string WorkstationProviderIntegrationActorFlags = "/api/workstation/provider-integrations/actor-flags";
    public const string WorkstationProviderIntegrationActorFlagsScan = "/api/workstation/provider-integrations/actor-flags/scan";
    public const string WorkstationGovernance = "/api/workstation/governance";
    public const string WorkstationAccounting = "/api/workstation/accounting";
    public const string WorkstationBookReceiptQueue = "/api/workstation/accounting/receipt-queue";
    /// <summary>Read-only financial obligation agenda across loans, bond income, dividends, settlements and intercompany deadlines.</summary>
    public const string WorkstationObligationAgenda = "/api/workstation/obligation-agenda";
    public const string WorkstationBookReceiptRuns = "/api/workstation/accounting/receipt-queue/runs";
    public const string WorkstationBookReceiptRun = "/api/workstation/accounting/receipt-queue/runs/{runId}";
    public const string WorkstationReporting = "/api/workstation/reporting";
    public const string WorkstationReportingStructuredExport = "/api/workstation/reporting/structured-exports/{exportId}";
    public const string WorkstationPortfolio = "/api/workstation/portfolio";
    public const string WorkstationPortfolioSummary = "/api/workstation/portfolio/summary";
    public const string WorkstationPortfolioMultiAssetCoverage = "/api/workstation/portfolio/multi-asset-coverage";
    public const string WorkstationExtensibilityCatalog = "/api/workstation/extensibility/catalog";
    public const string WorkstationExtensibilityTenantTemplates = "/api/workstation/extensibility/tenant-templates";
    public const string WorkstationExtensibilityTenantTemplateById = "/api/workstation/extensibility/tenant-templates/{tenantTemplateId}";
    public const string WorkstationExtensibilityTenantTemplateActivate = "/api/workstation/extensibility/tenant-templates/{tenantTemplateId}/activate";
    public const string WorkstationExtensibilityTenantTemplateActivations = "/api/workstation/extensibility/tenant-templates/{tenantTemplateId}/activations";
    public const string WorkstationExtensibilityTenantTemplateReadiness = "/api/workstation/extensibility/tenant-templates/{tenantTemplateId}/readiness";

    // Strategy run comparison and diff endpoints
    public const string WorkstationWorkflowSummary = "/api/workstation/workflow-summary";
    public const string WorkstationWorkflowLibrary = "/api/workstation/workflows";
    public const string WorkstationRecordSearch = "/api/workstation/search/records";
    public const string WorkstationWorkflowPresets = "/api/workstation/workflows/presets";
    public const string WorkstationWorkflowPresetById = "/api/workstation/workflows/presets/{presetId}";
    public const string WorkstationWorkflowPresetPin = "/api/workstation/workflows/presets/{presetId}/pin";
    public const string WorkstationWorkflowPresetUsed = "/api/workstation/workflows/presets/{presetId}/used";
    public const string WorkstationCollateralIngest = "/api/workstation/collateral/ingest";
    public const string WorkstationCollateralExposure = "/api/workstation/collateral/exposure";
    // Setup Assistant: host-evaluated capability readiness and personal setup progress
    public const string SetupAssistant = "/api/workstation/setup-assistant";
    public const string SetupAssistantProgress = "/api/workstation/setup-assistant/progress";
    public const string SetupAssistantPageReadiness = "/api/workstation/setup-assistant/page-readiness";
    public const string SetupAssistantRecheck = "/api/workstation/setup-assistant/recheck";
    public const string SetupAssistantUpgradeReadiness = "/api/workstation/setup-assistant/upgrade-readiness";
    public const string SetupAssistantDataRootPreview = "/api/workstation/setup-assistant/data-root/preview";
    public const string SetupAssistantDataRoot = "/api/workstation/setup-assistant/data-root";
    public const string SetupAssistantGeneratedPrices = "/api/workstation/setup-assistant/generated-prices";
    public const string WorkstationFeatureCapabilities = "/api/workstation/settings/feature-capabilities";
    public const string WorkstationFeatureCapabilityByKey = "/api/workstation/settings/feature-capabilities/{capabilityKey}";
    public const string WorkstationFinancialRecordExplorer = "/api/workstation/financial-record-explorers/{explorerId}";
    public const string WorkstationFinancialRecordExplorerRecord = "/api/workstation/financial-record-explorers/{explorerId}/records/{recordId}";
    public const string WorkstationFinancialRecordExplorerSavedViews = "/api/workstation/financial-record-explorers/{explorerId}/saved-views";
    public const string WorkstationTableViews = "/api/workstation/tables/{tableId}/views";
    public const string WorkstationTableExport = "/api/workstation/tables/{tableId}/export";
    public const string WorkstationTradingReadiness = "/api/workstation/trading/readiness";

    public const string WorkstationDecisionStudy = "/api/workstation/trading/decision-study";
    public const string WorkstationDecisionStudyConfirm = "/api/workstation/trading/decision-study/confirm";
    public const string WorkstationTradingBrokerageRecovery = "/api/workstation/trading/brokerage-recovery";
    public const string WorkstationOperatorInbox = "/api/workstation/operator/inbox";

    /// <summary>Open orders, provider health and open breaks, counted once for every screen (A3).</summary>
    public const string WorkstationCrossScreenCounts = "/api/workstation/cross-screen-counts";

    /// <summary>The fixed label, population and comparison basis of every headline figure (UX Phase A).</summary>
    public const string WorkstationKpiDefinitions = "/api/workstation/kpi-definitions";

    /// <summary>The signed-in operator's default operating scope (C1).</summary>
    public const string WorkstationOperatorScopePreference = "/api/workstation/operator/scope-preference";

    /// <summary>The signed-in operator's saved worklists over the operator inbox, with the built-in starters.</summary>
    public const string WorkstationOperatorWorklists = "/api/workstation/operator/worklists";

    /// <summary>One of the signed-in operator's saved worklists (revise with PUT, delete with DELETE).</summary>
    public const string WorkstationOperatorWorklistById = "/api/workstation/operator/worklists/{worklistId}";

    /// <summary>A saved or built-in worklist applied to the caller's permission-filtered inbox.</summary>
    public const string WorkstationOperatorWorklistItems = "/api/workstation/operator/worklists/{worklistId}/items";

    /// <summary>Unsaved worklist criteria applied to the caller's inbox; nothing is saved.</summary>
    public const string WorkstationOperatorWorklistPreview = "/api/workstation/operator/worklists/preview";

    /// <summary>One order's retained life from intent to booking, with an explicit unknown broker outcome. Reads only.</summary>
    public const string ExecutionJournalOrderTimeline = "/api/execution/journal/orders/{orderId}/timeline";

    /// <summary>The signed-in operator's investigations (list with GET, start with POST). Personal working state only.</summary>
    public const string WorkstationInvestigations = "/api/workstation/operator/investigations";

    /// <summary>One investigation (read with GET, revise question or notes with PUT, close with DELETE).</summary>
    public const string WorkstationInvestigationById = "/api/workstation/operator/investigations/{investigationId}";

    /// <summary>Pages of one investigation (add with POST; remove with DELETE and a route query value).</summary>
    public const string WorkstationInvestigationPages = "/api/workstation/operator/investigations/{investigationId}/pages";

    /// <summary>Figures of one investigation (add with POST by source address; remove with DELETE and a figureId query value).</summary>
    public const string WorkstationInvestigationFigures = "/api/workstation/operator/investigations/{investigationId}/figures";

    /// <summary>Whether the records behind an investigation's pages and figures changed since each was added. Reads only.</summary>
    public const string WorkstationInvestigationFreshness = "/api/workstation/operator/investigations/{investigationId}/freshness";

    /// <summary>The signed-in operator's presentation preferences (theme, density, time zone, descriptions, shortcuts).</summary>
    public const string WorkstationOperatorPreferences = "/api/workstation/operator/preferences";

    /// <summary>Which installation this host is: stable identity, declared environment classification, version.</summary>
    public const string WorkstationHostIdentity = "/api/workstation/host-identity";

    /// <summary>The signed-in operator's personal workspace items changed after a watermark (<c>?since=</c>).</summary>
    public const string WorkstationOperatorWorkspace = "/api/workstation/operator/workspace";

    /// <summary>Revision-checked, idempotent change to one personal workspace item.</summary>
    public const string WorkstationOperatorWorkspaceItem = "/api/workstation/operator/workspace/items/{itemId}";

    /// <summary>
    /// The entities, funds and fund accounts the calling operator may scope to (P4): read-only, open
    /// to any authenticated workstation operator, filtered to the caller's own scoped grants.
    /// </summary>
    public const string WorkstationScopeOptions = "/api/workstation/scope-options";

    /// <summary>The signed-in operator's last visit to a workstation surface, for "since last visit" markers (C3).</summary>
    public const string WorkstationOperatorSurfaceVisit = "/api/workstation/operator/visits/{surface}";
    public const string WorkstationOperatorBooksBrief = "/api/workstation/operator/books-brief"; // Breaks and corrections since a visit the caller holds
    public const string WorkstationEvidenceSubjects = "/api/workstation/evidence/subjects";
    public const string WorkstationEvidenceSubjectPacket = "/api/workstation/evidence/subjects/{subjectKind}/{subjectId}/packet";
    public const string WorkstationAmountPassport = "/api/workstation/evidence/subjects/{subjectKind}/{subjectId}/amount-passport";
    public const string WorkstationEvidenceSubjectGraph = "/api/workstation/evidence/subjects/{subjectKind}/{subjectId}/graph";
    public const string WorkstationEvidenceSubjectValidate = "/api/workstation/evidence/subjects/{subjectKind}/{subjectId}/validate";
    public const string WorkstationEvidenceSubjectExportManifest = "/api/workstation/evidence/subjects/{subjectKind}/{subjectId}/export-manifest";
    public const string WorkstationEvidenceTemplates = "/api/workstation/evidence/templates";
    public const string WorkstationEvidenceVaultSearch = "/api/workstation/evidence/vault/search";
    public const string WorkstationEvidenceVaultIntake = "/api/workstation/evidence/vault/intake";
    public const string WorkstationEvidenceVaultRequestLists = "/api/workstation/evidence/vault/request-lists";
    public const string WorkstationEvidenceVaultDocuments = "/api/workstation/evidence/vault/documents";
    public const string WorkstationEvidenceVaultDocumentReview = "/api/workstation/evidence/vault/{vaultId}/documents/{documentId}/review";
    public const string OperationsContinuity = "/api/workstation/operations/continuity";
    public const string OperationsContinuityById = "/api/workstation/operations/continuity/{workflowId:guid}";
    public const string OperationsContinuityCloseReadiness = "/api/workstation/operations/continuity/{workflowId:guid}/close-readiness";
    public const string OperationsContinuityTimeline = "/api/workstation/operations/continuity/{workflowId:guid}/timeline";
    public const string OperationsContinuityBreaks = "/api/workstation/operations/continuity/{workflowId:guid}/breaks";
    public const string OperationsContinuityLedgerPreview = "/api/workstation/operations/continuity/{workflowId:guid}/ledger-preview";
    public const string OperationsContinuityChecklist = "/api/workstation/operations/continuity/{workflowId:guid}/checklist";
    public const string OperationsContinuityChecklistAcknowledge = "/api/workstation/operations/continuity/{workflowId:guid}/checklist/{taskId}/acknowledge";
    public const string OperationsContinuityCloseCalendar = "/api/workstation/operations/continuity/close-calendar";
    public const string FinancialOperationsCommandCenter = "/api/workstation/operations/financial-operations-command-center";
    public const string OperationsPrivateCapitalCloseCockpit = "/api/workstation/operations/private-capital-close-cockpit";
    public const string OperationsContinuityBrokerImport = "/api/workstation/operations/continuity/{workflowId:guid}/broker/import";
    public const string OperationsContinuityBrokerNormalize = "/api/workstation/operations/continuity/{workflowId:guid}/broker/normalize";
    public const string OperationsContinuityPostureRefresh = "/api/workstation/operations/continuity/{workflowId:guid}/posture/refresh";
    public const string OperationsContinuitySecurityMasterResolve = "/api/workstation/operations/continuity/{workflowId:guid}/security-master/resolve";
    public const string OperationsContinuitySecurityMasterOverrideApprove = "/api/workstation/operations/continuity/{workflowId:guid}/security-master/overrides/{overrideId}/approve";
    public const string OperationsContinuitySecurityMasterFieldEditApprove = "/api/workstation/operations/continuity/{workflowId:guid}/security-master/field-edits/{revisionId}/approve";
    public const string OperationsContinuityLedgerDraft = "/api/workstation/operations/continuity/{workflowId:guid}/ledger/draft";
    public const string OperationsContinuityLedgerValidate = "/api/workstation/operations/continuity/{workflowId:guid}/ledger/validate";
    public const string OperationsContinuityLedgerPost = "/api/workstation/operations/continuity/{workflowId:guid}/ledger/post";
    public const string OperationsContinuityReconciliationRun = "/api/workstation/operations/continuity/{workflowId:guid}/reconciliation/run";
    public const string OperationsContinuityReconciliationBreakAssign = "/api/workstation/operations/continuity/{workflowId:guid}/reconciliation/breaks/{breakId}/assign";
    public const string OperationsContinuityReconciliationBreakResolve = "/api/workstation/operations/continuity/{workflowId:guid}/reconciliation/breaks/{breakId}/resolve";
    public const string OperationsContinuityApprovalPolicyMatrix = "/api/workstation/operations/continuity/approval-policy-matrix";
    public const string OperationsContinuityApprovalPolicyRules = "/api/workstation/operations/continuity/approval-policy-rules";
    public const string OperationsContinuityCloseCalendarItems = "/api/workstation/operations/continuity/close-calendar-items";
    public const string OperationsContinuityApprovalSubmit = "/api/workstation/operations/continuity/{workflowId:guid}/approval/submit";
    public const string OperationsContinuityApprovalCollaboration = "/api/workstation/operations/continuity/{workflowId:guid}/approval/collaboration";
    public const string OperationsContinuityApprovalComments = "/api/workstation/operations/continuity/{workflowId:guid}/approval/comments";
    public const string OperationsContinuityApprovalReviewer = "/api/workstation/operations/continuity/{workflowId:guid}/approval/reviewer";
    public const string OperationsContinuityApprovalApprove = "/api/workstation/operations/continuity/{workflowId:guid}/approval/approve";
    public const string OperationsContinuityApprovalReject = "/api/workstation/operations/continuity/{workflowId:guid}/approval/reject";
    public const string OperationsContinuityClose = "/api/workstation/operations/continuity/{workflowId:guid}/close";
    public const string OperationsContinuityReopen = "/api/workstation/operations/continuity/{workflowId:guid}/reopen";
    public const string RunsCompare = "/api/workstation/runs/compare";
    public const string RunsDiff = "/api/workstation/runs/diff";
    public const string RunsPortfolioStudy = "/api/workstation/runs/portfolio-study";
    public const string RunsPortfolioDrillIn = "/api/workstation/runs/{runId}/portfolio-drill-in";
    public const string RunsEquityCurve = "/api/workstation/runs/{runId}/equity-curve";
    public const string RunsFills = "/api/workstation/runs/{runId}/fills";
    public const string RunsAttribution = "/api/workstation/runs/{runId}/attribution";
    public const string RunsAttributionPeriodComparison = "/api/workstation/runs/{runId}/attribution/period-comparison";
    public const string RunHistory = "/api/workstation/runs/history";
    public const string RunsTimeline = "/api/workstation/runs/timeline";
    public const string RunsLineageTimeline = "/api/workstation/runs/lineage-timeline";
    public const string RunsSweeps = "/api/workstation/runs/sweeps";
    public const string ReconciliationRuns = "/api/workstation/reconciliation/runs";
    public const string ReconciliationRunById = "/api/workstation/reconciliation/runs/{reconciliationRunId}";
    public const string ReconciliationStatementRuns = "/api/workstation/reconciliation/statement-runs";
    public const string ReconciliationStatementRunById = "/api/workstation/reconciliation/statement-runs/{runId}";
    public const string ReconciliationStatementRunValidation = "/api/workstation/reconciliation/statement-runs/{runId}/validation";
    public const string ReconciliationStatementRunBrokerCash = "/api/workstation/reconciliation/statement-runs/{runId}/broker-cash";
    public const string ReconciliationStatementRunBrokerCashInvestigate = "/api/workstation/reconciliation/statement-runs/{runId}/broker-cash/investigate";
    public const string ReconciliationStatementRunBrokerCashCases = "/api/workstation/reconciliation/statement-runs/{runId}/broker-cash/cases";
    public const string ReconciliationStatementRunHoldings = "/api/workstation/reconciliation/statement-runs/{runId}/holdings";
    public const string ReconciliationStatementRunBreaks = "/api/workstation/reconciliation/statement-runs/{runId}/breaks";
    public const string ReconciliationStatementRunManualMatch = "/api/workstation/reconciliation/statement-runs/{runId}/manual-match";
    public const string ReconciliationStatementRunReconcile = "/api/workstation/reconciliation/statement-runs/{runId}/reconcile";
    public const string ReconciliationStatementExceptions = "/api/workstation/reconciliation/statement-exceptions";
    public const string ReconciliationStatementBreaks = "/api/workstation/reconciliation/statement-breaks";
    public const string ReconciliationStatementConnectors = "/api/workstation/reconciliation/statement-connectors";
    public const string ReconciliationStatementMappingProfiles = "/api/workstation/reconciliation/statement-mapping-profiles";
    public const string ReconciliationStatementMappingProfileById = "/api/workstation/reconciliation/statement-mapping-profiles/{profileId}";
    public const string ReconciliationStatementImportAccounts = "/api/workstation/reconciliation/statement-imports/accounts";
    public const string ReconciliationStatementInbox = "/api/workstation/reconciliation/statement-imports/inbox/{accountId:guid}";
    public const string ReconciliationStatementImportPreview = "/api/workstation/reconciliation/statement-imports/preview";
    public const string ReconciliationStatementImportCommit = "/api/workstation/reconciliation/statement-imports/commit";
    public const string ReconciliationStatementImportLineage = "/api/workstation/reconciliation/statement-imports/lineage";
    public const string ReconciliationStatementTransactionHistory = "/api/workstation/reconciliation/statement-imports/transaction-history";
    public const string ReconciliationStatementImportReviewRows = "/api/workstation/reconciliation/statement-imports/reviews/{reviewId}/rows";
    public const string ReconciliationStatementImportReviewOutcomes = "/api/workstation/reconciliation/statement-imports/reviews/{reviewId}/outcomes";
    public const string ReconciliationStatementReconciliationReport = "/api/workstation/reconciliation/statement-reconciliation-report";
    public const string ReconciliationStatementReconciliationReportById = "/api/workstation/reconciliation/statement-reconciliation-report/{workflowId}";
    public const string ReconciliationStatementReconciliationReportResume = "/api/workstation/reconciliation/statement-reconciliation-report/{workflowId}/resume";
    public const string ReconciliationStatementReconciliationReportArtifact = "/api/workstation/reconciliation/statement-reconciliation-report/{workflowId}/artifacts/{artifactId}";
    public const string ReconciliationStatementFetchPreview = "/api/workstation/reconciliation/statement-imports/fetch-preview";
    public const string ReconciliationSourceCoverage = "/api/workstation/reconciliation/source-coverage";
    public const string ReconciliationSourceCoverageExpectations = "/api/workstation/reconciliation/source-coverage/expectations";
    public const string ReconciliationSourceCoverageAccept = "/api/workstation/reconciliation/source-coverage/accept";
    public const string ReconciliationSourceCoverageBackfill = "/api/workstation/reconciliation/source-coverage/backfill";
    public const string ReconciliationFinancialBatches = "/api/workstation/reconciliation/financial-batches";
    public const string ReconciliationFinancialSegments = "/api/workstation/reconciliation/financial-batches/segments";
    public const string ReconciliationStatementFetchRelease = "/api/workstation/reconciliation/statement-fetch-schedules/release";
    public const string ReconciliationStatementFetchSchedules = "/api/workstation/reconciliation/statement-fetch-schedules";
    public const string ReconciliationStatementFetchScheduleById = "/api/workstation/reconciliation/statement-fetch-schedules/{scheduleId}";
    public const string ReconciliationStatementFetchScheduleRun = "/api/workstation/reconciliation/statement-fetch-schedules/{scheduleId}/run";
    public const string ReconciliationToleranceProfiles = "/api/reconciliation/tolerance-profiles";
    public const string ReconciliationToleranceProfileById = "/api/reconciliation/tolerance-profiles/{profileId}";
    public const string ReconciliationToleranceProfileVersion = "/api/reconciliation/tolerance-profiles/{profileId}/versions/{version:int}";
    public const string ReconciliationToleranceProfilePreview = "/api/reconciliation/tolerance-profiles/{profileId}/preview";
    public const string ReconciliationToleranceProfileApprove = "/api/reconciliation/tolerance-profiles/{profileId}/pending/approve";
    public const string ReconciliationToleranceProfileWithdraw = "/api/reconciliation/tolerance-profiles/{profileId}/pending/withdraw";
    public const string ReconciliationMarginControl = "/api/workstation/reconciliation/margin-control";
    public const string ReconciliationMarginCertifications = "/api/workstation/reconciliation/margin-control/certifications";
    public const string ReconciliationFinancingCosts = "/api/workstation/reconciliation/financing-costs";
    public const string ReconciliationMarginStressRuns = "/api/workstation/reconciliation/margin-control/stress-runs";
    public const string ReconciliationMarginStressCompare = "/api/workstation/reconciliation/margin-control/stress-runs/compare";
    public const string ReconciliationMarginStressRunById = "/api/workstation/reconciliation/margin-control/stress-runs/{runId}";
    public const string ReconciliationMarginStressRunVerify = "/api/workstation/reconciliation/margin-control/stress-runs/{runId}/verify";
    public const string ReconciliationCashTransfers = "/api/workstation/reconciliation/cash-transfers";
    public const string ReconciliationCashTransferCases = "/api/workstation/reconciliation/cash-transfers/cases";
    public const string ReconciliationOpenCases = "/api/workstation/reconciliation/cases";
    public const string DirectLendingPortfolioSummary = "/api/loans/portfolio";
    public const string DirectLendingFacilityPreview = "/api/loans/{loanId:guid}/facility/preview";
    public const string DirectLendingProjectionPreview = "/api/loans/{loanId:guid}/projections/preview";
    /// <summary>Loan servicing lifecycle. Commands need <c>ManageDirectLending</c>; reads need the view permission.</summary>
    public const string DirectLendingLoans = "/api/loans";
    public const string DirectLendingLoanById = "/api/loans/{loanId:guid}";
    public const string DirectLendingActivate = "/api/loans/{loanId:guid}/activate";
    public const string DirectLendingServicingState = "/api/loans/{loanId:guid}/servicing-state";
    public const string DirectLendingDrawdowns = "/api/loans/{loanId:guid}/drawdowns";
    public const string DirectLendingDailyAccruals = "/api/loans/{loanId:guid}/accruals/daily";
    public const string DirectLendingPayments = "/api/loans/{loanId:guid}/payments";
    /// <summary>Shows how a payment would be allocated, through the payment command's own decision. Records nothing.</summary>
    public const string DirectLendingPaymentPreview = "/api/loans/{loanId:guid}/payments/preview";
    public const string DirectLendingFees = "/api/loans/{loanId:guid}/fees";
    public const string DirectLendingWriteOffs = "/api/loans/{loanId:guid}/writeoffs";
    public const string DirectLendingStatusTransitions = "/api/loans/{loanId:guid}/status-transitions";
    public const string DirectLendingRestructures = "/api/loans/{loanId:guid}/restructures";
    public const string DirectLendingPik = "/api/loans/{loanId:guid}/pik";
    public const string DirectLendingCollateral = "/api/loans/{loanId:guid}/collateral";
    public const string DirectLendingCollateralValue = "/api/loans/{loanId:guid}/collateral/value";
    public const string DirectLendingCollateralRemove = "/api/loans/{loanId:guid}/collateral/remove";
    public const string DirectLendingUnappliedCashApply = "/api/loans/{loanId:guid}/unapplied-cash/apply";
    public const string DirectLendingUnappliedCashRefund = "/api/loans/{loanId:guid}/unapplied-cash/refund";
    public const string DirectLendingCashTransactions = "/api/loans/{loanId:guid}/cash-transactions";
    public const string DirectLendingPaymentAllocations = "/api/loans/{loanId:guid}/payment-allocations";
    public const string DirectLendingJournals = "/api/loans/{loanId:guid}/journals";
    public const string DirectLendingJournalPost = "/api/journals/{journalEntryId:guid}/post";
    public const string DirectLendingProjections = "/api/loans/{loanId:guid}/projections";
    public const string DirectLendingReconcile = "/api/loans/{loanId:guid}/reconcile";
    public const string DirectLendingReconciliationRuns = "/api/loans/{loanId:guid}/reconciliation-runs";
    public const string DirectLendingReconciliationResults = "/api/reconciliation/{runId:guid}/results";
    public const string DirectLendingReconciliationExceptions = "/api/reconciliation/exceptions";
    public const string DirectLendingReconciliationExceptionResolve = "/api/reconciliation/exceptions/{exceptionId:guid}/resolve";
    /// <summary>Read-only view of a loan's projected obligations beside the retained receipts attributed to them.</summary>
    public const string DirectLendingObligations = "/api/loans/{loanId:guid}/obligations";
    /// <summary>Read-only debt-service agenda: every loan's obligations on one dated list, from the same per-loan views.</summary>
    public const string DirectLendingObligationAgenda = "/api/loans/obligations/agenda";
    /// <summary>Read-only list of loans whose currency, maturity, asset class or spread disagrees with the linked security.</summary>
    public const string DirectLendingSecurityDrift = "/api/loans/security-drift";
    public const string DirectLendingContractualRuns = "/api/loans/{subjectId:guid}/projections/contractual-runs";
    public const string DirectLendingContractualRun = "/api/loans/{subjectId:guid}/projections/contractual-runs/{runId:guid}";
    public const string DirectLendingContractualRunCompare = "/api/loans/{subjectId:guid}/projections/contractual-runs/{runId:guid}/compare/{otherRunId:guid}";
    public const string DirectLendingPublishedIndexFixings = "/api/loans/index-fixings/published";
    public const string DirectLendingRecordPublishedIndexFixings = "/api/loans/index-fixings/published/record";
    public const string DirectLendingServicerStatementPreview = "/api/loans/servicer-statements/preview";
    public const string DirectLendingServicerStatementImport = "/api/loans/servicer-statements/import";
    public const string DirectLendingServicerStatementById = "/api/loans/servicer-statements/{batchId}";
    public const string DirectLendingServicerStatementRows = "/api/loans/servicer-statements/{batchId}/rows";
    public const string DirectLendingServicerStatementApply = "/api/loans/servicer-statements/{batchId}/apply";
    public const string ReconciliationQueueStatus = "/api/workstation/reconciliation/queue-status";
    public const string RunsReconciliation = "/api/workstation/runs/{runId}/reconciliation";
    public const string RunsReconciliationHistory = "/api/workstation/runs/{runId}/reconciliation/history";
    public const string RunsLedger = "/api/workstation/runs/{runId}/ledger";
    /// <summary>
    /// Canonical strategy run continuity drill-in route shared by workstation surfaces.
    /// </summary>
    public const string RunsContinuity = "/api/workstation/runs/{runId}/continuity";
    public const string RunsReviewPacket = "/api/workstation/runs/{runId}/review-packet";
    public const string RunsTheses = "/api/workstation/runs/{runId}/theses";
    public const string InvestmentTheses = "/api/workstation/theses";
    public const string InvestmentThesisById = "/api/workstation/theses/{thesisId}";
    public const string InvestmentThesisRevisions = "/api/workstation/theses/{thesisId}/revisions";
    public const string InvestmentThesisCandidates = "/api/workstation/theses/{thesisId}/candidates";
    public const string InvestmentThesisCandidateWithdrawals = "/api/workstation/theses/{thesisId}/candidate-withdrawals";
    public const string InvestmentThesisConclusions = "/api/workstation/theses/{thesisId}/conclusions";
    public const string InvestmentThesisRetirements = "/api/workstation/theses/{thesisId}/retirements";
    /// <summary>The deployment drafts that concern a run. Read-only.</summary>
    public const string RunsDeploymentDrafts = "/api/workstation/runs/{runId}/deployment-drafts";
    public const string DeploymentDrafts = "/api/workstation/deployment-drafts";
    public const string DeploymentDraftById = "/api/workstation/deployment-drafts/{draftId}";
    public const string DeploymentDraftRevisions = "/api/workstation/deployment-drafts/{draftId}/revisions";
    public const string DeploymentDraftWithdrawals = "/api/workstation/deployment-drafts/{draftId}/withdrawals";
    public const string RunsStrategyVersionDiff = "/api/workstation/runs/{runId}/strategy-version-diff";
    public const string RunsResearchComparison = "/api/workstation/runs/{runId}/research-comparison";
    public const string RunsRevisionAssessment = "/api/workstation/runs/{runId}/revision-assessment";
    public const string RunsReviews = "/api/workstation/runs/{runId}/reviews";
    /// <summary>What a paper or live run has done so far, beside its research and its loss tolerance. Read-only.</summary>
    public const string RunsMonitoring = "/api/workstation/runs/{runId}/monitoring";
    public const string RunsAccountingEvidence = "/api/workstation/runs/{runId}/accounting-evidence";
    /// <summary>The paper and live runs that need a reviewer, most pressing first. Read-only.</summary>
    public const string RunReviewQueue = "/api/workstation/run-reviews/queue";
    public const string RunsLedgerTrialBalance = "/api/workstation/runs/{runId}/ledger/trial-balance";
    public const string RunsLedgerExport = "/api/workstation/runs/{runId}/ledger/export";
    public const string RunsLedgerJournal = "/api/workstation/runs/{runId}/ledger/journal";
    public const string RunsLedgerEntries = "/api/workstation/runs/{runId}/ledger/entries";
    public const string RunsLedgerAccounts = "/api/workstation/runs/{runId}/ledger/accounts";
    public const string RunsLedgerTrialBalanceAsOf = "/api/workstation/runs/{runId}/ledger/trial-balance/as-of";
    public const string RunsLedgerRunningBalance = "/api/workstation/runs/{runId}/ledger/running-balance";
    public const string RunsLedgerSymbol = "/api/workstation/runs/{runId}/ledger/symbols/{symbol}";
    public const string RunsLedgerIntegrity = "/api/workstation/runs/{runId}/ledger/integrity";
    public const string LedgerPeriodJournalExport = "/api/ledger/periods/{periodId:guid}/journal-export";
    public const string LedgerBooks = "/api/ledger/books";
    public const string LedgerAutomationGrants = "/api/ledger/automation/grants";
    public const string LedgerAutomationGrant = LedgerAutomationGrants + "/{grantId:guid}";
    public const string LedgerAutomationGrantRevoke = LedgerAutomationGrant + "/revoke";
    public const string LedgerBookRolloutAssessment = "/api/ledger/books/rollout-assessment";
    public const string LedgerBookById = "/api/ledger/books/{ledgerBookId:guid}";
    public const string LedgerBookFxSettlementSets = "/api/ledger/book-fx-settlement-sets";
    public const string LedgerBookFxSettlementSet = "/api/ledger/book-fx-settlement-sets/{setId:guid}";
    public const string LedgerBookFxSettlementCapture = "/api/ledger/book-fx-settlement-sets/{setId:guid}/capture";
    public const string LedgerFiscalYearClosePlan = "/api/ledger/books/{ledgerBookId:guid}/fiscal-years/{fiscalYear:int}/close-plan";
    public const string LedgerAccountOpening = "/api/ledger/books/{ledgerBookId:guid}/account-opening";
    public const string LedgerStatementTrades = "/api/ledger/books/{ledgerBookId:guid}/statement-trades";
    public const string LedgerMonthClose = "/api/ledger/books/{ledgerBookId:guid}/month-close";
    public const string LedgerMonthCloseEvidence = "/api/ledger/books/{ledgerBookId:guid}/periods/{periodId:guid}/month-close/evidence";
    public const string LedgerMonthCloseExpectedStatements = "/api/ledger/books/{ledgerBookId:guid}/month-close/expected-statements";
    public const string LedgerBookOperation = "/api/ledger/books/{ledgerBookId:guid}/operation";
    public const string LedgerYearTaxRecord = "/api/ledger/books/{ledgerBookId:guid}/tax-record/{year:int}";
    public const string LedgerFiscalYearCloseReceipts = "/api/ledger/books/{ledgerBookId:guid}/fiscal-years/{fiscalYear:int}/close-receipts";
    public const string LedgerAccountCashReconciliationRuns = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-reconciliation/runs";
    public const string LedgerAccountCashReconciliationReplay = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-reconciliation/runs/{runId}/replay";
    public const string LedgerAccountCashReconciliationCases = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-reconciliation/cases";
    public const string LedgerAccountCashReconciliationAssignment = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-reconciliation/cases/{caseId}/assignments";
    public const string LedgerAccountClosePriceSets = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/close-price-sets/{valuationDate}";
    public const string LedgerAccountClosePriceSet = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/close-price-sets/{valuationDate}/{snapshotId:guid}";
    public const string LedgerAccountClosePriceSetApproval = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/close-price-sets/{valuationDate}/{snapshotId:guid}/approval";
    public const string LedgerAccountCashForecasts = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-forecasts";
    public const string LedgerAccountReceiptStress = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-forecasts/{snapshotId}/receipt-stress";
    public const string LedgerAccountArrangementOverlay = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-forecasts/{snapshotId}/arrangement-overlay";
    public const string LedgerAccountCashForecastImpact = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-forecasts/{snapshotId}/impact";
    public const string LedgerAccountCashForecast = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-forecasts/{snapshotId}";
    public const string LedgerAccountBondWorkflow = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-workflows/{securityId:guid}";
    public const string LedgerAccountBondIncomePreview = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-income/preview";
    public const string LedgerAccountBondMonitoring = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-monitoring";
    public const string LedgerAccountBondRisk = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-risk";
    public const string LedgerAccountBondRiskSnapshot = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-risk/{runId}";
    public const string LedgerAccountAssetLiability = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/asset-liability";
    public const string LedgerAccountAssetLiabilityRun = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/asset-liability/{runId}";
    public const string LedgerAccountAssetLiabilityComparison = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/asset-liability/{runId}/compare/{otherRunId}";
    public const string LedgerAccountAssetLiabilityAlternatives = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/asset-liability-alternatives";
    public const string LedgerAccountAssetLiabilityAlternativesRun = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/asset-liability-alternatives/{runId}";
    public const string LedgerAccountAssetLiabilityFinancingCheck = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/asset-liability/{runId}/financing-check";
    public const string LedgerAccountAssetLiabilityProfileImport = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/asset-liability-profile-import";
    public const string LedgerAccountAssetLiabilityDedication = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/asset-liability-dedication";
    public const string LedgerAccountAssetLiabilityDedicationRun = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/asset-liability-dedication/{runId}";
    public const string LedgerAccountBondComparisons = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-comparisons";
    public const string LedgerAccountBondComparison = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-comparisons/{runId}";
    public const string LedgerAccountBondHoldingsOverlap = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-holdings/overlap";
    public const string LedgerAccountBondPerformance = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-performance";
    public const string LedgerAccountBondPerformanceTransactions = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-performance/transactions/import";
    public const string LedgerAccountBondHoldingsImport = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-holdings/import";
    public const string LedgerAccountBondAccountingPreview = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-accounting/preview";
    public const string LedgerAccountBondAccountingPrepare = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-accounting/prepare";
    public const string LedgerAccountBondCouponPreview = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-accounting/coupon-preview";
    public const string LedgerAccountBondCouponPrepare = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/bond-accounting/coupon-prepare";
    public const string LedgerAccountOversightProvision = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/oversight/provision";
    public const string LedgerAccountOversightContext = "/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/oversight/context";
    public const string LedgerAggregateJournalEntries = "/api/ledger/aggregates/{aggregateId:guid}/journal-entries";
    public const string LedgerPeriods = "/api/ledger/periods";
    public const string LedgerPeriodClose = "/api/ledger/periods/{periodId:guid}/close";
    public const string LedgerPeriodJournalEntries = "/api/ledger/periods/{periodId:guid}/journal-entries";
    public const string LedgerPeriodAccountRunningBalance = "/api/ledger/periods/{periodId:guid}/accounts/running-balance";
    public const string LedgerJournalEntryTaxResults = "/api/ledger/periods/{periodId:guid}/journal-entries/{journalEntryId:guid}/tax-results";
    public const string LedgerJournalEntryPostingRule = "/api/ledger/periods/{periodId:guid}/journal-entries/{journalEntryId:guid}/posting-rule";
    public const string LedgerPeriodTrialBalance = "/api/ledger/periods/{periodId:guid}/trial-balance";
    public const string LedgerPeriodTrialBalanceReport = "/api/ledger/periods/{periodId:guid}/trial-balance-report";
    public const string LedgerPeriodPnlSummary = "/api/ledger/periods/{periodId:guid}/pnl-summary";
    public const string LedgerAccountingConfiguration = "/api/ledger/accounting-configuration";
    public const string LedgerAccountingConfigurationChart = "/api/ledger/accounting-configuration/chart";
    public const string LedgerAccountingConfigurationTemplates = "/api/ledger/accounting-configuration/templates";
    public const string LedgerAccountingConfigurationPostingRules = "/api/ledger/accounting-configuration/posting-rules";
    public const string LedgerAccountingConfigurationPostingRulePromotionApprovals = "/api/ledger/accounting-configuration/posting-rules/promotion-approvals";
    public const string LedgerAccountingConfigurationPreview = "/api/ledger/accounting-configuration/preview";
    public const string LedgerAccountingConfigurationPostingRuleDryRun = "/api/ledger/accounting-configuration/posting-rules/dry-run";
    public const string LedgerAccountingConfigurationPostingRuleCandidates = "/api/ledger/accounting-configuration/posting-rules/candidates";
    public const string LedgerAccountingConfigurationAssetAccountingCandidates = "/api/ledger/accounting-configuration/posting-rules/candidates/asset-accounting";
    public const string LedgerCanonicalAmortizationPreparation = "/api/ledger/books/{ledgerBookId:guid}/amortization/prepare";
    public const string LedgerCanonicalAmortizationDrafts = "/api/ledger/books/{ledgerBookId:guid}/amortization/drafts";
    public const string LedgerFactorPaydownPreparation = "/api/ledger/books/{ledgerBookId:guid}/factor-paydowns/prepare";
    public const string LedgerFactorPaydownDraftCapabilities = "/api/ledger/books/{ledgerBookId:guid}/factor-paydowns/drafts/{journalEntryId:guid}/capabilities";
    public const string LedgerFactorPaydownDrafts = "/api/ledger/books/{ledgerBookId:guid}/factor-paydowns/draft";
    public const string LedgerAssetAccountingEventProjections = "/api/ledger/accounting-configuration/asset-accounting/events/project";
    public const string LedgerAssetAccountingEventLifecycle = "/api/ledger/accounting-configuration/asset-accounting/events/lifecycle";
    public const string LedgerAccountingConfigurationPostingRuleCandidatePosts = "/api/ledger/accounting-configuration/posting-rules/candidates/post";
    public const string LedgerAccountingConfigurationPostingRuleProjectionSets = "/api/ledger/accounting-configuration/posting-rules/projection-sets";
    public const string LedgerAccountingConfigurationPostingRuleTests = "/api/ledger/accounting-configuration/posting-rules/tests";
    public const string LedgerAccountingConfigurationPostingRuleTestCases = "/api/ledger/accounting-configuration/posting-rules/test-cases";
    public const string LedgerAccountingConfigurationActivate = "/api/ledger/accounting-configuration/activate";
    public const string LedgerAccountingConfigurationAudit = "/api/ledger/accounting-configuration/audit";
    public const string LedgerAccountingConfigurationRevisions = "/api/ledger/accounting-configuration/revisions";
    public const string LedgerAccountingConfigurationRevision = "/api/ledger/accounting-configuration/revisions/{configurationVersion}";
    public const string LedgerAccountingConfigurationImpact = "/api/ledger/accounting-configuration/impact";
    public const string LedgerAccountingPolicies = "/api/ledger/accounting-policies";
    public const string LedgerAccountingPolicyResolution = "/api/ledger/accounting-policies/resolution";
    public const string LedgerAccountingPolicyComparison = "/api/ledger/accounting-policies/comparison";
    public const string LedgerAuditIntegrity = "/api/ledger/audit-integrity";
    public const string LedgerAuditChecks = "/api/ledger/audit-checks";
    public const string LedgerCloseManagementPeriodPlan = "/api/ledger/close-management/period-plan/{workflowId:guid}";
    public const string LedgerCloseManagementPeriodPlanConfiguration = "/api/ledger/close-management/period-plan/configuration";
    public const string LedgerCloseManagementTemplates = "/api/ledger/close-management/templates";
    public const string LedgerCloseManagementTemplate = "/api/ledger/close-management/templates/{templateId:guid}";
    public const string LedgerCloseManagementPreparationPreview = "/api/ledger/close-management/prepare/preview";
    public const string LedgerCloseManagementPreparationCreate = "/api/ledger/close-management/prepare/create";
    public const string LedgerCloseManagementLateAdjustments = "/api/ledger/close-management/late-adjustments";
    public const string LedgerCloseManagementLateAdjustmentReview = "/api/ledger/close-management/late-adjustments/review";
    public const string LedgerPeriodAdjustmentPrepare = "/api/ledger/period-adjustments/prepare";
    public const string LedgerPeriodAdjustmentScheduleMarkReversal = "/api/ledger/period-adjustments/schedule-mark-reversal";
    public const string LedgerCloseManagementTaskSignOffs = "/api/ledger/close-management/task-signoffs";
    public const string LedgerCloseManagementEvidenceReview = "/api/ledger/close-management/evidence-review";
    public const string LedgerCloseManagementPeriodLock = "/api/ledger/close-management/period-lock";
    public const string LedgerCloseManagementPeriodReopen = "/api/ledger/close-management/period-reopen";
    public const string LedgerManualJournalEntryWorkbench = "/api/ledger/journal-entry-workbench";
    public const string LedgerPrivateCapitalActivity = "/api/ledger/private-capital/activity";
    public const string LedgerPrivateCapitalFundEventRecord = "/api/ledger/private-capital/fund-event-record";
    public const string LedgerPrivateCapitalFundEventCommandCenter = "/api/ledger/private-capital/fund-event-command-center";
    public const string LedgerPrivateCapitalCapitalAccountSubledger = "/api/ledger/private-capital/capital-account-subledger";
    public const string LedgerPrivateCapitalReportOutput = "/api/ledger/private-capital/report-output";
    public const string LedgerPrivateCapitalCapitalAccountWorkbench = "/api/ledger/private-capital/capital-account-workbench";
    public const string LedgerPrivateCapitalPostingWorkpaper = "/api/ledger/private-capital/posting-workpaper";
    public const string LedgerPrivateCapitalUnitRegisterPreview = "/api/ledger/private-capital/unit-register/preview";
    // Retained unit registers; every route is scoped to one ledger book by its ledgerBookId query.
    public const string LedgerPrivateCapitalUnitRegisters = "/api/ledger/private-capital/unit-registers";
    public const string LedgerPrivateCapitalUnitRegister = "/api/ledger/private-capital/unit-registers/{shareClassId}";
    public const string LedgerPrivateCapitalUnitRegisterDealingPreview = "/api/ledger/private-capital/unit-registers/{shareClassId}/dealings/preview";
    public const string LedgerPrivateCapitalUnitRegisterDealings = "/api/ledger/private-capital/unit-registers/{shareClassId}/dealings";
    public const string LedgerPrivateCapitalUnitRegisterDistributionPreview = "/api/ledger/private-capital/unit-registers/{shareClassId}/distributions/preview";
    public const string LedgerPrivateCapitalUnitRegisterDistributions = "/api/ledger/private-capital/unit-registers/{shareClassId}/distributions";
    public const string LedgerPrivateCapitalUnitRegisterDecision = "/api/ledger/private-capital/unit-registers/{shareClassId}/activities/{activityId}/decision";
    public const string LedgerPrivateCapitalUnitRegisterWithdrawal = "/api/ledger/private-capital/unit-registers/{shareClassId}/activities/{activityId}/withdrawal";
    public const string LedgerPrivateCapitalUnitRegisterStatementPreview = "/api/ledger/private-capital/unit-registers/{shareClassId}/statements/preview";
    public const string LedgerPrivateCapitalUnitRegisterStatements = "/api/ledger/private-capital/unit-registers/{shareClassId}/statements";
    public const string LedgerPrivateCapitalUnitRegisterStatement = "/api/ledger/private-capital/unit-registers/{shareClassId}/statements/{statementId}";
    public const string LedgerPrivateCapitalUnitRegisterLedgerTieOut = "/api/ledger/private-capital/unit-registers/{shareClassId}/ledger-tie-out";
    public const string LedgerPrivateCapitalUnitRegisterJournalDrafts = "/api/ledger/private-capital/unit-registers/{shareClassId}/activities/{activityId}/journal-drafts";
    public const string LedgerPrivateCapitalUnitRegisterPaymentDrafts = "/api/ledger/private-capital/unit-registers/{shareClassId}/payment-drafts";
    public const string LedgerPrivateCapitalUnitRegisterLiquidity = "/api/ledger/private-capital/unit-register-liquidity";
    public const string LedgerPrivateCapitalUnitRegisterLedgerValuation = "/api/ledger/private-capital/unit-registers/{shareClassId}/ledger-valuation";
    public const string LedgerPrivateCapitalUnitRegisterLedgerCheck = "/api/ledger/private-capital/unit-register-ledger-check";
    public const string LedgerPrivateCapitalNavBridge = "/api/ledger/private-capital/nav-bridge";
    public const string LedgerPrivateCapitalShadowNav = "/api/ledger/private-capital/shadow-nav";
    public const string FundCapitalAllocationPreview = "/api/ledger/fund-capital/allocation/preview";
    public const string FundCapitalDealingStrikePreview = "/api/ledger/fund-capital/dealing/preview";
    public const string FundCapitalSleeveReservationPreview = "/api/fund-structure/sleeves/reservations/preview";
    public const string FundCapitalSleeveRebalancePreview = "/api/fund-structure/sleeves/rebalance/preview";
    public const string FundCapitalDistributionPreview = "/api/ledger/fund-capital/distribution/preview";
    public const string FundCapitalInvestorStatementPreview = "/api/ledger/fund-capital/investor-statement/preview";
    public const string FundCapitalInvestorStatementRestatementPreview = "/api/ledger/fund-capital/investor-statement/restatement/preview";
    public const string FundCapitalLiquidityLadderPreview = "/api/ledger/fund-capital/liquidity-ladder/preview";
    public const string FundCapitalClassReturnPreview = "/api/ledger/fund-capital/class-return/preview";
    public const string LedgerManualJournalEntryDrafts = "/api/ledger/journal-entry-workbench/drafts";
    public const string LedgerManualJournalEntryValidate = "/api/ledger/journal-entry-workbench/validate";
    public const string LedgerManualJournalEntrySubmitApproval = "/api/ledger/journal-entry-workbench/submit-approval";
    public const string LedgerManualJournalEntryEvidence = "/api/ledger/journal-entry-workbench/evidence";
    public const string LedgerManualJournalEntryLifecycleAction = "/api/ledger/journal-entry-workbench/lifecycle-action";
    public const string LedgerJournalFileImportPreview = "/api/ledger/journal-file-import/preview";
    public const string LedgerJournalFileImportAccept = "/api/ledger/journal-file-import/accept";
    public const string LedgerJournalFileImportGeneralLedgerProfile = "/api/ledger/journal-file-import/profiles/general-ledger-v1";
    public const string LedgerJournalFileImportProfiles = "/api/ledger/journal-file-import/profiles";
    public const string LedgerJournalFileImportProfile = "/api/ledger/journal-file-import/profiles/{profileId}";
    public const string LedgerJournalFileImportInspect = "/api/ledger/journal-file-import/inspect";
    public const string LedgerJournalFileImportReceipts = "/api/ledger/journal-file-import/receipts";
    public const string LedgerJournalAutomationDividendIntake = "/api/ledger/journal-automation/dividend-intake";
    public const string LedgerOpenLotBackfillExceptions = "/api/ledger/books/{ledgerBookId:guid}/open-lots/backfill/exceptions";
    public const string LedgerOpenLotBackfillSurvey = "/api/ledger/books/{ledgerBookId:guid}/open-lots/backfill/survey";
    public const string LedgerOpenLotBackfillEvidence = "/api/ledger/books/{ledgerBookId:guid}/open-lots/backfill/evidence";
    public const string LedgerOpenLotBackfillEvidenceById = "/api/ledger/books/{ledgerBookId:guid}/open-lots/backfill/evidence/{evidenceRecordId:guid}";
    public const string LedgerOpenLotBackfillEvidenceReview = "/api/ledger/books/{ledgerBookId:guid}/open-lots/backfill/evidence/{evidenceRecordId:guid}/review";
    public const string LedgerOpenLotBackfillApply = "/api/ledger/books/{ledgerBookId:guid}/open-lots/backfill/apply";
    public const string LedgerJournalAutomationFeeAccrualIntake = "/api/ledger/journal-automation/fee-accrual-intake";
    public const string LedgerJournalAutomationCapitalCallIssuanceIntake = "/api/ledger/journal-automation/capital-call-issuance-intake";
    public const string LedgerJournalAutomationCapitalCallFundingIntake = "/api/ledger/journal-automation/capital-call-funding-intake";
    public const string LedgerJournalAutomationCapitalCallDefaultInterestIntake = "/api/ledger/journal-automation/capital-call-default-interest-intake";
    public const string LedgerJournalAutomationDistributionIntake = "/api/ledger/journal-automation/distribution-intake";
    public const string LedgerFixedAssetRegister = "/api/ledger/fixed-assets";
    public const string LedgerFixedAssetDepreciation = "/api/ledger/fixed-assets/depreciation";
    public const string LedgerFixedAssetDepreciationPreview = "/api/ledger/fixed-assets/depreciation/preview";
    public const string LedgerFixedAssetDepreciationSchedules = "/api/ledger/fixed-assets/depreciation/schedules";
    public const string LedgerFixedAssetDepreciationRun = "/api/ledger/fixed-assets/depreciation/schedules/{scheduleId}/run";
    public const string LedgerFundFees = "/api/ledger/fund-fees";
    public const string LedgerFundFeePreview = "/api/ledger/fund-fees/preview";
    public const string LedgerFundFeeSchedules = "/api/ledger/fund-fees/schedules";
    public const string LedgerFundFeeRun = "/api/ledger/fund-fees/schedules/{scheduleId}/run";
    public const string LedgerFundFeeEnd = "/api/ledger/fund-fees/schedules/{scheduleId}/end";
    public const string LedgerJournalAutomationPeriodCloseIntake = "/api/ledger/journal-automation/period-close-intake";
    public const string LedgerJournalAutomationShortCarryIntake = "/api/ledger/journal-automation/short-carry-intake";
    public const string LedgerJournalAutomationPartnershipWaterfallIntake = "/api/ledger/journal-automation/partnership-waterfall-intake";
    public const string LedgerJournalAutomationDailyMarkToMarketPreview = "/api/ledger/journal-automation/daily-mark-to-market-preview";
    public const string LedgerJournalAutomationDailyMarkToMarketIntake = "/api/ledger/journal-automation/daily-mark-to-market-intake";
    public const string LedgerJournalAutomationDailyMarkToMarketSchedules = "/api/ledger/journal-automation/daily-mark-to-market-schedules";
    public const string LedgerJournalAutomationDailyMarkToMarketRunDue = "/api/ledger/journal-automation/daily-mark-to-market-run-due";
    public const string LedgerJournalAutomationDailyMarkToMarketBatchLifecycle = "/api/ledger/journal-automation/daily-mark-to-market-batch-lifecycle";
    public const string LedgerJournalAutomationValuationMarkCorrections = "/api/ledger/journal-automation/valuation-mark-corrections";
    public const string LedgerPostedPriceChanges = "/api/ledger/posted-price-changes";
    public const string LedgerPostedPriceChangeReviews = "/api/ledger/posted-price-changes/reviews";
    public const string LedgerAccrualSchedules = "/api/ledger/journal-automation/accrual-schedules";
    public const string LedgerAccrualSchedulePreview = "/api/ledger/journal-automation/accrual-schedules/preview";
    public const string LedgerAccrualScheduleConfigure = "/api/ledger/journal-automation/accrual-schedules/configure";
    public const string LedgerAccrualScheduleRun = "/api/ledger/journal-automation/accrual-schedules/{scheduleId}/run";
    public const string LedgerJournalAutomationRecurringOccurrences = "/api/ledger/journal-automation/recurring/occurrences";
    public const string LedgerJournalAutomationRecurringSchedules = "/api/ledger/journal-automation/recurring/schedules";
    public const string LedgerJournalAutomationRecurringRestore = "/api/ledger/journal-automation/recurring/restore-definitions";
    public const string LedgerJournalAutomationRecurringInitialize = "/api/ledger/journal-automation/recurring/initialize";
    public const string LedgerJournalAutomationMonthlySchedules = "/api/ledger/journal-automation/monthly-schedules";
    public const string LedgerJournalAutomationMonthlyRunDue = "/api/ledger/journal-automation/monthly-schedules/run-due";
    public const string LedgerStatementAccounting = "/api/ledger/statement-accounting";
    public const string LedgerStatementAccountingSimulation = "/api/ledger/statement-accounting/simulate";
    public const string LedgerStatementAccountingCommands = "/api/ledger/statement-accounting/commands";
    public const string LedgerReportsTrialBalance = "/api/ledger/reports/trial-balance";
    public const string LedgerReportsPnlSummary = "/api/ledger/reports/pnl-summary";
    public const string LedgerReportsAccountingPackage = "/api/ledger/reports/accounting-package";
    public const string LedgerReportsAccountingPackages = "/api/ledger/reports/accounting-packages";
    public const string LedgerReportsAccountingPackageExport = "/api/ledger/reports/accounting-packages/{packageId}/exports/{artifactId}";
    public const string LedgerReportsAccountingPackageCertification = "/api/ledger/reports/accounting-package/certification";
    public const string LedgerGeneralLedgerExport = "/api/ledger/books/{ledgerBookId:guid}/periods/{periodId:guid}/exports/general-ledger";
    public const string WorkstationSecurityMasterSearch = "/api/workstation/security-master/securities";
    public const string WorkstationSecurityMasterById = "/api/workstation/security-master/securities/{securityId:guid}";
    public const string WorkstationSecurityMasterHistory = "/api/workstation/security-master/securities/{securityId:guid}/history";
    public const string WorkstationSecurityMasterIdentity = "/api/workstation/security-master/securities/{securityId:guid}/identity";
    public const string WorkstationSecurityMasterInstrumentPassport = "/api/workstation/security-master/securities/{securityId:guid}/passport";
    public const string WorkstationSecurityMasterBondReadiness = "/api/workstation/security-master/securities/{securityId:guid}/passport/bond-readiness";
    public const string WorkstationSecurityMasterEconomicDefinition = "/api/workstation/security-master/securities/{securityId:guid}/economic-definition";
    public const string WorkstationSecurityMasterTrustSnapshot = "/api/workstation/security-master/securities/{securityId:guid}/trust-snapshot";
    public const string WorkstationSecurityMasterBulkResolveConflicts = "/api/workstation/security-master/conflicts/bulk-resolve";

    // Workstation strategy designer endpoints
    public const string StrategyCostAndFillPresets = "/api/strategies/cost-and-fill-presets";
    public const string StrategyCostAndFillPresetById = "/api/strategies/cost-and-fill-presets/{presetId}";
    public const string StrategyCostAndFillPresetDefault = "/api/strategies/cost-and-fill-presets/default";
    public const string StrategyBrokerFeeSchedules = "/api/strategies/broker-fee-schedules";
    public const string WorkstationPaperReplay = "/api/workstation/strategy/paper-replay";
    public const string WorkstationStrategyDesignerTemplates = "/api/workstation/strategy/designer/templates";
    public const string WorkstationStrategyDesignerFieldCatalog = "/api/workstation/strategy/designer/field-catalog";
    public const string WorkstationStrategyDesignerDrafts = "/api/workstation/strategy/designer/drafts";
    public const string WorkstationStrategyDesignerDraftById = "/api/workstation/strategy/designer/drafts/{documentId}";
    public const string WorkstationStrategyDesignerValidate = "/api/workstation/strategy/designer/validate";
    public const string WorkstationStrategyDesignerPreview = "/api/workstation/strategy/designer/preview";
    public const string WorkstationStrategyDesignerReplay = "/api/workstation/strategy/designer/replay";
    public const string WorkstationStrategyDesignerRunBacktest = "/api/workstation/strategy/designer/run-backtest";

    // Workstation strategy builder endpoints (strategies described as data)
    public const string WorkstationResearchUsingPrice = "/api/workstation/strategy/research-using-price";
    public const string WorkstationStrategyBuilderCatalog = "/api/workstation/strategy/builder/catalog";
    public const string WorkstationStrategyBuilderExamples = "/api/workstation/strategy/builder/examples";
    public const string WorkstationStrategyBuilderValidate = "/api/workstation/strategy/builder/validate";
    public const string WorkstationStrategyBuilderDefinitions = "/api/workstation/strategy/builder/definitions";
    public const string WorkstationStrategyBuilderDefinitionById = "/api/workstation/strategy/builder/definitions/{definitionId}";
    public const string WorkstationStrategyBuilderRunBacktest = "/api/workstation/strategy/builder/run-backtest";
    public const string WorkstationStrategyBuilderBarVersions = "/api/workstation/strategy/builder/bar-versions";
    public const string WorkstationStrategyBuilderSweep = "/api/workstation/strategy/builder/sweep";
    public const string WorkstationStrategyBuilderWalkForward = "/api/workstation/strategy/builder/walk-forward";
    public const string WorkstationStrategyBuilderStudyRuns = "/api/workstation/strategy/builder/study-runs";
    public const string WorkstationStrategyBuilderStudyRunById = "/api/workstation/strategy/builder/study-runs/{runId}";
    public const string WorkstationStrategyBuilderStudyRunResult = "/api/workstation/strategy/builder/study-runs/{runId}/result";
    public const string WorkstationStrategyBuilderStudyRunCancel = "/api/workstation/strategy/builder/study-runs/{runId}/cancel";
    public const string WorkstationResearchProjects = "/api/workstation/strategy/builder/research-projects";
    public const string WorkstationResearchProjectById = "/api/workstation/strategy/builder/research-projects/{projectId}";
    public const string WorkstationResearchProjectArchive = "/api/workstation/strategy/builder/research-projects/{projectId}/archive";
    public const string WorkstationResearchExperiments = "/api/workstation/strategy/builder/research-projects/{projectId}/experiments";
    public const string WorkstationResearchExperimentById = "/api/workstation/strategy/builder/research-projects/{projectId}/experiments/{experimentId}";
    public const string WorkstationResearchLineage = "/api/workstation/strategy/builder/research-projects/{projectId}/experiments/{experimentId}/lineage";
    public const string WorkstationResearchAttempts = "/api/workstation/strategy/builder/research-projects/{projectId}/experiments/{experimentId}/attempts";
    public const string WorkstationResearchAttemptById = "/api/workstation/strategy/builder/research-projects/{projectId}/experiments/{experimentId}/attempts/{attemptId}";
    public const string WorkstationResearchAttemptCancel = "/api/workstation/strategy/builder/research-projects/{projectId}/experiments/{experimentId}/attempts/{attemptId}/cancel";
    public const string WorkstationResearchAttemptResult = "/api/workstation/strategy/builder/research-projects/{projectId}/experiments/{experimentId}/attempts/{attemptId}/result";
    public const string WorkstationStrategyBuilderCostSensitivity = "/api/workstation/strategy/builder/cost-sensitivity";
    public const string WorkstationStrategyBuilderProviderSensitivity = "/api/workstation/strategy/builder/provider-sensitivity";
    public const string WorkstationStrategyBuilderDecisiveDays = "/api/workstation/strategy/builder/provider-sensitivity/days";
    public const string WorkstationStrategyBuilderPeriods = "/api/workstation/strategy/builder/periods";
    public const string WorkstationStrategyBuilderCombination = "/api/workstation/strategy/builder/combination";
    public const string WorkstationStrategyBuilderPlacebo = "/api/workstation/strategy/builder/placebo";
    public const string WorkstationStrategyBuilderScanUniverse = "/api/workstation/strategy/builder/scan/universe";
    public const string WorkstationStrategyBuilderScanSignals = "/api/workstation/strategy/builder/scan/signals";
    public const string WorkstationStrategyBuilderScanPairs = "/api/workstation/strategy/builder/scan/pairs";
    public const string WorkstationStrategyBuilderScanSymbols = "/api/workstation/strategy/builder/scan/symbols";
    public const string WorkstationStrategyBuilderSavedScans = "/api/workstation/strategy/builder/saved-scans";
    public const string WorkstationStrategyBuilderSavedScanById = "/api/workstation/strategy/builder/saved-scans/{scanId}";
    public const string WorkstationStrategyBuilderSavedScanRun = "/api/workstation/strategy/builder/saved-scans/{scanId}/run";
    public const string WorkstationStrategyBuilderDiscoveryScreen = "/api/workstation/strategy/builder/discovery/screen";
    public const string WorkstationStrategyBuilderDiscoveryCompare = "/api/workstation/strategy/builder/discovery/compare";
    public const string WorkstationStrategyBuilderDiscoverySourceStability = "/api/workstation/strategy/builder/discovery/source-stability";
    public const string WorkstationStrategyBuilderDiscoveryPortfolioContext = "/api/workstation/strategy/builder/discovery/portfolio-context";
    public const string WorkstationStrategyBuilderDiscoverySavedScreens = "/api/workstation/strategy/builder/discovery/saved-screens";
    public const string WorkstationStrategyBuilderDiscoverySavedScreenById = "/api/workstation/strategy/builder/discovery/saved-screens/{screenId}";
    public const string WorkstationStrategyBuilderDiscoverySavedScreenRun = "/api/workstation/strategy/builder/discovery/saved-screens/{screenId}/run";
    public const string WorkstationStrategyBuilderDiscoverySavedScreenMonitor = "/api/workstation/strategy/builder/discovery/saved-screens/{screenId}/monitor";
    public const string WorkstationStrategyBuilderDiscoverySavedScreenReview = "/api/workstation/strategy/builder/discovery/saved-screens/{screenId}/review";
    public const string WorkstationStrategyBuilderPopulations = "/api/workstation/strategy/builder/discovery/populations";
    public const string WorkstationStrategyBuilderPopulationById = "/api/workstation/strategy/builder/discovery/populations/{populationId}";
    public const string WorkstationStrategyBuilderPopulationScan = "/api/workstation/strategy/builder/discovery/populations/{populationId}/scan";
    public const string WorkstationStrategyBuilderPopulationReadiness = "/api/workstation/strategy/builder/discovery/populations/{populationId}/readiness";
    public const string WorkstationStrategyBuilderEconomicDatasets = "/api/workstation/strategy/builder/economic-datasets";
    public const string WorkstationStrategyBuilderEconomicDatasetByReceipt = "/api/workstation/strategy/builder/economic-datasets/{receiptSha256}";
    public const string WorkstationStrategyBuilderDividends = "/api/workstation/strategy/builder/dividends";
    public const string WorkstationStrategyBuilderDividendsBySymbol = "/api/workstation/strategy/builder/dividends/{symbol}";
    public const string WorkstationStrategyBuilderResearch = "/api/workstation/strategy/builder/definitions/{definitionId}/research";
    public const string WorkstationStrategyBuilderThesis = "/api/workstation/strategy/builder/definitions/{definitionId}/research/thesis";
    public const string WorkstationStrategyBuilderEvidence = "/api/workstation/strategy/builder/definitions/{definitionId}/research/evidence";
    public const string WorkstationStrategyBuilderEvidenceById = "/api/workstation/strategy/builder/definitions/{definitionId}/research/evidence/{evidenceId}";
    public const string WorkstationStrategyBuilderEvidenceReproduce = "/api/workstation/strategy/builder/definitions/{definitionId}/research/evidence/{evidenceId}/reproduce";
    public const string WorkstationStrategyBuilderEvidenceHistory = "/api/workstation/strategy/builder/definitions/{definitionId}/research/evidence/{evidenceId}/strategy-run";
    public const string WorkstationStrategyBuilderTrials = "/api/workstation/strategy/builder/definitions/{definitionId}/research/trials";
    public const string WorkstationStrategyBuilderTrialBacktest = "/api/workstation/strategy/builder/definitions/{definitionId}/research/trials/backtest";
    public const string WorkstationStrategyBuilderTrialSweep = "/api/workstation/strategy/builder/definitions/{definitionId}/research/trials/sweep";
    public const string WorkstationStrategyBuilderSweepExperiments = "/api/workstation/strategy/builder/definitions/{definitionId}/research/sweeps";
    public const string WorkstationStrategyBuilderSweepExperimentById = "/api/workstation/strategy/builder/definitions/{definitionId}/research/sweeps/{experimentId}";

    public const string WorkstationStrategyBacktestSupport = "/api/workstation/strategy/backtest-support";

    // Workstation strategy engine endpoints
    public const string WorkstationStrategyEngineDefinitions = "/api/workstation/strategy/engine/definitions";
    public const string WorkstationStrategyEngineValidateRun = "/api/workstation/strategy/engine/validate-run";

    // Workstation family-office endpoints
    public const string WorkstationFamilyOfficeOverview = "/api/workstation/family-office/overview";
    public const string WorkstationFamilyOfficeBalanceSheet = "/api/workstation/family-office/balance-sheet";
    public const string WorkstationFamilyOfficeEntities = "/api/workstation/family-office/entities";
    public const string WorkstationFamilyOfficePrivateAssets = "/api/workstation/family-office/{familyOfficeId:guid}/private-assets";
    public const string WorkstationFamilyOfficePrivateAssetValuations = "/api/workstation/family-office/{familyOfficeId:guid}/private-assets/{privateAssetId:guid}/valuations";
    public const string WorkstationFamilyOfficePrivateAssetDocument = "/api/workstation/family-office/{familyOfficeId:guid}/private-assets/{privateAssetId:guid}/valuations/{valuationId:guid}/document";
    public const string WorkstationFamilyOfficeReturns = "/api/workstation/family-office/returns";
    public const string WorkstationFamilyOfficeOwnershipGraph = "/api/workstation/family-office/ownership-graph";
    public const string ReconciliationCalibrationSummary = "/api/workstation/reconciliation/calibration-summary";
    public const string ReconciliationBreakQueue = "/api/workstation/reconciliation/break-queue";
    public const string ReconciliationCaseTaxonomy = "/api/workstation/reconciliation/break-queue/taxonomy";
    public const string ReconciliationBreakQueueById = "/api/workstation/reconciliation/break-queue/{breakId}";
    public const string ReconciliationBreakRebuiltSnapshot = "/api/workstation/reconciliation/break-queue/{breakId}/rebuilt-snapshot";
    public const string ReconciliationBreakAudit = "/api/workstation/reconciliation/break-queue/{breakId}/audit";
    public const string ReconciliationBreakReview = "/api/workstation/reconciliation/break-queue/{breakId}/review";
    public const string ReconciliationBreakResolve = "/api/workstation/reconciliation/break-queue/{breakId}/resolve";
    public const string ReconciliationBreakAssign = "/api/workstation/reconciliation/break-queue/{breakId}/assign";
    public const string ReconciliationBreakTransition = "/api/workstation/reconciliation/break-queue/{breakId}/transition";
    public const string ReconciliationBreakWaive = "/api/workstation/reconciliation/break-queue/{breakId}/waive";
    public const string ReconciliationBreakSupersede = "/api/workstation/reconciliation/break-queue/{breakId}/supersede";
    public const string ReconciliationBreakComments = "/api/workstation/reconciliation/break-queue/{breakId}/comments";
    public const string ReconciliationBreakComment = "/api/workstation/reconciliation/break-queue/{breakId}/comments/{commentId}";
    public const string ReconciliationBreakRootCause = "/api/workstation/reconciliation/break-queue/{breakId}/root-cause";
    public const string ReconciliationBreakResolution = "/api/workstation/reconciliation/break-queue/{breakId}/resolution";
    public const string ReconciliationBreakSignOff = "/api/workstation/reconciliation/break-queue/{breakId}/sign-off";
    public const string ReconciliationBreakReopen = "/api/workstation/reconciliation/break-queue/{breakId}/reopen";
    public const string ReconciliationBreakAdjustingJournal = "/api/workstation/reconciliation/break-queue/{breakId}/adjusting-journal";
    public const string ReconciliationBreakMatchCheck = "/api/workstation/reconciliation/break-queue/{breakId}/match-check";
    public const string ReconciliationBreakBulkDryRun = "/api/workstation/reconciliation/break-queue/bulk/dry-run";
    public const string ReconciliationBreakBulkExecute = "/api/workstation/reconciliation/break-queue/bulk/execute";
    public const string ReconciliationBreakBulkStatus = "/api/workstation/reconciliation/break-queue/bulk/{bulkActionId}";
    public const string ReconciliationBreakBulkResult = "/api/workstation/reconciliation/break-queue/bulk/{bulkActionId}/result";
    public const string FundReportPacks = "/api/fund-structure/report-packs";
    public const string FundReportPackById = "/api/fund-structure/report-packs/{reportId}";
    public const string FundReportPackEvidenceBundle = "/api/fund-structure/report-packs/{reportId}/evidence-bundle";
    public const string FundReportPackLedgerProvenance = "/api/fund-structure/report-packs/{reportId}/ledger-provenance";
    public const string ReportingPackWorkflows = "/api/fund-structure/reporting/packs";
    public const string ReportingPackWorkflowValidate = "/api/fund-structure/reporting/packs/{reportId}/validate";
    public const string ReportingPackWorkflowSubmit = "/api/fund-structure/reporting/packs/{reportId}/submit";
    public const string ReportingPackWorkflowApprove = "/api/fund-structure/reporting/packs/{reportId}/approve";
    public const string ReportingPackWorkflowPublish = "/api/fund-structure/reporting/packs/{reportId}/publish";
    public const string ReportingPackWorkflowRestate = "/api/fund-structure/reporting/packs/{reportId}/restatements";
    public const string ReportingPackWorkflowArchive = "/api/fund-structure/reporting/packs/{reportId}/archive";
    public const string ReportingPackWorkflowDeliveries = "/api/fund-structure/reporting/packs/{reportId}/deliveries";
    public const string ReportingPackWorkflowDeliveryPackage = "/api/fund-structure/reporting/packs/{reportId}/deliveries/{attemptId}/package";
    public const string ReportingPackWorkflowDeliveryArtifact = "/api/fund-structure/reporting/packs/{reportId}/deliveries/{attemptId}/artifacts/{artifactName}";
    public const string ReportingPackWorkflowDeliveryFailures = "/api/fund-structure/reporting/packs/{reportId}/deliveries/failures";
    public const string ReportingPackDeliveryPortalPackage = "/portal/reporting/packages/{packageId}";
    public const string ReportingStructuredExport = "/api/fund-structure/reporting/structured-exports/{exportId}";
    public const string ReportingRuns = "/api/fund-structure/reporting/runs";
    public const string ReportingRunReadiness = "/api/fund-structure/reporting/runs/readiness";
    public const string ReportingGovernedRun = "/api/fund-structure/reporting/runs/{runId}";
    public const string ReportingGovernedRunReview = "/api/fund-structure/reporting/runs/{runId}/review";
    public const string ReportingGovernedRetainedRunReview = "/api/fund-structure/reporting/runs/{runId}/review/{reviewId}";
    public const string ReportingGovernedRunAmounts = "/api/fund-structure/reporting/runs/{runId}/amounts";
    public const string ReportingGovernedSeries = "/api/fund-structure/reporting/runs/series/{seriesId}";
    public const string ReportingGovernedRunCreate = "/api/fund-structure/reporting/runs/{runId}/govern";
    public const string ReportingGovernedRunValidate = "/api/fund-structure/reporting/runs/{runId}/validate";
    public const string ReportingGovernedRunSubmit = "/api/fund-structure/reporting/runs/{runId}/submit";
    public const string ReportingGovernedRunApprove = "/api/fund-structure/reporting/runs/{runId}/approve";
    public const string ReportingGovernedRunRelease = "/api/fund-structure/reporting/runs/{runId}/release";
    public const string ReportingGovernedRunRestatementRequests = "/api/fund-structure/reporting/runs/{runId}/restatement-requests";
    public const string ReportingGovernedRestatement = "/api/fund-structure/reporting/runs/restatement-requests/{requestId}";
    public const string ReportingGovernedRestatementApprove = "/api/fund-structure/reporting/runs/restatement-requests/{requestId}/approve";
    public const string ReportingRunAuditTrail = "/api/fund-structure/reporting/runs/{runId}/audit";
    public const string ReportingRunStream = "/api/fund-structure/reporting/runs/{runId}/stream";
    public const string ReportingRunReportWriterGrid = "/api/fund-structure/reporting/runs/{runId}/report-writer-grids/{gridId}";
    public const string ReportingDistributionQueueDelivery = "/api/fund-structure/reporting/distribution/deliveries";
    public const string ReportingDistributionDelivery = "/api/fund-structure/reporting/distribution/deliveries/{jobId}";
    public const string ReportingDistributionPackageDeliveries = "/api/fund-structure/reporting/distribution/packages/{runId}/deliveries";
    public const string ReportingDistributionTransports = "/api/fund-structure/reporting/distribution/transports";
    public const string ReportingDistributionProviderReceipt = "/hooks/reporting/distribution/{transportId}/deliveries/{jobId}/receipts";
    public const string ReportingDistributionIssueAccessGrant = "/api/fund-structure/reporting/distribution/access-grants";
    public const string ReportingDistributionAccessGrant = "/api/fund-structure/reporting/distribution/access-grants/{grantId}";
    public const string ReportingDistributionPackageAccessGrants = "/api/fund-structure/reporting/distribution/packages/{runId}/access-grants";
    public const string ReportingDistributionRevokeAccessGrant = "/api/fund-structure/reporting/distribution/access-grants/{grantId}/revoke";
    public const string ReportingDistributionArtifactDownload = "/api/fund-structure/reporting/distribution/packages/{runId}/artifacts/{artifactId}";
    public const string ReportingDistributionPortalPackage = "/portal/reporting/secure/packages/{runId}";
    public const string ReportingDistributionExchangeAccessGrant = "/portal/reporting/access-grants/{grantId}/exchange";
    public const string ReportingStarterKits = "/api/fund-structure/reporting/starter-kits";
    public const string ReportingStarterKitProvision = "/api/fund-structure/reporting/starter-kits/{kitId}/provision";
    public const string ReportingSchedules = "/api/fund-structure/reporting/schedules";
    public const string ReportingSchedulePause = "/api/fund-structure/reporting/schedules/{scheduleId}/pause";
    public const string ReportingScheduleResume = "/api/fund-structure/reporting/schedules/{scheduleId}/resume";
    public const string ReportingScheduleDisable = "/api/fund-structure/reporting/schedules/{scheduleId}/disable";
    public const string ReportingScheduleDelete = "/api/fund-structure/reporting/schedules/{scheduleId}";
    public const string ReportingScheduleRunNow = "/api/fund-structure/reporting/schedules/{scheduleId}/run";
    public const string FundStructureSetupDraftValidate = "/api/fund-structure/setup-drafts/validate";
    public const string FundStructureSetupDraftCreate = "/api/fund-structure/setup-drafts/create";
    public const string FundStructureLegalEntityProfile = "/api/fund-structure/entities/{entityId}";
    public const string FundStructureEntityMasterLink = "/api/fund-structure/entities/{entityId:guid}/entity-master-link";
    public const string FundStructureEntityMasterMergerProposal = "/api/fund-structure/entities/{entityId:guid}/entity-master-link/merger-proposals";
    public const string FundStructureEntityMasterLinkProposals = "/api/fund-structure/entity-master-link-proposals";
    public const string FundStructureEntityMasterLinkProposalConfirm = "/api/fund-structure/entity-master-link-proposals/{proposalId:guid}/confirm";
    public const string FundStructureEntityMasterLinkProposalReject = "/api/fund-structure/entity-master-link-proposals/{proposalId:guid}/reject";
    public const string FundStructureEntityMasterDivergence = "/api/fund-structure/entity-master-divergence";
    public const string FundStructureLedgerMappingAssignments = "/api/fund-structure/ledger-mapping-assignments";
    public const string FundStructureNavComparison = "/api/fund-structure/nav-comparison";
    public const string FundStructureNavTrend = "/api/fund-structure/nav-trend";
    public const string FundStructureNavKnownOn = "/api/fund-structure/nav-known-on";

    // Fund account treasury and brokerage read-side sync endpoints
    public const string FundAccountTreasuryEvidence = "/api/fund-accounts/treasury-evidence";
    public const string FundAccountExternalLiabilities = "/api/fund-accounts/external-liabilities";
    public const string FundAccountExternalLiabilityTotals = "/api/fund-accounts/external-liabilities/totals";
    public const string FundAccountLenderStatementPreview = "/api/fund-accounts/external-liabilities/statement-preview";
    public const string FundAccountCashTrace = "/api/fund-accounts/treasury-overview/cash/{accountId}";
    public const string FundAccountTreasuryOverview = "/api/fund-accounts/treasury-overview";
    public const string FundAccountTreasuryInstitution = "/api/fund-accounts/treasury-overview/institution";
    public const string FundAccountTreasuryPledge = "/api/fund-accounts/treasury-overview/pledge";
    public const string FundAccountTreasuryFunding = "/api/fund-accounts/treasury-overview/funding";
    public const string FundAccountTreasuryLedger = "/api/fund-accounts/treasury-overview/ledger";
    public const string FundAccountBrokerageSyncDiscovery = "/api/fund-accounts/brokerage-sync/discovery";
    public const string FundAccountBrokerageSyncAccounts = "/api/fund-accounts/brokerage-sync/accounts";
    public const string FundAccountBrokerageReview = "/api/fund-accounts/brokerage-sync/review";
    public const string FundAccountBrokerageRefresh = "/api/fund-accounts/{accountId}/brokerage-sync/refresh-schedule";
    public const string FundAccountBrokerageSyncStatus = "/api/fund-accounts/{accountId}/brokerage-sync/status";
    public const string FundAccountBrokerageSyncLink = "/api/fund-accounts/{accountId}/brokerage-sync/link";
    public const string FundAccountBrokerageSyncRun = "/api/fund-accounts/{accountId}/brokerage-sync/run";
    public const string FundAccountBrokerageSyncPositions = "/api/fund-accounts/{accountId}/brokerage-sync/positions";
    public const string FundAccountBrokerageContractMultipliers = "/api/fund-accounts/{accountId}/brokerage-sync/contract-multipliers";
    public const string FundAccountBrokerageSyncActivity = "/api/fund-accounts/{accountId}/brokerage-sync/activity";
    public const string FundAccountBrokerageSyncReconcileLedger = "/api/fund-accounts/{accountId}/brokerage-sync/reconcile-ledger";
    public const string FundAccountBrokerageSyncReconciliationLatest = "/api/fund-accounts/{accountId}/brokerage-sync/reconciliation/latest";
    public const string FundAccountValueBridge = "/api/fund-accounts/{accountId}/value-bridge";
    public const string FundAccountObservedBalance = "/api/fund-accounts/{accountId:guid}/brokerage-sync/observed-balance";
    public const string FundAccountStatementTieOut = "/api/fund-accounts/{accountId:guid}/statement-tie-out";
    public const string FundAccountCloseReadiness = "/api/fund-accounts/{accountId}/close-readiness";
    public const string FundAccountProfile = "/api/fund-accounts/{accountId}/profile";
    public const string FundAccountBankBalanceReview = "/api/fund-accounts/{accountId}/bank-balance-review";

    // Portfolio cash-flow projection endpoints
    public const string PortfolioCashFlows = "/api/portfolio/{runId}/cash-flows";

    // Portfolio-wide cash ladder and liquidity scenarios
    public const string PortfolioCashLadder = "/api/portfolio/cash-ladder";
    public const string PortfolioCashLadderScenarios = "/api/portfolio/cash-ladder/scenarios";
    public const string PortfolioCashLadderComparison = "/api/portfolio/cash-ladder/comparison";

    // Resilience endpoints
    public const string ResilienceCircuitBreakers = "/api/resilience/circuit-breakers";

    // Backfill cost estimation
    public const string BackfillCostEstimate = "/api/backfill/cost-estimate";
    public const string BackfillPricing = "/api/backfill/pricing";
    public const string BackfillPricingPreview = "/api/backfill/pricing/preview";

    // Retention compliance
    public const string RetentionComplianceReport = "/api/admin/retention/compliance-report";

    /// <summary>
    /// Replaces a route parameter with a URL-encoded path segment value.
    /// </summary>
    public static string WithParam(string route, string paramName, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        ArgumentException.ThrowIfNullOrWhiteSpace(paramName);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        var encodedValue = Uri.EscapeDataString(value.Trim());
        var parameterName = paramName.Trim();
        var simplePlaceholder = $"{{{parameterName}}}";
        var updated = route.Replace(simplePlaceholder, encodedValue, StringComparison.Ordinal);

        var constrainedPrefix = $"{{{parameterName}:";
        var searchIndex = 0;
        while (searchIndex < updated.Length)
        {
            var startIndex = updated.IndexOf(constrainedPrefix, searchIndex, StringComparison.Ordinal);
            if (startIndex < 0)
            {
                break;
            }

            var endIndex = updated.IndexOf('}', startIndex);
            if (endIndex < 0)
            {
                break;
            }

            updated = string.Concat(
                updated.AsSpan(0, startIndex),
                encodedValue,
                updated.AsSpan(endIndex + 1));
            searchIndex = startIndex + encodedValue.Length;
        }

        return updated;
    }

    /// <summary>
    /// Appends a query string to a route.
    /// </summary>
    public static string WithQuery(string route, string queryString)
        => string.IsNullOrEmpty(queryString) ? route : $"{route}?{queryString}";

    // Credential management endpoints
    public const string Credentials = "/api/credentials";
    public const string CredentialByProvider = "/api/credentials/{provider}";
    public const string CredentialTest = "/api/credentials/{provider}/test";

    // Quant Lab endpoints (gated behind QuantLab:Enabled host configuration)
    public const string QuantRun = "/api/quant/run";
    public const string QuantParameters = "/api/quant/parameters";
    public const string QuantTemplates = "/api/quant/templates";
    public const string QuantIndicators = "/api/quant/indicators";

    // Demo mode endpoints
    public const string DemoMode = "/api/demo/mode";
    public const string DemoSymbols = "/api/demo/symbols";
    public const string DemoMarketData = "/api/demo/market-data/{symbol}";
    public const string DemoHistoricalData = "/api/demo/historical/{symbol}";

    // Symbol universe management endpoints
    public const string SymbolUpdate = "/api/symbols/{symbol}/update";
    public const string SymbolDelete = "/api/symbols/{symbol}";
    public const string SymbolCreate = "/api/symbols/create";

    // Backfill validation endpoints
    public const string BackfillValidation = "/api/backfill/validation";
    public const string BackfillValidationBySymbol = "/api/backfill/validation/{symbol}";
    public const string BackfillGapDetection = "/api/backfill/gaps";
    public const string BackfillCompleteness = "/api/backfill/completeness";

    // Provider credential verification endpoints
    public const string ProviderCredentialsValidate = "/api/providers/{provider}/validate-credentials";
    public const string ProviderConnectionTest = "/api/providers/{provider}/test-connection";

    // Provider module setup endpoints (Settings workspace)
    public const string ProviderModules = "/api/providers/modules";
    public const string ProviderModulesCatalogue = "/api/providers/modules/catalogue";
    public const string ProviderModuleById = "/api/providers/modules/{moduleId}";
    public const string ProviderModuleEnabled = "/api/providers/modules/{moduleId}/enabled";
    public const string ProviderModuleTest = "/api/providers/modules/{moduleId}/test";

    // Declarative connector catalog and evidence (read-only; validation contacts nothing)
    public const string DeclarativeConnectors = "/api/providers/declarative-connectors";
    public const string DeclarativeConnectorValidate = "/api/providers/declarative-connectors/validate";
    public const string DeclarativeConnectorRevisions = "/api/providers/declarative-connectors/{instanceId}/revisions";
    public const string DeclarativeConnectorReceipts = "/api/providers/declarative-connectors/{instanceId}/receipts";
    public const string DeclarativeConnectorResolve = "/api/providers/declarative-connectors/resolve";
    public const string DeclarativeConnectorPreview = "/api/providers/declarative-connectors/preview";
    public const string DeclarativeConnectorHealth = "/api/providers/declarative-connectors/health";
    public const string DeclarativeConnectorInstanceHealth = "/api/providers/declarative-connectors/{instanceId}/health";
    public const string ProviderRestart = "/api/providers/restart";

    // Strategy run catalog endpoints (/api/strategies surface)
    public const string StrategyRunsByStrategy = "/api/strategies/{strategyId}/runs";
    public const string StrategyRunsCompare = "/api/strategies/runs/compare";

    // Covered-call strategy endpoints (slice 1: backtest UI)
    public const string CoveredCallRuns = "/api/strategies/covered-call/runs";
    public const string CoveredCallRunStatus = "/api/strategies/covered-call/runs/{runId}/status";
    public const string CoveredCallRunResult = "/api/strategies/covered-call/runs/{runId}/result";
    public const string CoveredCallRunCancel = "/api/strategies/covered-call/runs/{runId}/cancel";
    public const string CoveredCallChainPreview = "/api/strategies/covered-call/chain-preview";
}
