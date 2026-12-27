import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { postJsonDocument } from "@/lib/api/http-client";
import type {
  AlmFinancingCheck, AlmLiabilityCsvImportRequest, AlmLiabilityCsvImportResult, AssetLiabilityAlternativesRequest, AssetLiabilityAlternativesResult, AssetLiabilityAlternativesRunSummary, AssetLiabilityAnalysisRequest, AssetLiabilityAnalysisResult, AssetLiabilityDedicationRequest, AssetLiabilityDedicationResult,
  AssetLiabilityDedicationRunSummary, AssetLiabilityRunComparison, AssetLiabilityRunSummary
} from "@/types/asset-liability.types";

const almPath = (bookId: string, accountId: string) =>
  `/api/ledger/books/${encodeURIComponent(bookId)}/accounts/${encodeURIComponent(accountId)}/asset-liability`;

type AnalysisInput = Omit<AssetLiabilityAnalysisRequest, "arrangementDefinition"> & {
  arrangementDefinition?: AssetLiabilityAnalysisRequest["arrangementDefinition"] | string;
};

export async function analyzeAccountAssetLiability(bookId: string, accountId: string, request: AnalysisInput, options: ApiRequestOptions = {}) {
  const { arrangementDefinition, ...otherInputs } = request;
  const path = almPath(bookId, accountId);
  const liveOptions = { ...options, allowDevelopmentFallback: false };
  if (typeof arrangementDefinition !== "string")
    return apiPostJson<AssetLiabilityAnalysisResult>(path, request, liveOptions);

  let parsed: unknown;
  try { parsed = JSON.parse(arrangementDefinition); } catch { throw new Error("Enter a valid arrangement definition JSON object."); }
  if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed))
    throw new Error("Enter a valid arrangement definition JSON object.");
  // JavaScript numbers cannot round-trip all .NET decimal values. Send the validated source as written.
  const body = JSON.stringify(otherInputs);
  return postJsonDocument<AssetLiabilityAnalysisResult>(path,
    body.slice(0, -1) + ',"arrangementDefinition":' + arrangementDefinition + "}", liveOptions);
}
export function listAccountAssetLiabilityRuns(bookId: string, accountId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<AssetLiabilityRunSummary[]>(almPath(bookId, accountId), { ...options, allowDevelopmentFallback: false });
}
export function loadAccountAssetLiabilityRun(bookId: string, accountId: string, runId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<{ request: AssetLiabilityAnalysisRequest; result: AssetLiabilityAnalysisResult }>(`${almPath(bookId, accountId)}/${encodeURIComponent(runId)}`, { ...options, allowDevelopmentFallback: false });
}
export function compareAccountAssetLiabilityRuns(bookId: string, accountId: string, runId: string, otherRunId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<AssetLiabilityRunComparison>(`${almPath(bookId, accountId)}/${encodeURIComponent(runId)}/compare/${encodeURIComponent(otherRunId)}`, { ...options, allowDevelopmentFallback: false });
}

const dedicationPath = (bookId: string, accountId: string) =>
  `/api/ledger/books/${encodeURIComponent(bookId)}/accounts/${encodeURIComponent(accountId)}/asset-liability-dedication`;

/** Solves and retains a dedicated funding proposal. The proposal is analytical and never becomes an order. */
export function proposeAccountDedication(bookId: string, accountId: string, request: AssetLiabilityDedicationRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<AssetLiabilityDedicationResult>(dedicationPath(bookId, accountId), request, { ...options, allowDevelopmentFallback: false });
}
export function listAccountDedications(bookId: string, accountId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<AssetLiabilityDedicationRunSummary[]>(dedicationPath(bookId, accountId), { ...options, allowDevelopmentFallback: false });
}
export function loadAccountDedication(bookId: string, accountId: string, runId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<{ request: AssetLiabilityDedicationRequest; result: AssetLiabilityDedicationResult }>(`${dedicationPath(bookId, accountId)}/${encodeURIComponent(runId)}`, { ...options, allowDevelopmentFallback: false });
}

const alternativesPath = (bookId: string, accountId: string) =>
  `/api/ledger/books/${encodeURIComponent(bookId)}/accounts/${encodeURIComponent(accountId)}/asset-liability-alternatives`;

/** Evaluates and retains hypothetical portfolio alternatives against one retained run. Nothing becomes an order. */
export function evaluateAccountAlternatives(bookId: string, accountId: string, request: AssetLiabilityAlternativesRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<AssetLiabilityAlternativesResult>(alternativesPath(bookId, accountId), request, { ...options, allowDevelopmentFallback: false });
}
export function listAccountAlternatives(bookId: string, accountId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<AssetLiabilityAlternativesRunSummary[]>(alternativesPath(bookId, accountId), { ...options, allowDevelopmentFallback: false });
}
export function loadAccountAlternatives(bookId: string, accountId: string, runId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<{ request: AssetLiabilityAlternativesRequest; result: AssetLiabilityAlternativesResult }>(`${alternativesPath(bookId, accountId)}/${encodeURIComponent(runId)}`, { ...options, allowDevelopmentFallback: false });
}

/** Reads a liability CSV into a profile and checks it against recorded obligations. Nothing is retained. */
export function readLiabilityProfileCsv(bookId: string, accountId: string, request: AlmLiabilityCsvImportRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<AlmLiabilityCsvImportResult>(`${almPath(bookId, accountId)}-profile-import`, request, { ...options, allowDevelopmentFallback: false });
}
/** Compares a retained run's liabilities with the obligations the current user can read now. */
export function checkAssetLiabilityFinancing(bookId: string, accountId: string, runId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<AlmFinancingCheck>(`${almPath(bookId, accountId)}/${encodeURIComponent(runId)}/financing-check`, { ...options, allowDevelopmentFallback: false });
}
