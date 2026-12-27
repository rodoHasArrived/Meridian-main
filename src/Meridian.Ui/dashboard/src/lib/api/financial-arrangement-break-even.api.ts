import { apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { FinancialArrangementBreakEven, FinancialArrangementBreakEvenRequest } from "@/types/financial-arrangement-break-even.types";

/** Solves one alternative term against a baseline at an analytical discount rate; never an offer or a fair value. */
export function solveFinancialArrangementBreakEven(request: FinancialArrangementBreakEvenRequest, options: ApiRequestOptions = {}): Promise<FinancialArrangementBreakEven> {
  return apiPostJson<FinancialArrangementBreakEven>(UI_API_ROUTES.FinancialArrangementBreakEven, request, { ...options, allowDevelopmentFallback: false });
}
