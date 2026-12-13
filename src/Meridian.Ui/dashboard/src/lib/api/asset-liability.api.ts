import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { postJsonDocument } from "@/lib/api/http-client";
import type {
  AssetLiabilityAnalysisRequest, AssetLiabilityAnalysisResult, AssetLiabilityRunComparison, AssetLiabilityRunSummary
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
