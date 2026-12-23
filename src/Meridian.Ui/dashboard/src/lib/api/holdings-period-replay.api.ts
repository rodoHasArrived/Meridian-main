// Client for the holdings period replay. It describes the caller's own holdings, so it never falls
// back to development fixtures.
import { apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { HoldingsPeriodReplay, HoldingsPeriodReplayRequest } from "@/types/holdings-period-replay";

export function replayHoldingsPeriod(request: HoldingsPeriodReplayRequest, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  const scope = fundAccountId ? `?fundAccountId=${encodeURIComponent(fundAccountId)}` : "";
  return apiPostJson<HoldingsPeriodReplay>(`${UI_API_ROUTES.PortfolioPeriodReplay}${scope}`, request,
    { ...options, allowDevelopmentFallback: false });
}
