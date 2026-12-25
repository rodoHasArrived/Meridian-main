import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { MarginLoanHistory } from "@/types/margin-loan-history.types";

/** The loan each linked broker account reported on each recorded day, for the last 92 days. Read-only; no broker is contacted. */
export function getMarginLoanHistory(options: ApiRequestOptions = {}) {
  return apiGetJson<MarginLoanHistory>(UI_API_ROUTES.PortfolioMarginLoanHistory, { ...options, allowDevelopmentFallback: false });
}
