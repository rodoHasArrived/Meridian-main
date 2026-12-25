// Client for the signed-in operator's investigations on the host. Reads never fall back to
// development fixtures: an investigation either comes from the host or from this browser.
import { ApiError } from "@/lib/api-errors";
import { apiGetJson, apiPostJson, apiPutJson, deleteJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { AmountPassportIdentity } from "@/types/amount-passport";
import type { HostInvestigation, InvestigationFreshness, InvestigationProblem } from "@/types/investigations";

function investigationPath(route: string, investigationId: string) {
  return route.replace("{investigationId}", encodeURIComponent(investigationId));
}

export function listInvestigations(options: ApiRequestOptions = {}) {
  return apiGetJson<HostInvestigation[]>(UI_API_ROUTES.WorkstationInvestigations, { ...options, allowDevelopmentFallback: false });
}

export function createInvestigation(question: string, firstPage: { route: string; label: string } | null, options: ApiRequestOptions = {}) {
  return apiPostJson<HostInvestigation>(UI_API_ROUTES.WorkstationInvestigations, { question, firstPage }, options);
}

export function updateInvestigation(
  investigationId: string,
  request: { expectedRevision: number; question?: string | null; notes?: string | null },
  options: ApiRequestOptions = {}
) {
  return apiPutJson<HostInvestigation>(investigationPath(UI_API_ROUTES.WorkstationInvestigationById, investigationId), request, options);
}

export function deleteInvestigationOnHost(investigationId: string, expectedRevision: number, options: ApiRequestOptions = {}) {
  return deleteJson<null>(
    `${investigationPath(UI_API_ROUTES.WorkstationInvestigationById, investigationId)}?expectedRevision=${expectedRevision}`, options);
}

export function addInvestigationPageOnHost(
  investigationId: string,
  expectedRevision: number,
  page: { route: string; label: string },
  options: ApiRequestOptions = {}
) {
  return apiPostJson<HostInvestigation>(investigationPath(UI_API_ROUTES.WorkstationInvestigationPages, investigationId),
    { expectedRevision, ...page }, options);
}

export function removeInvestigationPageOnHost(investigationId: string, expectedRevision: number, route: string, options: ApiRequestOptions = {}) {
  const query = new URLSearchParams({ route, expectedRevision: String(expectedRevision) });
  return deleteJson<HostInvestigation>(`${investigationPath(UI_API_ROUTES.WorkstationInvestigationPages, investigationId)}?${query}`, options);
}

/** The host reads the amount at this address itself; the browser never states a value to keep. */
export function addInvestigationFigureOnHost(investigationId: string, expectedRevision: number, source: AmountPassportIdentity, options: ApiRequestOptions = {}) {
  return apiPostJson<HostInvestigation>(investigationPath(UI_API_ROUTES.WorkstationInvestigationFigures, investigationId),
    { expectedRevision, source }, options);
}

export function removeInvestigationFigureOnHost(investigationId: string, expectedRevision: number, figureId: string, options: ApiRequestOptions = {}) {
  const query = new URLSearchParams({ figureId, expectedRevision: String(expectedRevision) });
  return deleteJson<HostInvestigation>(`${investigationPath(UI_API_ROUTES.WorkstationInvestigationFigures, investigationId)}?${query}`, options);
}

export function getInvestigationFreshness(investigationId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<InvestigationFreshness>(investigationPath(UI_API_ROUTES.WorkstationInvestigationFreshness, investigationId),
    { ...options, allowDevelopmentFallback: false });
}

/** The host's refusal (`stale_revision`, `limit_reached`, `already_present`, ...), when the error carries one. */
export function investigationProblem(error: unknown): InvestigationProblem | null {
  if (!(error instanceof ApiError) || !error.responseBody) return null;
  try {
    const body = JSON.parse(error.responseBody) as Partial<InvestigationProblem>;
    return typeof body.code === "string" && typeof body.message === "string"
      ? { code: body.code, message: body.message, currentRevision: body.currentRevision ?? null }
      : null;
  } catch {
    return null;
  }
}

/** True when this host does not offer investigations, so the browser keeps them locally instead. */
export function isInvestigationsUnsupported(error: unknown): boolean {
  return error instanceof ApiError && (error.status === 501 || error.status === 404 || error.status === 405);
}
