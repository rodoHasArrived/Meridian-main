// Client for the holdings loss study. It describes the caller's own holdings, so it never falls
// back to development fixtures.
import { apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { HoldingsLossStudy, HoldingsLossStudyRequest } from "@/types/holdings-loss-study";

export function studyHoldingsLosses(request: HoldingsLossStudyRequest, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  const scope = fundAccountId ? `?fundAccountId=${encodeURIComponent(fundAccountId)}` : "";
  return apiPostJson<HoldingsLossStudy>(`${UI_API_ROUTES.PortfolioLossStudy}${scope}`, request,
    { ...options, allowDevelopmentFallback: false });
}
