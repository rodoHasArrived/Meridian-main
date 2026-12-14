import { UI_API_ROUTES } from "../lib/ui-api-routes.generated";
import {
  MAINTENANCE_API_ENDPOINTS,
  PROVIDER_API_ENDPOINTS,
  QUALITY_API_ENDPOINTS,
  RISK_API_ENDPOINTS,
  SECURITY_MASTER_API_ENDPOINTS,
  WORKSTATION_API_ENDPOINTS,
  maintenanceExecutionsEndpoint,
  qualityHighLatencySymbolsEndpoint,
  qualityTopErrorSymbolsEndpoint,
  qualityUnacknowledgedAnomaliesEndpoint
} from "../lib/workstation-endpoints";
import { integrityPortfolio, integrityTrading } from "../test/financial-integrity-fixtures";
import type { PortfolioWorkspaceResponse } from "../types";
import type { ApiScenario, ScenarioProblem, ScenarioResponse, ScenarioRoute } from "./types";

function unavailable(status: 403 | 503, title: string): ScenarioResponse<ScenarioProblem> {
  return { status, body: { status, title, detail: title } };
}

function portfolio(
  state: string, response: ScenarioResponse<PortfolioWorkspaceResponse | ScenarioProblem>, waitForTexts: string[]
): ApiScenario {
  return {
    id: `integrity.${state}`,
    previewPath: "/portfolio",
    responses: [
      { method: "GET", path: WORKSTATION_API_ENDPOINTS.portfolio, response },
      { method: "GET", path: UI_API_ROUTES.WorkstationTableViews.replace("{tableId}", "portfolio-positions"),
        response: { status: 200, body: [] } },
      { method: "GET", path: UI_API_ROUTES.PortfolioWatchConditions,
        response: unavailable(503, "Watch conditions unavailable") },
      { method: "GET", path: UI_API_ROUTES.PortfolioClassifications,
        response: unavailable(503, "Classifications unavailable") }
    ],
    replaceCaptureTexts: true,
    waitForAbsentTexts: ["Preparing the workstation route."],
    waitForTexts
  };
}

const qualityReads = [
  QUALITY_API_ENDPOINTS.health, QUALITY_API_ENDPOINTS.healthUnhealthy, QUALITY_API_ENDPOINTS.latencyStatistics,
  qualityHighLatencySymbolsEndpoint(100), qualityTopErrorSymbolsEndpoint(10),
  QUALITY_API_ENDPOINTS.completenessSummary, QUALITY_API_ENDPOINTS.completenessLow,
  qualityUnacknowledgedAnomaliesEndpoint(25), QUALITY_API_ENDPOINTS.anomaliesStale
];

// The full Assurance page also loads these services. Model an explicit
// outage, so missing shell fixtures cannot masquerade as healthy evidence.
const assuranceReads = [
  MAINTENANCE_API_ENDPOINTS.status, MAINTENANCE_API_ENDPOINTS.statistics, MAINTENANCE_API_ENDPOINTS.scheduleSummary,
  MAINTENANCE_API_ENDPOINTS.taskTypes, maintenanceExecutionsEndpoint(25), WORKSTATION_API_ENDPOINTS.storageAssurance,
  QUALITY_API_ENDPOINTS.dashboard, PROVIDER_API_ENDPOINTS.capabilityMatrix, SECURITY_MASTER_API_ENDPOINTS.corporateActionInbox,
  SECURITY_MASTER_API_ENDPOINTS.qualityReportLatest
];

export const integrityScenarios = {
  "integrity.large": portfolio("large", { status: 200, body: integrityPortfolio() }, ["Total exposure", "AAPL", "MSFT"]),
  "integrity.partial": portfolio("partial", { status: 200, body: integrityPortfolio(true) }, ["Total exposure", "NVDA"]),
  "integrity.failed": portfolio("failed", unavailable(503, "Portfolio unavailable"), ["Some workspace data is unavailable"]),
  "integrity.denied": portfolio("denied", unavailable(403, "Portfolio access denied"), ["Some workspace data is unavailable"]),
  "integrity.orders": {
    id: "integrity.orders",
    previewPath: "/trading/orders?symbol=ZZTEST&asOf=2026-04-28",
    responses: [
      { method: "GET", path: WORKSTATION_API_ENDPOINTS.trading, response: { status: 200, body: integrityTrading } },
      { method: "GET", path: RISK_API_ENDPOINTS.escalations, response: { status: 200, body: [] } }
    ],
    replaceCaptureTexts: true,
    waitForTexts: ["Open orders", "Recent fills", "MSFT", "ZZTEST", "2026-04-28"]
  },
  "integrity.quality-failed": {
    id: "integrity.quality-failed",
    previewPath: "/data/assurance",
    responses: [
      ...[...qualityReads, ...assuranceReads].map((path): ScenarioRoute => ({
        method: "GET", path, response: unavailable(503, "Data Assurance unavailable")
      })),
      { method: "GET", path: UI_API_ROUTES.DeclarativeConnectorHealth, response: {
        status: 200, body: { evidenceRetained: true, instances: [] }
      } }
    ],
    waitForTexts: ["Quality watch unavailable"]
  }
} satisfies Record<string, ApiScenario>;
