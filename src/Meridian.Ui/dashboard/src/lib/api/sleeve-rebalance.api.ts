// Client for the sleeve rebalance plan. The plan sizes trades against cash, so it never falls back
// to development fixtures.
import { ApiError } from "@/lib/api-errors";
import { apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { SleeveRebalancePlan, SleeveRebalancePlanRequest } from "@/types/sleeve-rebalance";

export function previewSleeveRebalance(request: SleeveRebalancePlanRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<SleeveRebalancePlan>(UI_API_ROUTES.FundCapitalSleeveRebalancePreview, request,
    { ...options, allowDevelopmentFallback: false });
}

/** The host's reason for refusing a plan, when the error carries one. */
export function sleeveRebalanceRefusal(error: unknown): string | null {
  if (!(error instanceof ApiError) || !error.responseBody) return null;
  try {
    const body = JSON.parse(error.responseBody) as { error?: unknown };
    return typeof body.error === "string" && body.error ? body.error : null;
  } catch {
    return null;
  }
}
