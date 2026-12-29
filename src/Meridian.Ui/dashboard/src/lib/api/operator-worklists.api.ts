// Client for the signed-in operator's saved inbox worklists. Definitions are personal preferences;
// results are always computed by the host over the caller's permission-filtered inbox, so reads
// never fall back to development fixtures.
import { ApiError } from "@/lib/api-errors";
import { apiGetJson, apiPostJson, apiPutJson, deleteJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  OperatorWorklist,
  OperatorWorklistCatalog,
  OperatorWorklistCriteria,
  OperatorWorklistProblem,
  OperatorWorklistResult,
  OperatorWorklistSaveRequest
} from "@/types/operator-worklists";

function withAccount(path: string, fundAccountId?: string | null) {
  return fundAccountId ? `${path}?fundAccountId=${encodeURIComponent(fundAccountId)}` : path;
}

function worklistPath(route: string, worklistId: string) {
  return route.replace("{worklistId}", encodeURIComponent(worklistId));
}

export function getOperatorWorklists(options: ApiRequestOptions = {}) {
  return apiGetJson<OperatorWorklistCatalog>(UI_API_ROUTES.WorkstationOperatorWorklists,
    { ...options, allowDevelopmentFallback: false });
}

export function createOperatorWorklist(request: OperatorWorklistSaveRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<OperatorWorklist>(UI_API_ROUTES.WorkstationOperatorWorklists, request, options);
}

export function updateOperatorWorklist(worklistId: string, request: OperatorWorklistSaveRequest, options: ApiRequestOptions = {}) {
  return apiPutJson<OperatorWorklist>(worklistPath(UI_API_ROUTES.WorkstationOperatorWorklistById, worklistId), request, options);
}

export function deleteOperatorWorklist(worklistId: string, expectedRevision: number, options: ApiRequestOptions = {}) {
  const path = `${worklistPath(UI_API_ROUTES.WorkstationOperatorWorklistById, worklistId)}?expectedRevision=${expectedRevision}`;
  return deleteJson<null>(path, options);
}

export function getOperatorWorklistItems(worklistId: string, fundAccountId?: string | null, options: ApiRequestOptions = {}) {
  return apiGetJson<OperatorWorklistResult>(
    withAccount(worklistPath(UI_API_ROUTES.WorkstationOperatorWorklistItems, worklistId), fundAccountId),
    { ...options, allowDevelopmentFallback: false });
}

export function previewOperatorWorklist(criteria: OperatorWorklistCriteria, fundAccountId?: string | null, options: ApiRequestOptions = {}) {
  return apiPostJson<OperatorWorklistResult>(
    withAccount(UI_API_ROUTES.WorkstationOperatorWorklistPreview, fundAccountId), { criteria }, options);
}

/** The host's refusal (`stale_revision`, `duplicate_name`, `invalid_criteria`, ...), when the error carries one. */
export function operatorWorklistProblem(error: unknown): OperatorWorklistProblem | null {
  if (!(error instanceof ApiError) || !error.responseBody) return null;
  try {
    const body = JSON.parse(error.responseBody) as Partial<OperatorWorklistProblem>;
    return typeof body.code === "string" && typeof body.message === "string"
      ? { code: body.code, message: body.message, currentRevision: body.currentRevision ?? null }
      : null;
  } catch {
    return null;
  }
}
