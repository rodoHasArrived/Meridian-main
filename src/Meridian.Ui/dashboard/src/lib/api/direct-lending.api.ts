/**
 * Client functions for the direct-lending read routes.
 *
 * Thin wrappers over the shared workstation API client so errors, aborts, and no-host
 * fixture semantics stay aligned with the rest of the dashboard. Only reads live here;
 * loan servicing commands remain desktop-owned.
 */

import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { directLendingObligationsEndpoint, directLendingPortfolioSummaryEndpoint } from "@/lib/workstation-endpoints";
import type { LoanObligationFulfillment, LoanPortfolioSummary } from "@/types/direct-lending.types";

export function getLoanPortfolioSummary(
  options: ApiRequestOptions = {}
): Promise<LoanPortfolioSummary> {
  return apiGetJson<LoanPortfolioSummary>(directLendingPortfolioSummaryEndpoint(), options);
}

/**
 * A loan's projected obligations beside the retained receipts attributed to them. Pure read: it
 * never requests a projection or reconciliation. No development fixture stands in for it, so an
 * unreachable host reads as unavailable rather than as invented obligations.
 */
export function getLoanObligations(
  loanId: string,
  query: { asOf?: string | null; horizonDays?: number | null } = {},
  options: ApiRequestOptions = {}
): Promise<LoanObligationFulfillment> {
  return apiGetJson<LoanObligationFulfillment>(directLendingObligationsEndpoint(loanId, query), { ...options, allowDevelopmentFallback: false });
}
