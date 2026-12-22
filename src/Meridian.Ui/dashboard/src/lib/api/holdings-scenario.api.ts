// Client for the holdings scenario. It describes the caller's own holdings, so it never falls back
// to development fixtures.
import { apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { HoldingsScenario, HoldingsScenarioRequest } from "@/types/holdings-scenario";

export function evaluateHoldingsScenario(request: HoldingsScenarioRequest, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  const scope = fundAccountId ? `?fundAccountId=${encodeURIComponent(fundAccountId)}` : "";
  return apiPostJson<HoldingsScenario>(`${UI_API_ROUTES.PortfolioScenario}${scope}`, request,
    { ...options, allowDevelopmentFallback: false });
}
