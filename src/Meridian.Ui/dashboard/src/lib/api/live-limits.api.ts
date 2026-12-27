// Clients for live operating state: room left under the risk limits, service objectives and the
// alerts they raise. A fixture shown here would read as a real limit or a healthy service, so none
// of these falls back to development data.
import { apiGetJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { RISK_API_ENDPOINTS } from "@/lib/workstation-endpoints";
import type { RiskHeadroomBoard } from "@/types/risk-headroom";
import type { MonitoringAlertEvent, ServiceObjectiveBoard } from "@/types/service-objectives";

const live = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });

export function getRiskHeadroom(options: ApiRequestOptions = {}) {
  return apiGetJson<RiskHeadroomBoard>(RISK_API_ENDPOINTS.headroom, live(options));
}

export function getServiceObjectives(options: ApiRequestOptions = {}) {
  return apiGetJson<ServiceObjectiveBoard>(UI_API_ROUTES.HealthObjectives, live(options));
}

export function getMonitoringAlerts(options: ApiRequestOptions = {}) {
  return apiGetJson<MonitoringAlertEvent[]>(UI_API_ROUTES.HealthEvents, live(options));
}
