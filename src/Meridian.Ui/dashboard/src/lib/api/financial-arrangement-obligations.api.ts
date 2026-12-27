import { apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { FinancialArrangementComparisonRequest } from "@/types/financial-arrangement.types";
import type {
  FinancialArrangementObligationLadder,
  FinancialArrangementObligationLadderRequest,
  FinancialArrangementPeriodComparison
} from "@/types/financial-arrangement-obligations.types";

/** The comparison explained by payment date; the period deltas must reconcile to the total deltas. */
export function compareFinancialArrangementPeriods(request: FinancialArrangementComparisonRequest, options: ApiRequestOptions = {}): Promise<FinancialArrangementPeriodComparison> {
  return apiPostJson<FinancialArrangementPeriodComparison>(UI_API_ROUTES.FinancialArrangementPeriodComparison, request, { ...options, allowDevelopmentFallback: false });
}

/** Modeled obligations by native currency, bucket and certainty; never settled cash and never posted. */
export function buildFinancialArrangementObligationLadder(request: FinancialArrangementObligationLadderRequest, options: ApiRequestOptions = {}): Promise<FinancialArrangementObligationLadder> {
  return apiPostJson<FinancialArrangementObligationLadder>(UI_API_ROUTES.FinancialArrangementObligationLadder, request, { ...options, allowDevelopmentFallback: false });
}
