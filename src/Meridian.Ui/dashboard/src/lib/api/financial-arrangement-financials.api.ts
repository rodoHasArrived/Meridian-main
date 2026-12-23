import { apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  ArrangementAccountingPreview,
  ArrangementAccountingRequest,
  ArrangementPortfolioRisk,
  ArrangementValuation,
  ArrangementValuationRequest
} from "@/types/financial-arrangement-financials.types";

/** Hypothetical calculations: nothing is marked, approved, accrued or posted. */
export const valueFinancialArrangement = (request: ArrangementValuationRequest, options: ApiRequestOptions = {}) =>
  apiPostJson<ArrangementValuation>(UI_API_ROUTES.FinancialArrangementValuation, request, { ...options, allowDevelopmentFallback: false });

export const measureFinancialArrangementRisk = (arrangements: ArrangementValuationRequest[], options: ApiRequestOptions = {}) =>
  apiPostJson<ArrangementPortfolioRisk>(UI_API_ROUTES.FinancialArrangementRisk, { arrangements }, { ...options, allowDevelopmentFallback: false });

export const previewFinancialArrangementAccounting = (request: ArrangementAccountingRequest, options: ApiRequestOptions = {}) =>
  apiPostJson<ArrangementAccountingPreview>(UI_API_ROUTES.FinancialArrangementAccounting, request, { ...options, allowDevelopmentFallback: false });
