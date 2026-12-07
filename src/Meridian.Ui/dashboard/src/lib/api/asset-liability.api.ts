import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import type {
  AssetLiabilityAnalysisRequest, AssetLiabilityAnalysisResult, AssetLiabilityRunComparison, AssetLiabilityRunSummary
} from "@/types/asset-liability.types";

const almPath = (bookId: string, accountId: string) =>
  `/api/ledger/books/${encodeURIComponent(bookId)}/accounts/${encodeURIComponent(accountId)}/asset-liability`;

export function analyzeAccountAssetLiability(bookId: string, accountId: string, request: AssetLiabilityAnalysisRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<AssetLiabilityAnalysisResult>(almPath(bookId, accountId), request, { ...options, allowDevelopmentFallback: false });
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
