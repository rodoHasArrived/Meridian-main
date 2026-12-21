import { apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  ArrangementPutScenarioRequest,
  FinancialArrangementPutScenarios,
  FinancialArrangementRateShiftGrid,
  FinancialArrangementRateShiftRequest
} from "@/types/financial-arrangement-sensitivity.types";

/** To-maturity projection beside each hypothetical holder put; never exercises, records or values the option. */
export function previewFinancialArrangementPutScenarios(request: ArrangementPutScenarioRequest, options: ApiRequestOptions = {}): Promise<FinancialArrangementPutScenarios> {
  return apiPostJson<FinancialArrangementPutScenarios>(UI_API_ROUTES.FinancialArrangementPutScenarios, request, { ...options, allowDevelopmentFallback: false });
}

/** A floating arrangement under the engine's parallel reference-rate shifts, with floor and cap effects separated. */
export function previewFinancialArrangementRateShifts(request: FinancialArrangementRateShiftRequest, options: ApiRequestOptions = {}): Promise<FinancialArrangementRateShiftGrid> {
  return apiPostJson<FinancialArrangementRateShiftGrid>(UI_API_ROUTES.FinancialArrangementRateShifts, request, { ...options, allowDevelopmentFallback: false });
}
