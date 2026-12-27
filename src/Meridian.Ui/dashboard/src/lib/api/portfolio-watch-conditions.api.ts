// Client for saved portfolio watch conditions. Evaluations measure financial exposure, so reads never
// fall back to development fixtures.
import { ApiError } from "@/lib/api-errors";
import { apiGetJson, apiPostJson, apiPutJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  ArchivePortfolioWatchConditionRequest,
  CreatePortfolioWatchConditionRequest,
  PortfolioWatchCondition,
  PortfolioWatchConditionCatalog,
  PortfolioWatchConditionPreview,
  PortfolioWatchEvaluationRun,
  PreviewPortfolioWatchConditionRequest,
  RestorePortfolioWatchConditionRequest,
  RevisePortfolioWatchConditionRequest
} from "@/types/portfolio-watch-conditions";

function conditionRoute(template: string, conditionId: string) {
  return template.replace("{conditionId}", encodeURIComponent(conditionId));
}

export function getPortfolioWatchConditions(options: ApiRequestOptions = {}) {
  return apiGetJson<PortfolioWatchConditionCatalog>(UI_API_ROUTES.PortfolioWatchConditions,
    { ...options, allowDevelopmentFallback: false });
}

export function createPortfolioWatchCondition(request: CreatePortfolioWatchConditionRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<PortfolioWatchCondition>(UI_API_ROUTES.PortfolioWatchConditions, request, options);
}

export function revisePortfolioWatchCondition(
  conditionId: string, request: RevisePortfolioWatchConditionRequest, options: ApiRequestOptions = {}) {
  return apiPutJson<PortfolioWatchCondition>(conditionRoute(UI_API_ROUTES.PortfolioWatchConditionById, conditionId), request, options);
}

export function restorePortfolioWatchCondition(
  conditionId: string, request: RestorePortfolioWatchConditionRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<PortfolioWatchCondition>(conditionRoute(UI_API_ROUTES.PortfolioWatchConditionRestore, conditionId), request, options);
}

export function archivePortfolioWatchCondition(
  conditionId: string, request: ArchivePortfolioWatchConditionRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<PortfolioWatchCondition>(conditionRoute(UI_API_ROUTES.PortfolioWatchConditionArchive, conditionId), request, options);
}

export function previewPortfolioWatchCondition(request: PreviewPortfolioWatchConditionRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<PortfolioWatchConditionPreview>(UI_API_ROUTES.PortfolioWatchConditionPreview, request,
    { ...options, allowDevelopmentFallback: false });
}

export function evaluatePortfolioWatchConditions(options: ApiRequestOptions = {}) {
  return apiPostJson<PortfolioWatchEvaluationRun>(UI_API_ROUTES.PortfolioWatchConditionEvaluate, undefined,
    { ...options, allowDevelopmentFallback: false });
}

/** The server's refusal: its stable code and every listed problem, when the error carries them. */
export function portfolioWatchRefusal(error: unknown): { code: string | null; problems: string[] } {
  if (!(error instanceof ApiError) || !error.responseBody) return { code: null, problems: [] };
  try {
    const body = JSON.parse(error.responseBody) as { code?: unknown; problems?: unknown };
    return {
      code: typeof body.code === "string" ? body.code : null,
      problems: Array.isArray(body.problems) ? body.problems.filter((item): item is string => typeof item === "string") : []
    };
  } catch {
    return { code: null, problems: [] };
  }
}
