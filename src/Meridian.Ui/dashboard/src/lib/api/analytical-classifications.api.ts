// Client for user-defined analytical classifications and the exposure they group. Exposure is
// financial evidence, so reads never fall back to development fixtures.
import { ApiError } from "@/lib/api-errors";
import { apiGetJson, apiPostJson, apiPutJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  AnalyticalClassificationCatalog,
  AnalyticalClassificationScheme,
  ArchiveAnalyticalClassificationRequest,
  ClassificationChangePreview,
  ClassifiedExposureReport,
  CreateAnalyticalClassificationRequest,
  RestoreAnalyticalClassificationRequest,
  UpdateAnalyticalClassificationRequest
} from "@/types/analytical-classifications";

function schemeRoute(template: string, schemeId: string) {
  return template.replace("{schemeId}", encodeURIComponent(schemeId));
}

export function getAnalyticalClassificationCatalog(options: ApiRequestOptions = {}) {
  return apiGetJson<AnalyticalClassificationCatalog>(UI_API_ROUTES.PortfolioClassifications,
    { ...options, allowDevelopmentFallback: false });
}

export function createAnalyticalClassification(request: CreateAnalyticalClassificationRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<AnalyticalClassificationScheme>(UI_API_ROUTES.PortfolioClassifications, request, options);
}

export function updateAnalyticalClassification(
  schemeId: string, request: UpdateAnalyticalClassificationRequest, options: ApiRequestOptions = {}) {
  return apiPutJson<AnalyticalClassificationScheme>(schemeRoute(UI_API_ROUTES.PortfolioClassificationById, schemeId), request, options);
}

export function restoreAnalyticalClassification(
  schemeId: string, request: RestoreAnalyticalClassificationRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<AnalyticalClassificationScheme>(schemeRoute(UI_API_ROUTES.PortfolioClassificationRestore, schemeId), request, options);
}

export function archiveAnalyticalClassification(
  schemeId: string, request: ArchiveAnalyticalClassificationRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<AnalyticalClassificationScheme>(schemeRoute(UI_API_ROUTES.PortfolioClassificationArchive, schemeId), request, options);
}

export function previewAnalyticalClassificationChange(
  schemeId: string, request: UpdateAnalyticalClassificationRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<ClassificationChangePreview>(schemeRoute(UI_API_ROUTES.PortfolioClassificationPreview, schemeId), request, options);
}

export function getClassifiedExposure(schemeId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<ClassifiedExposureReport>(schemeRoute(UI_API_ROUTES.PortfolioClassifiedExposure, schemeId),
    { ...options, allowDevelopmentFallback: false });
}

/** The server's refusal: its stable code and every listed problem, when the error carries them. */
export function analyticalClassificationRefusal(error: unknown): { code: string | null; problems: string[] } {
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
