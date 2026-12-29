// Security Master search, corporate action, trading parameter, and conflict endpoints.
// Re-exported through @/lib/api.
import type { BulkResolveSecurityMasterConflictsRequest, BulkResolveSecurityMasterConflictsResult, CorporateAction, InstrumentPassport, StatementRunException, StatementRunSummary, ResolveConflictRequest, OperatorOverridesDto, OperatorOverridesPatchRequest, SecurityIdentityDrillIn, SecurityMasterConflict, SecurityMasterEntry, SecurityMasterTrustSnapshot, TradingParameters } from "@/types";
import { securityIdentifierChangeEndpoint, securityLifecycleEndpoint } from "@/lib/workstation-endpoints";
import { RECONCILIATION_API_ENDPOINTS, SECURITY_MASTER_API_ENDPOINTS, reconciliationRunEndpoint, reconciliationStatementExceptionsEndpoint, reconciliationStatementRunEndpoint, reconciliationStatementRunsEndpoint, securityMasterAliasUpsertEndpoint, securityMasterAmendEndpoint, securityMasterConflictsEndpoint, securityMasterConflictResolveEndpoint, securityMasterCorporateActionsEndpoint, securityMasterEntryEndpoint, securityMasterOperatorOverridesEndpoint, securityMasterTradingParametersEndpoint, workstationSecurityMasterEconomicDefinitionEndpoint, workstationSecurityMasterEntryEndpoint, workstationSecurityMasterHistoryEndpoint, workstationSecurityMasterIdentityEndpoint, workstationSecurityMasterInstrumentPassportEndpoint, workstationSecurityMasterSearchEndpoint, workstationSecurityMasterTrustSnapshotEndpoint } from "@/lib/workstation-endpoints";
import { getDevelopmentSearchFallback, getJson, patchJson, postJson, type ApiRequestOptions } from "@/lib/api/http-client";

// --- Security Master search ---

export interface SecuritySearchOptions extends ApiRequestOptions {
  assetClass?: string;
  skip?: number;
}

/** A blank query browses every security that passes the filters, by display name; `skip` reads later pages. */
export async function searchSecurities(query: string, take = 25, activeOnly = true, { assetClass, skip, ...options }: SecuritySearchOptions = {}) {
  const path = workstationSecurityMasterSearchEndpoint({ query, take, activeOnly, assetClass, skip: skip || undefined });
  const results = await getJson<SecurityMasterEntry[]>(path, options);

  if (import.meta.env.DEV && options.allowDevelopmentFallback !== false && results.length === 0 && query.trim() && !assetClass && !skip) {
    const fixtureResults = await getDevelopmentSearchFallback(query, take, activeOnly);
    if (fixtureResults && fixtureResults.length > 0) {
      return fixtureResults;
    }
  }

  return results;
}

export function getSecurityDetail(securityId: string, options: ApiRequestOptions = {}) {
  return getJson<SecurityMasterEntry>(workstationSecurityMasterEntryEndpoint(securityId), options);
}

export function getSecurityIdentity(securityId: string, options: ApiRequestOptions = {}) {
  return getJson<SecurityIdentityDrillIn>(workstationSecurityMasterIdentityEndpoint(securityId), options);
}

export function getSecurityHistory(securityId: string) {
  return getJson<unknown>(workstationSecurityMasterHistoryEndpoint(securityId));
}

export function getSecurityEconomicDefinition(securityId: string) {
  return getJson<unknown>(workstationSecurityMasterEconomicDefinitionEndpoint(securityId));
}

type SecurityReadOptions = ApiRequestOptions & { fundProfileId?: string | null };

export function getSecurityTrustSnapshot(securityId: string, options: SecurityReadOptions = {}) {
  return getJson<SecurityMasterTrustSnapshot>(workstationSecurityMasterTrustSnapshotEndpoint(securityId, options.fundProfileId), options);
}

export function getSecurityInstrumentPassport(securityId: string, options: SecurityReadOptions = {}) {
  return getJson<InstrumentPassport>(workstationSecurityMasterInstrumentPassportEndpoint(securityId, options.fundProfileId), options);
}

export function createSecurityMasterEntry(request: Record<string, unknown>) {
  return postJson<SecurityMasterEntry>(securityMasterEntryEndpoint(), request);
}

export function amendSecurityMasterEntry(request: Record<string, unknown>) {
  return postJson<SecurityMasterEntry>(securityMasterAmendEndpoint(), request);
}

export function upsertSecurityAlias(request: Record<string, unknown>) {
  return postJson<Record<string, unknown>>(securityMasterAliasUpsertEndpoint(), request);
}

// --- Security Master corporate actions and trading parameters ---

export function getCorporateActions(securityId: string, options: ApiRequestOptions = {}) {
  return getJson<CorporateAction[]>(securityMasterCorporateActionsEndpoint(securityId), options);
}

export function getTradingParameters(securityId: string, options: ApiRequestOptions = {}) {
  return getJson<TradingParameters>(securityMasterTradingParametersEndpoint(securityId), options);
}

export function getOperatorOverrides(securityId: string) {
  return getJson<OperatorOverridesDto>(securityMasterOperatorOverridesEndpoint(securityId));
}

export function patchOperatorOverrides(securityId: string, request: OperatorOverridesPatchRequest) {
  return patchJson<OperatorOverridesDto>(securityMasterOperatorOverridesEndpoint(securityId), request);
}

// --- Security Master conflicts ---

export function getSecurityConflicts(options: ApiRequestOptions = {}) {
  return getJson<SecurityMasterConflict[]>(securityMasterConflictsEndpoint(), options);
}

export function resolveSecurityConflict(request: ResolveConflictRequest, options: ApiRequestOptions = {}) {
  return postJson<SecurityMasterConflict>(
    securityMasterConflictResolveEndpoint(request.conflictId),
    request,
    options
  );
}

export function bulkResolveSecurityConflicts(request: BulkResolveSecurityMasterConflictsRequest, options: ApiRequestOptions = {}) {
  return postJson<BulkResolveSecurityMasterConflictsResult>(SECURITY_MASTER_API_ENDPOINTS.workstationConflictsBulkResolve, request, options);
}

export function runReconciliation(request: Record<string, unknown>) {
  return postJson<unknown>(RECONCILIATION_API_ENDPOINTS.runs, request);
}

export function getReconciliationRun(reconciliationRunId: string) {
  return getJson<unknown>(reconciliationRunEndpoint(reconciliationRunId));
}

export function getReconciliationStatementRuns(options: ApiRequestOptions = {}) {
  return getJson<StatementRunSummary[]>(reconciliationStatementRunsEndpoint(), options);
}

export function getReconciliationStatementRun(runId: string, options: ApiRequestOptions = {}) {
  return getJson<StatementRunSummary>(reconciliationStatementRunEndpoint(runId), options);
}

export function getReconciliationStatementExceptions(options: ApiRequestOptions = {}) {
  return getJson<StatementRunException[]>(reconciliationStatementExceptionsEndpoint(), options);
}

export const getStatementRuns = getReconciliationStatementRuns;

export const getStatementRun = getReconciliationStatementRun;

export const getStatementRunExceptions = getReconciliationStatementExceptions;

export type LifecycleDraft = {
  securityId: string; expectedVersion: number; reason: string; fundProfileId?: string | null;
  conflictId?: string; otherSecurityId?: string; otherVersion?: number;
} & (
  | { action: "Merge"; survivorSecurityId: string; survivorVersion: number }
  | { action: "EndIdentifier"; identifierKind: string; identifierValue: string; provider: string | null }
  | { action: "Retire" | "Restore" }
);

export function proposeSecurityLifecycle(request: LifecycleDraft) {
  return postJson<{ securityId: string; revisionId: string; state: string }>(securityLifecycleEndpoint(request.securityId), request);
}

export function proposeSecurityIdentifierChange(request: {
  securityId: string;
  expectedVersion: number;
  kind: string;
  oldValue: string;
  newValue: string;
  provider: string | null;
  effectiveAt: string;
  evidenceReference: string;
  justification: string;
  fundProfileId?: string | null;
}) {
  return postJson<{ securityId: string; revisionId: string; state: string }>(securityIdentifierChangeEndpoint(request.securityId), request);
}
