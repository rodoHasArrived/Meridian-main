import { apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  FinancialArrangementRevisionHistory,
  FinancialArrangementRevisionHistoryRequest
} from "@/types/financial-arrangement-revisions.types";

/** Recorded amendments applied in order, and the terms as known on a recording date; nothing is stored or applied. */
export function reconstructFinancialArrangementRevisions(
  request: FinancialArrangementRevisionHistoryRequest,
  options: ApiRequestOptions = {}
): Promise<FinancialArrangementRevisionHistory> {
  return apiPostJson<FinancialArrangementRevisionHistory>(UI_API_ROUTES.FinancialArrangementRevisionHistory, request, { ...options, allowDevelopmentFallback: false });
}
