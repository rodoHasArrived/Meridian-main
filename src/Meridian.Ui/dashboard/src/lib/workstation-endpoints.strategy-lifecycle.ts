// Strategy intervention-preview and research-comparison route helpers. They live here, and are
// imported from here, because workstation-endpoints.ts is at its 2,000-line ratchet.
import { queryString } from "./endpoint-query-string";
import { UI_API_ROUTES } from "./ui-api-routes.generated";
import { routeWithParam, strategyEndpoint } from "./workstation-endpoints";

/** What pausing or stopping a registered strategy would and would not do. Reading it changes nothing. */
export function strategyInterventionPreviewEndpoint(strategyId: string, action: "pause" | "stop"): string {
  return `${strategyEndpoint(strategyId)}/intervention-preview${queryString({ action })}`;
}

/** A paper or live run beside the backtest it descends from, or beside the named backtest. */
export function workstationRunResearchComparisonEndpoint(runId: string, researchRunId?: string | null): string {
  return `${routeWithParam(UI_API_ROUTES.RunsResearchComparison, "runId", runId)}${queryString({ researchRunId })}`;
}
