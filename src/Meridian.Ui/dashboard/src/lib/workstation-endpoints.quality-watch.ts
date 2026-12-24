// Quality Watch evidence route helpers, split out of workstation-endpoints.ts to keep it under
// the 2,000-line ratchet. Re-exported from there.
import { queryString } from "./endpoint-query-string";
import { UI_API_ROUTES } from "./ui-api-routes.generated";

export function qualitySymbolGapAnalysisEndpoint(symbol: string, date: string): string {
  return UI_API_ROUTES.QualityGapAnalysis + queryString({ symbol, date });
}

export function qualitySourceAgreementEndpoint(symbol: string, date: string, eventType: string, utcHour?: number): string {
  return UI_API_ROUTES.QualitySourceAgreement.replace("{symbol}", encodeURIComponent(symbol)) + queryString({ date, eventType, utcHour });
}

export function qualityRetainedDiscrepanciesEndpoint(symbol: string, date: string): string {
  return UI_API_ROUTES.QualityComparisonRetained.replace("{symbol}", encodeURIComponent(symbol)) + queryString({ date });
}
