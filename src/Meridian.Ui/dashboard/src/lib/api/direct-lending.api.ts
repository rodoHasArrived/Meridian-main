/**
 * Client functions for the direct-lending read routes.
 *
 * Thin wrappers over the shared workstation API client so errors, aborts, and no-host
 * fixture semantics stay aligned with the rest of the dashboard. Only reads live here; servicing
 * commands and their records are in loan-servicing.api.ts.
 */

import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { directLendingObligationAgendaEndpoint, directLendingObligationsEndpoint, directLendingPortfolioSummaryEndpoint } from "@/lib/workstation-endpoints";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { FacilityDraft, FacilityPreview, LoanObligationAgenda, LoanObligationFulfillment, LoanPortfolioSummary } from "@/types/direct-lending.types";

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

/**
 * Every loan's obligations on one dated list, composed server-side from the same per-loan views.
 * Pure read with no development fixture: an unreachable host reads as unavailable, never as an
 * empty agenda.
 */
export function getLoanObligationAgenda(
  query: { asOf?: string | null; horizonDays?: number | null; dueSoonDays?: number | null } = {},
  options: ApiRequestOptions = {}
): Promise<LoanObligationAgenda> {
  return apiGetJson<LoanObligationAgenda>(directLendingObligationAgendaEndpoint(query), { ...options, allowDevelopmentFallback: false });
}

export function previewFacility(loanId: string, asOf: string, draft?: FacilityDraft): Promise<FacilityPreview> {
  const route = UI_API_ROUTES.DirectLendingFacilityPreview.replace("{loanId:guid}", encodeURIComponent(loanId));
  return apiPostJson<FacilityPreview>(route, { asOf, draft });
}
