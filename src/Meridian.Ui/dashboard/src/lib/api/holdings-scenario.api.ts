// Client for holdings scenarios, kept ones and choices side by side. They describe the caller's own
// holdings, so none of these falls back to development fixtures.
import { apiGetJson, apiPostJson, deleteJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { HoldingsChoices, HoldingsChoicesRequest } from "@/types/holdings-choices";
import type { HoldingsScenario, HoldingsScenarioRecord, HoldingsScenarioRecordList, HoldingsScenarioRequest, HoldingsScenarioSince } from "@/types/holdings-scenario";

const scoped = (route: string, fundAccountId: string | null) =>
  fundAccountId ? `${route}?fundAccountId=${encodeURIComponent(fundAccountId)}` : route;
const recordRoute = (route: string, recordId: string) => route.replace("{recordId}", encodeURIComponent(recordId));
const live = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });

export function evaluateHoldingsScenario(request: HoldingsScenarioRequest, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return apiPostJson<HoldingsScenario>(scoped(UI_API_ROUTES.PortfolioScenario, fundAccountId), request, live(options));
}

/** Evaluates again on the holdings and prices at that moment, and keeps that result. */
export function keepHoldingsScenario(request: { scenario: HoldingsScenarioRequest; name: string; note: string | null }, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return apiPostJson<HoldingsScenarioRecord>(scoped(UI_API_ROUTES.PortfolioScenarioRecords, fundAccountId), request, live(options));
}

export function listHoldingsScenarioRecords(fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return apiGetJson<HoldingsScenarioRecordList>(scoped(UI_API_ROUTES.PortfolioScenarioRecords, fundAccountId), live(options));
}

export function readHoldingsScenarioRecord(recordId: string, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return apiGetJson<HoldingsScenarioRecord>(scoped(recordRoute(UI_API_ROUTES.PortfolioScenarioRecordById, recordId), fundAccountId), live(options));
}

/** Deletes it for good; nothing else depends on it. */
export function deleteHoldingsScenarioRecord(recordId: string, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return deleteJson<null>(scoped(recordRoute(UI_API_ROUTES.PortfolioScenarioRecordById, recordId), fundAccountId), live(options));
}

export function compareHoldingsScenarioSince(recordId: string, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return apiPostJson<HoldingsScenarioSince>(scoped(recordRoute(UI_API_ROUTES.PortfolioScenarioRecordSince, recordId), fundAccountId), undefined, live(options));
}

export function compareHoldingsChoices(request: HoldingsChoicesRequest, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return apiPostJson<HoldingsChoices>(scoped(UI_API_ROUTES.PortfolioScenarioChoices, fundAccountId), request, live(options));
}
