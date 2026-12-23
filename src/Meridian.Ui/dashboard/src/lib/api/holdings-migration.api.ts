// Client for file-based holdings migration (/api/portfolio/holdings-migrations). Profiles, stages and
// reconciliations are retained evidence, so reads never fall back to development fixtures. Only
// `acceptHoldingsMigrationStage` has effects: it runs the governed account import.
import { apiGetBlob, apiGetJson, apiPostFileBody, apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import {
  holdingsMigrationProfileEndpoint,
  holdingsMigrationReconciliationEndpoint,
  holdingsMigrationRunHoldingsExportEndpoint,
  holdingsMigrationStageAcceptEndpoint,
  holdingsMigrationStageEndpoint,
  holdingsMigrationStageHoldingsExportEndpoint,
  holdingsMigrationStageRejectionsCsvEndpoint,
  holdingsMigrationStageUploadEndpoint,
  portfolioImportRunEndpoint,
  type ExchangeIdentityBasis
} from "@/lib/workstation-endpoints";

export type { ExchangeIdentityBasis };

/** The canonical v1 profile the server always provides; it maps the Meridian holdings-snapshot columns. */
export const CANONICAL_HOLDINGS_PROFILE_ID = "meridian-holdings-snapshot-v1";

/** Mirrors HoldingsSnapshotStager.MaxSourceBytes. */
export const HOLDINGS_MIGRATION_MAX_SOURCE_BYTES = 16 * 1024 * 1024;

export interface HoldingsMigrationProfile {
  profileId: string;
  sourceSystem: string;
  columns: Record<string, string>;
  dateFormat?: string;
  decimalConvention?: "Point" | "Comma";
  quantityConvention?: "Signed" | "UnsignedWithSide";
  constants?: Record<string, string> | null;
  recordTypeValues?: Record<string, string> | null;
  sideValues?: Record<string, string> | null;
  delimiter?: string;
}

export interface HoldingsMigrationProfileRecord {
  profile: HoldingsMigrationProfile;
  revision: number;
  profileHash: string;
  savedBy: string;
  savedAtUtc: string;
}

export type HoldingsRowDisposition = "Accepted" | "Rejected" | "Duplicate";
export type HoldingsRecordType = "Position" | "Cash";
export type HoldingsStageStatus = "Ready" | "Blocked";

export interface HoldingsDiagnostic {
  rowNumber: number | null;
  field: string | null;
  code: string;
  severity: "Blocking" | "Warning";
  message: string;
}

export interface StagedHoldingRow {
  rowNumber: number;
  disposition: HoldingsRowDisposition;
  recordType: HoldingsRecordType | null;
  accountId: string | null;
  asOfDate: string | null;
  instrumentIdType: string | null;
  instrumentId: string | null;
  assetClass: string | null;
  quantity: number | null;
  currency: string | null;
  costBasisPerUnit: number | null;
  marketValue: number | null;
  amount: number | null;
  sourceRecordId: string | null;
  sourceValues: string[];
}

export interface HoldingsCurrencyTotals {
  currency: string;
  cashRecords: number;
  cashBalance: number | null;
  positionRecords: number;
  knownCostBasisTotal: number;
  unknownCostBasisCount: number;
  knownMarketValueTotal: number;
  unknownMarketValueCount: number;
}

export interface HoldingsInstrumentTotal {
  instrumentKey: string;
  instrumentIdType: string;
  instrumentId: string;
  currency: string;
  quantity: number;
  costBasisTotal: number | null;
  marketValue: number | null;
}

export interface HoldingsControlTotals {
  positionRecords: number;
  cashRecords: number;
  currencies: HoldingsCurrencyTotals[];
  instruments: HoldingsInstrumentTotal[];
}

export interface HoldingsMigrationStage {
  stageId: string;
  stageHash: string;
  tenantId: string;
  companyId: string;
  schemaId: string;
  schemaVersion: number;
  profileId: string;
  profileRevision: number;
  profileHash: string;
  sourceSystem: string;
  sourceFileName: string;
  sourceContentHash: string;
  sourceBytes: number;
  accountId: string | null;
  asOfDate: string | null;
  stagedBy: string;
  stagedAtUtc: string;
  status: HoldingsStageStatus;
  historyClaim: string;
  sourceHeaders: string[];
  unmappedColumns: string[];
  profileConstantFields: string[];
  rows: StagedHoldingRow[];
  diagnostics: HoldingsDiagnostic[];
  controlTotals: HoldingsControlTotals;
  openingBalanceBlockers: string[];
  evidenceHash?: string | null;
}

export interface HoldingsMigrationAcceptRequest {
  runId: string;
  expectedStageHash: string;
  financialAccountId: string;
  ledgerBookId: string;
  periodId: string;
  prepareOpeningBalances: boolean;
  subscribeTrades: boolean;
  subscribeDepth: boolean;
  createWatchlist: boolean;
}

export type PortfolioImportRunStatus = "Running" | "Succeeded" | "Partial" | "Failed";

/** The governed account-import run an acceptance produced. Only the fields the workflow reads are typed. */
export interface PortfolioImportRun {
  request: {
    runId: string;
    broker: string;
    prepareOpeningBalances: boolean;
    scope: { financialAccountId: string; ledgerBookId: string; periodId: string; effectiveDate: string };
    fileSource?: { stageId: string; stageHash: string; profileId: string; profileRevision: number } | null;
  };
  commandHash: string;
  status: PortfolioImportRunStatus;
  startedAtUtc: string;
  updatedAtUtc: string;
  snapshotHash?: string | null;
  openingJournalEntryId?: string | null;
  error?: string | null;
  plannedSymbols?: string[] | null;
}

export type HoldingsReconciliationStatus = "Reconciled" | "Breaks" | "NotComparable";

export interface HoldingsQuantityBreak {
  instrumentKey: string;
  sourceQuantity: number | null;
  destinationQuantity: number | null;
  difference: number | null;
  /** Present when instruments were matched through the Security Master. */
  sourceKeys?: string[];
  /** Why the quantities could not be compared. */
  note?: string;
}

export type ExchangeIdentityStatus = "Resolved" | "AssumedFromCurrentRecord" | "Ambiguous" | "NotFound" | "Unsupported";

/** How one source identifier was matched over the dates it was observed on. */
export interface ExchangeIdentityLine {
  identifierType: string;
  identifier: string;
  firstDate: string;
  lastDate: string;
  status: ExchangeIdentityStatus;
  securityId: string | null;
  candidateSecurityIds: string[];
}

export interface HoldingsMonetaryBreak {
  currency: string;
  measure: string;
  source: number | null;
  destination: number | null;
  difference: number | null;
  note: string;
}

export interface HoldingsReconciliationReport {
  sourceLabel: string;
  destinationLabel: string;
  sourceAsOfDate: string | null;
  destinationAsOfDate: string | null;
  status: HoldingsReconciliationStatus;
  recordCountsMatch: boolean;
  matchedInstruments: number;
  quantityBreaks: HoldingsQuantityBreak[];
  monetaryBreaks: HoldingsMonetaryBreak[];
  notes: string[];
  identities: ExchangeIdentityLine[];
}

const evidenceRead = { allowDevelopmentFallback: false } as const;

export function getHoldingsMigrationProfile(profileId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<HoldingsMigrationProfileRecord>(holdingsMigrationProfileEndpoint(profileId), { ...options, ...evidenceRead });
}

/** Stages one file. Restaging identical bytes through the same profile revision returns the retained stage. */
export function stageHoldingsMigrationFile(profileId: string, file: File, options: ApiRequestOptions = {}) {
  return apiPostFileBody<HoldingsMigrationStage>(holdingsMigrationStageUploadEndpoint(profileId, file.name), file, options);
}

export function getHoldingsMigrationStage(stageId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<HoldingsMigrationStage>(holdingsMigrationStageEndpoint(stageId), { ...options, ...evidenceRead });
}

export function downloadHoldingsMigrationRejections(stageId: string, options: ApiRequestOptions = {}) {
  return apiGetBlob(holdingsMigrationStageRejectionsCsvEndpoint(stageId), options);
}

export function downloadHoldingsMigrationStageHoldings(stageId: string, format: "csv" | "xlsx", options: ApiRequestOptions = {}) {
  return apiGetBlob(holdingsMigrationStageHoldingsExportEndpoint(stageId, format), options);
}

export function downloadHoldingsMigrationRunHoldings(runId: string, format: "csv" | "xlsx", options: ApiRequestOptions = {}) {
  return apiGetBlob(holdingsMigrationRunHoldingsExportEndpoint(runId, format), options);
}

/** Runs the governed account import for exactly the previewed stage hash. The one call here with effects. */
export function acceptHoldingsMigrationStage(stageId: string, request: HoldingsMigrationAcceptRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<PortfolioImportRun>(holdingsMigrationStageAcceptEndpoint(stageId), request, options);
}

export function getPortfolioImportRun(runId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<PortfolioImportRun>(portfolioImportRunEndpoint(runId), { ...options, ...evidenceRead });
}

export function reconcileHoldingsMigration(
  query: { sourceStageId: string; destinationStageId?: string | null; destinationRunId?: string | null; identityBasis?: ExchangeIdentityBasis },
  options: ApiRequestOptions = {}
) {
  return apiGetJson<HoldingsReconciliationReport>(holdingsMigrationReconciliationEndpoint(query), { ...options, ...evidenceRead });
}
