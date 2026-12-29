// Backfill, provider management, provider capability matrix, and security-master supply endpoints.
// Re-exported through @/lib/api.
import { queryString } from "@/lib/endpoint-query-string";
import { matchesReadAccount, normalizeFundAccountGuid, portfolioAccountKey, PortfolioScopeError } from "@/lib/fund-account-scope";
import { providerConnectionScopeEndpoint, type ProviderCredentialRequestOptions } from "@/lib/provider-credential-scope";
import type { BackfillPreviewResult, BackfillExecutionHistoryResponse, BackfillProgressResponse, BackfillTriggerRequest, BackfillTriggerResult, AlpacaBrokerageConnectionRequest, BrokerageConnectionStatus, BrokerageHouseholdPortfolio, AssetOperationsDetail, MultiAssetCoverageSummary, NetSymbolPosition, ProviderConnectionRow, ProviderCredentialMutationResult, ProviderCredentialUpsertRequest, ProviderCredentialVerificationResult, ProviderReadinessSummary, ProviderRoutePreviewRequest, ProviderRoutePreviewResponse, ProviderRoutingBinding, ProviderRoutingConnection, ProviderRoutingTrustSnapshot, ManualCsvProviderIntegrationDryRunRequest, ProviderIntegrationActivationReadiness, ProviderIntegrationActivationRequest, ProviderIntegrationActivationResult, ProviderIntegrationConnectionMonitor, ProviderIntegrationDryRunResult, ProviderIntegrationManifest, ProviderIntegrationOpenApiImportRequest, ProviderIntegrationOpenApiImportResult, ProviderIntegrationPromotionReadinessPreview, ProviderIntegrationQuarantineReplayRequest, ProviderIntegrationQuarantineReplayResult, ProviderIntegrationQuarantineResolutionRequest, ProviderIntegrationQuarantineResolutionResult, ProviderIntegrationQuarantineReview, ProviderIntegrationReconciliationHandoffHistory, ProviderIntegrationReconciliationHandoffRequest, ProviderIntegrationReconciliationHandoffResult, ProviderIntegrationRestDryRunRequest, ProviderIntegrationRunDueSyncRequest, ProviderIntegrationRunDueSyncResult, ProviderIntegrationSchemaDriftCheckRequest, ProviderIntegrationSchemaDriftCheckResult, ProviderIntegrationSetupSaveRequest, ProviderIntegrationSetupSaveResult, ProviderIntegrationStagingIdentityResolutionPreview, ProviderIntegrationStagingReview, ProviderIntegrationSyncPlan, ProviderIntegrationSyncRunHistory, ProviderIntegrationTemplateCatalogEntry, PlaidLinkTokenRequest, PlaidLinkTokenResponse, PlaidPublicTokenExchangeRequest, PlaidPublicTokenExchangeResult, PlaidInstitutionSearchResult } from "@/types";
import { BACKFILL_API_ENDPOINTS, backfillExecutionReceiptEndpoint, backfillCloneEndpoint, PORTFOLIO_API_ENDPOINTS, PLAID_API_ENDPOINTS, PROVIDER_API_ENDPOINTS, PROVIDER_INTEGRATION_API_ENDPOINTS, PROVIDER_ROUTING_API_ENDPOINTS, QUALITY_API_ENDPOINTS, SECURITY_MASTER_API_ENDPOINTS, WORKSTATION_API_ENDPOINTS, securityMasterCoverageDraftEndpoint, brokerageConnectionConnectEndpoint, brokerageConnectionEndpoint, brokerageConnectionStatusEndpoint, portfolioHouseholdEndpoint, portfolioSymbolExposureEndpoint, providerCredentialEndpoint, providerVerifyEndpoint, workstationProviderIntegrationConnectionMonitorEndpoint, workstationProviderIntegrationConnectionRunDueSyncEndpoint, workstationProviderIntegrationConnectionSyncPlanEndpoint, workstationProviderIntegrationConnectionSyncRunsEndpoint, workstationProviderIntegrationIdentityResolutionEndpoint, workstationProviderIntegrationPromotionReadinessEndpoint, workstationProviderIntegrationQuarantineReviewEndpoint, workstationProviderIntegrationReadinessEndpoint, workstationProviderIntegrationReconciliationHandoffHistoryEndpoint, workstationProviderIntegrationStagingReviewEndpoint, workstationProviderIntegrationTemplateEndpoint, providerRemoveEndpoint, providerTestEndpoint, qualityAnomalyAcknowledgeEndpoint, securityMasterCorporateActionSourceProposalAcceptEndpoint, securityMasterCorporateActionSourceProposalRejectEndpoint, workstationAssetOperationsEndpoint } from "@/lib/workstation-endpoints";
import { deleteJson, getJson, postJson, postReceipt, putJson, type ApiRequestOptions } from "@/lib/api/http-client";
import type { ProviderCredentialDraftResult } from "@/types/workstation-2";
import type { BackfillBatchReceipt, BackfillSubmissionReceipt, BackfillSubmissionRequest, ProviderReadinessEvidence, ProviderReadinessEvidenceKind, ProviderReadinessRow, ProviderReadinessStatus } from "@/types";

// --- Backfill mutations ---

export function getBackfillProgress(options: ApiRequestOptions = {}) {
  return getJson<BackfillProgressResponse>(BACKFILL_API_ENDPOINTS.progress, options);
}

export function getBackfillClonePlan(receiptId: string) {
  return getJson<import("@/types/provider-provenance").BackfillClonePlan>(backfillCloneEndpoint(receiptId), {
    allowDevelopmentFallback: false
  });
}

export function getOlderBackfillResults(beforeReceiptId: string) {
  const query = new URLSearchParams({ before: beforeReceiptId });
  return getJson<import("@/types").DataBackfillRecord[]>(`${BACKFILL_API_ENDPOINTS.receipts}?${query}`, {
    allowDevelopmentFallback: false
  });
}

export function runBackfillClone(receiptId: string, confirmationCode: string) {
  return postJson<BackfillTriggerResult>(backfillCloneEndpoint(receiptId), { confirmationCode });
}

export function getBackfillExecutionReceipt(executionId: string, revisionId: string, signal: AbortSignal) {
  return getJson<BackfillBatchReceipt>(backfillExecutionReceiptEndpoint(executionId, revisionId), {
    signal, allowDevelopmentFallback: false
  });
}

export function getBackfillExecutionHistory(limit = 100, options: ApiRequestOptions = {}) {
  const query = new URLSearchParams({ limit: String(Math.max(1, Math.min(limit, 1000))) });
  return getJson<BackfillExecutionHistoryResponse>(`${BACKFILL_API_ENDPOINTS.executions}?${query}`, { ...options, allowDevelopmentFallback: false });
}

export function triggerBackfill(request: BackfillTriggerRequest) {
  return postReceipt<BackfillTriggerResult>(BACKFILL_API_ENDPOINTS.run, request);
}

export function submitBackfill(request: BackfillSubmissionRequest) {
  return postReceipt<BackfillSubmissionReceipt>(BACKFILL_API_ENDPOINTS.run, request);
}

export function previewBackfill(request: BackfillTriggerRequest) {
  return postJson<BackfillPreviewResult>(BACKFILL_API_ENDPOINTS.runPreview, request);
}

// --- Provider management ---

export function setupProvider(request: import("@/types").ProviderSetupRequest) {
  return postJson<import("@/types").ProviderSetupResult>(PROVIDER_API_ENDPOINTS.configure, request);
}

export function searchPlaidInstitutions(query: string, { connectionId, investmentOnly, ...options }: ApiRequestOptions & { connectionId?: string; investmentOnly?: boolean } = {}) {
  const params = new URLSearchParams({
    query,
    products: investmentOnly ? "investments" : "transactions,auth,identity",
    countryCodes: "US"
  });
  if (connectionId) params.set("connectionId", connectionId);
  return getJson<PlaidInstitutionSearchResult>(`${PLAID_API_ENDPOINTS.institutionSearch}?${params.toString()}`, options);
}

export function createPlaidLinkToken(request: PlaidLinkTokenRequest, options: ApiRequestOptions = {}) {
  return postJson<PlaidLinkTokenResponse>(PLAID_API_ENDPOINTS.linkToken, request, options);
}

export function exchangePlaidPublicToken(request: PlaidPublicTokenExchangeRequest, options: ApiRequestOptions = {}) {
  return postJson<PlaidPublicTokenExchangeResult>(PLAID_API_ENDPOINTS.publicTokenExchange, request, options);
}

export function getProviderRoutingConnections(options: ApiRequestOptions = {}) {
  return getJson<ProviderRoutingConnection[]>(PROVIDER_ROUTING_API_ENDPOINTS.connections, options);
}

export function getProviderRoutingBindings(options: ApiRequestOptions = {}) {
  return getJson<ProviderRoutingBinding[]>(PROVIDER_ROUTING_API_ENDPOINTS.bindings, options);
}

export function getProviderRoutingTrustSnapshots(options: ApiRequestOptions = {}) {
  return getJson<ProviderRoutingTrustSnapshot[]>(PROVIDER_ROUTING_API_ENDPOINTS.trustSnapshots, options);
}

export function previewProviderRoute(request: ProviderRoutePreviewRequest, options: ApiRequestOptions = {}) {
  return postJson<ProviderRoutePreviewResponse>(PROVIDER_ROUTING_API_ENDPOINTS.preview, request, options);
}

export function getProviderIntegrationTemplates(options: ApiRequestOptions = {}) {
  return getJson<ProviderIntegrationTemplateCatalogEntry[]>(PROVIDER_INTEGRATION_API_ENDPOINTS.templates, options);
}

export function getProviderIntegrationTemplate(manifestId: string, options: ApiRequestOptions = {}) {
  return getJson<ProviderIntegrationManifest>(workstationProviderIntegrationTemplateEndpoint(manifestId), options);
}

export function importProviderIntegrationOpenApi(
  request: ProviderIntegrationOpenApiImportRequest,
  options: ApiRequestOptions = {}
) {
  return postJson<ProviderIntegrationOpenApiImportResult>(
    PROVIDER_INTEGRATION_API_ENDPOINTS.openApiImport,
    request,
    options
  );
}

export function saveProviderIntegrationSetup(
  request: ProviderIntegrationSetupSaveRequest,
  options: ApiRequestOptions = {}
) {
  return postJson<ProviderIntegrationSetupSaveResult>(PROVIDER_INTEGRATION_API_ENDPOINTS.setupSave, request, options);
}

export function getProviderIntegrationReadiness(
  manifestId: string,
  connectionId?: string | null,
  options: ApiRequestOptions = {}
) {
  return getJson<ProviderIntegrationActivationReadiness>(
    workstationProviderIntegrationReadinessEndpoint(manifestId, connectionId),
    options
  );
}

export function runManualCsvProviderIntegrationDryRun(
  request: ManualCsvProviderIntegrationDryRunRequest,
  options: ApiRequestOptions = {}
) {
  return postJson<ProviderIntegrationDryRunResult>(
    PROVIDER_INTEGRATION_API_ENDPOINTS.manualCsvDryRun,
    request,
    options
  );
}

export function runRestProviderIntegrationDryRun(
  request: ProviderIntegrationRestDryRunRequest,
  options: ApiRequestOptions = {}
) {
  return postJson<ProviderIntegrationDryRunResult>(PROVIDER_INTEGRATION_API_ENDPOINTS.restDryRun, request, options);
}

export function activateProviderIntegration(
  request: ProviderIntegrationActivationRequest,
  options: ApiRequestOptions = {}
) {
  return postJson<ProviderIntegrationActivationResult>(PROVIDER_INTEGRATION_API_ENDPOINTS.activate, request, options);
}

export function getProviderIntegrationConnectionMonitor(
  connectionId: string,
  recentRunLimit?: number,
  options: ApiRequestOptions = {}
) {
  return getJson<ProviderIntegrationConnectionMonitor>(
    workstationProviderIntegrationConnectionMonitorEndpoint(connectionId, recentRunLimit),
    options
  );
}

export function getProviderIntegrationConnectionSyncRuns(
  connectionId: string,
  recentRunLimit?: number,
  options: ApiRequestOptions = {}
) {
  return getJson<ProviderIntegrationSyncRunHistory>(
    workstationProviderIntegrationConnectionSyncRunsEndpoint(connectionId, recentRunLimit),
    options
  );
}

export function getProviderIntegrationConnectionSyncPlan(
  connectionId: string,
  evaluatedAt?: string | null,
  options: ApiRequestOptions = {}
) {
  return getJson<ProviderIntegrationSyncPlan>(
    workstationProviderIntegrationConnectionSyncPlanEndpoint(connectionId, evaluatedAt),
    options
  );
}

export function runDueProviderIntegrationSync(
  connectionId: string,
  request: ProviderIntegrationRunDueSyncRequest,
  options: ApiRequestOptions = {}
) {
  return postJson<ProviderIntegrationRunDueSyncResult>(
    workstationProviderIntegrationConnectionRunDueSyncEndpoint(connectionId),
    request,
    options
  );
}

export function checkProviderIntegrationSchemaDrift(
  request: ProviderIntegrationSchemaDriftCheckRequest,
  options: ApiRequestOptions = {}
) {
  return postJson<ProviderIntegrationSchemaDriftCheckResult>(
    PROVIDER_INTEGRATION_API_ENDPOINTS.schemaDriftCheck,
    request,
    options
  );
}

export function getProviderIntegrationStagingReview(
  connectionId: string,
  recentRunLimit?: number,
  options: ApiRequestOptions = {}
) {
  return getJson<ProviderIntegrationStagingReview>(
    workstationProviderIntegrationStagingReviewEndpoint(connectionId, recentRunLimit),
    options
  );
}

export function getProviderIntegrationIdentityResolution(
  connectionId: string,
  recentRunLimit?: number,
  options: ApiRequestOptions = {}
) {
  return getJson<ProviderIntegrationStagingIdentityResolutionPreview>(
    workstationProviderIntegrationIdentityResolutionEndpoint(connectionId, recentRunLimit),
    options
  );
}

export function getProviderIntegrationPromotionReadiness(
  connectionId: string,
  recentRunLimit?: number,
  options: ApiRequestOptions = {}
) {
  return getJson<ProviderIntegrationPromotionReadinessPreview>(
    workstationProviderIntegrationPromotionReadinessEndpoint(connectionId, recentRunLimit),
    options
  );
}

export function getProviderIntegrationReconciliationHandoffHistory(
  connectionId: string,
  options: ApiRequestOptions = {}
) {
  return getJson<ProviderIntegrationReconciliationHandoffHistory>(
    workstationProviderIntegrationReconciliationHandoffHistoryEndpoint(connectionId),
    options
  );
}

export function createProviderIntegrationReconciliationHandoff(
  request: ProviderIntegrationReconciliationHandoffRequest,
  options: ApiRequestOptions = {}
) {
  return postJson<ProviderIntegrationReconciliationHandoffResult>(
    PROVIDER_INTEGRATION_API_ENDPOINTS.reconciliationHandoff,
    request,
    options
  );
}

export function getProviderIntegrationQuarantineReview(
  connectionId: string,
  recentRunLimit?: number,
  options: ApiRequestOptions = {}
) {
  return getJson<ProviderIntegrationQuarantineReview>(
    workstationProviderIntegrationQuarantineReviewEndpoint(connectionId, recentRunLimit),
    options
  );
}

export function resolveProviderIntegrationQuarantineRecord(
  request: ProviderIntegrationQuarantineResolutionRequest,
  options: ApiRequestOptions = {}
) {
  return postJson<ProviderIntegrationQuarantineResolutionResult>(
    PROVIDER_INTEGRATION_API_ENDPOINTS.quarantineResolve,
    request,
    options
  );
}

export function replayProviderIntegrationQuarantineRecords(
  request: ProviderIntegrationQuarantineReplayRequest,
  options: ApiRequestOptions = {}
) {
  return postJson<ProviderIntegrationQuarantineReplayResult>(
    PROVIDER_INTEGRATION_API_ENDPOINTS.quarantineReplay,
    request,
    options
  );
}

export function removeProvider(providerId: string) {
  return postJson<{ success: boolean; message: string }>(providerRemoveEndpoint(providerId));
}

export function testProviderConnection(providerId: string) {
  return postJson<{ success: boolean; latency: string | null; message: string }>(providerTestEndpoint(providerId));
}

// --- Provider capability matrix and security-master supply surfaces ---

export function getProviderCapabilityMatrix() {
  return getJson<import("@/types").ProviderCapabilityMatrixResponse>(PROVIDER_API_ENDPOINTS.capabilityMatrix);
}

/** What works here now for one instrument type, or every type when omitted. */
export function getInstrumentCapabilityAvailability(instrumentType?: string, options: ApiRequestOptions = {}) {
  const query = instrumentType ? `?instrumentType=${encodeURIComponent(instrumentType)}` : "";
  return getJson<import("@/types").InstrumentCapabilityAvailabilityReport>(
    `${PROVIDER_API_ENDPOINTS.instrumentAvailability}${query}`, options);
}

export function getProviderCatalog(options: ApiRequestOptions = {}) {
  return getJson<import("@/types").ProviderCatalogResponse>(PROVIDER_API_ENDPOINTS.catalog, options);
}

export function getProviderRateLimits(options: ApiRequestOptions = {}) {
  return getJson<import("@/types").ProviderRateLimitsResponse>(PROVIDER_API_ENDPOINTS.rateLimits, options);
}

export function getProviderConnectionHealth(options: ApiRequestOptions = {}) {
  return getJson<import("@/types").ProviderConnectionHealthResponse>(PROVIDER_API_ENDPOINTS.health, options);
}

export function getCorporateActionInbox() {
  return getJson<import("@/types").CorporateActionInboxResponse>(SECURITY_MASTER_API_ENDPOINTS.corporateActionInbox);
}

export function getSecurityMasterCoverageDraft(symbol: string) {
  return getJson<import("@/types").SecurityMasterDraftProposal>(securityMasterCoverageDraftEndpoint(symbol));
}

export function getSecurityMasterQualityReport() {
  return getJson<import("@/types").SecurityMasterQualityReport>(SECURITY_MASTER_API_ENDPOINTS.qualityReportLatest, {
    requireCompleteResponse: true
  });
}

export function rejectCorporateActionInboxProposal(request: {
  proposalId: string;
  expectedVersion: number;
  idempotencyKey: string;
  reason: string;
}) {
  const endpoint = securityMasterCorporateActionSourceProposalRejectEndpoint(request.proposalId);
  // The server binds the actor to the authenticated session. Never submit a reviewer name.
  return postJson<{ proposal: { proposalId: string; state: string; version: number }; replayed: boolean }>(
    endpoint, { ...request, actor: "" }
  );
}

export function acceptCorporateActionInboxProposal(request: import("@/types").CorporateActionInboxAcceptRequest) {
  const endpoint = securityMasterCorporateActionSourceProposalAcceptEndpoint(request.proposalId);
  return postJson<import("@/types").CorporateActionInboxAcceptResult>(endpoint, request);
}

export function getQualityAnomalies() {
  return getJson<import("@/types").QualityAnomalyEntry[]>(QUALITY_API_ENDPOINTS.anomalies);
}

export function acknowledgeAnomaly(anomalyId: string) {
  return postJson<void>(qualityAnomalyAcknowledgeEndpoint(anomalyId));
}

export function getQualityCompleteness() {
  return getJson<Array<{ symbol: string; score: number; sampledAt: string }>>(QUALITY_API_ENDPOINTS.completeness);
}

export function getRobinhoodConnectionStatus(options: ApiRequestOptions = {}) {
  return getJson<BrokerageConnectionStatus>(brokerageConnectionStatusEndpoint("robinhood"), options);
}

export function startRobinhoodConnection(options: ApiRequestOptions = {}) {
  return postJson<BrokerageConnectionStatus>(brokerageConnectionConnectEndpoint("robinhood"), undefined, options);
}

export function revokeRobinhoodConnection(options: ApiRequestOptions = {}) {
  return deleteJson<BrokerageConnectionStatus>(brokerageConnectionEndpoint("robinhood"), options);
}

export async function getPortfolioWorkspace(options: ApiRequestOptions & { fundAccountId?: string | null } = {}) {
  const { fundAccountId, ...requestOptions } = options;
  const key = portfolioAccountKey(fundAccountId);
  const account = normalizeFundAccountGuid(key);
  if (key != null && (!account || account === "00000000-0000-0000-0000-000000000000")) {
    throw new PortfolioScopeError("Select a valid fund account before loading Portfolio.");
  }

  const path = WORKSTATION_API_ENDPOINTS.portfolio + queryString({ fundAccountId: account });
  const portfolio = await getJson<import("@/types").PortfolioWorkspaceResponse>(
    path, account ? { ...requestOptions, allowDevelopmentFallback: false } : requestOptions
  );
  // An older host may ignore the query. Only an unscoped read accepts a legacy response.
  if (!portfolio || !matchesReadAccount(portfolio.fundAccountId, account)) {
    throw new PortfolioScopeError("Portfolio data does not match the requested account scope.");
  }
  return portfolio;
}

export function getPortfolioMultiAssetCoverage(options: ApiRequestOptions = {}) {
  return getJson<MultiAssetCoverageSummary>(WORKSTATION_API_ENDPOINTS.portfolioMultiAssetCoverage, options);
}

export function getAssetOperations(securityId: string, options: ApiRequestOptions = {}) {
  return getJson<AssetOperationsDetail>(workstationAssetOperationsEndpoint(securityId), options);
}

export function getAlpacaConnectionStatus(options: ApiRequestOptions = {}) {
  return getJson<BrokerageConnectionStatus>(brokerageConnectionStatusEndpoint("alpaca"), options);
}

export function getProviderConnections(options: ProviderCredentialRequestOptions = {}) {
  return getJson<ProviderConnectionRow[]>(providerConnectionScopeEndpoint(PROVIDER_API_ENDPOINTS.connections, options.connectionId), options);
}

type ReadinessWireStatus = ProviderReadinessStatus | number;
type ReadinessEvidenceWire = Omit<ProviderReadinessEvidence, "status" | "kind"> & {
  status: ReadinessWireStatus;
  kind: ProviderReadinessEvidenceKind | number;
};
type ReadinessRowWire = Omit<ProviderReadinessRow, "status" | "evidence"> & { status: ReadinessWireStatus; evidence: ReadinessEvidenceWire[] };
type ReadinessSummaryWire = Omit<ProviderReadinessSummary, "status" | "providers"> & { status: ReadinessWireStatus; providers: ReadinessRowWire[] };
const readinessStatuses: readonly ProviderReadinessStatus[] = ["Ready", "Review", "Degraded", "Blocked", "Unknown"];
const readinessEvidenceKinds: readonly ProviderReadinessEvidenceKind[] = ["Credential", "Connection", "Validation", "Degradation", "Plaid", "Routing"];

export async function getProviderReadiness(options: ApiRequestOptions = {}): Promise<ProviderReadinessSummary> {
  const result = await getJson<ReadinessSummaryWire>(PROVIDER_API_ENDPOINTS.readiness, options);
  const status = (value: ReadinessWireStatus) => typeof value === "number" ? readinessStatuses[value] ?? "Unknown" : value;
  return {
    ...result,
    status: status(result.status),
    providers: result.providers.map(provider => ({ ...provider, status: status(provider.status),
      evidence: provider.evidence.map(item => ({ ...item, status: status(item.status),
        kind: typeof item.kind === "number" ? readinessEvidenceKinds[item.kind] ?? "Unknown" : item.kind
      }))
    }))
  };
}

export function putProviderCredentials(
  providerId: string,
  request: ProviderCredentialUpsertRequest,
  options: ProviderCredentialRequestOptions = {}
) {
  return putJson<ProviderCredentialMutationResult>(providerConnectionScopeEndpoint(providerCredentialEndpoint(providerId), options.connectionId), request, options);
}

export function verifyProviderConnection(providerId: string, options: ProviderCredentialRequestOptions = {}) {
  return postJson<ProviderCredentialVerificationResult>(providerConnectionScopeEndpoint(providerVerifyEndpoint(providerId), options.connectionId), undefined, options);
}

export function verifyDraftProviderConnection(providerId: string, credentials: Record<string, string>,
  environment?: string | null, options: ProviderCredentialRequestOptions = {}) {
  return postJson<ProviderCredentialDraftResult>(
    providerConnectionScopeEndpoint(`${providerVerifyEndpoint(providerId)}-draft`, options.connectionId),
    { credentials, environment },
    { ...options, allowDevelopmentFallback: false }
  );
}

export interface DeclaredProviderCapabilities {
  supportsMarketDepth?: boolean;
  maxDepthLevels?: number | null;
  supportsAdjustedPrices?: boolean;
  supportsHistoricalTrades?: boolean;
  supportsHistoricalQuotes?: boolean;
  supportsIntraday?: boolean;
}

export function getProviderDeclaredCapabilities(options: ApiRequestOptions = {}) {
  return getJson<{ providers: { id: string; capabilities: DeclaredProviderCapabilities }[] }>(
    "/api/providers/capabilities",
    { ...options, allowDevelopmentFallback: false }
  );
}

export function deleteProviderCredentials(providerId: string, options: ProviderCredentialRequestOptions = {}) {
  return deleteJson<ProviderCredentialMutationResult>(providerConnectionScopeEndpoint(providerCredentialEndpoint(providerId), options.connectionId), options);
}

export function connectAlpacaConnection(
  request: AlpacaBrokerageConnectionRequest,
  options: ApiRequestOptions = {}
) {
  return postJson<BrokerageConnectionStatus>(brokerageConnectionConnectEndpoint("alpaca"), request, options);
}

export function revokeAlpacaConnection(options: ApiRequestOptions = {}) {
  return deleteJson<BrokerageConnectionStatus>(brokerageConnectionEndpoint("alpaca"), options);
}

export function getBrokerageHouseholdPortfolio(
  provider = "alpaca",
  options: ApiRequestOptions & { fundAccountId?: string | null } = {}
) {
  return getJson<BrokerageHouseholdPortfolio>(portfolioHouseholdEndpoint(provider, options.fundAccountId), options);
}

export function getPortfolioAggregate() {
  return getJson<unknown>(PORTFOLIO_API_ENDPOINTS.aggregate);
}

export function getPortfolioExposure() {
  return getJson<unknown>(PORTFOLIO_API_ENDPOINTS.exposure);
}

export function getPortfolioSymbolExposure(symbol: string) {
  return getJson<NetSymbolPosition>(portfolioSymbolExposureEndpoint(symbol));
}
