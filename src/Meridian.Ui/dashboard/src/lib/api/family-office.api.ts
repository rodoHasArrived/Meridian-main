/**
 * Client function for the family-office workstation read.
 *
 * Thin wrapper over the shared workstation API client so errors, aborts, and
 * no-host fixture semantics stay aligned with the rest of the dashboard. Only the
 * `overview` and `returns` reads are wrapped: the narrower balance-sheet, entities,
 * and ownership-graph endpoints have no caller yet, and an unused wrapper would
 * make the route-wiring report count them as wired.
 */

import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { queryString } from "@/lib/endpoint-query-string";
import { FAMILY_OFFICE_API_ENDPOINTS } from "@/lib/workstation-endpoints";
import type { FamilyOfficeOverview, FamilyReturns } from "@/types/family-office.types";

export function getFamilyOfficeOverview(options: ApiRequestOptions = {}, familyOfficeId?: string, asOf?: string): Promise<FamilyOfficeOverview> {
  const query = new URLSearchParams();
  if (familyOfficeId) query.set("familyOfficeId", familyOfficeId);
  if (asOf) query.set("asOf", asOf);
  const suffix = query.size ? `?${query}` : "";
  return apiGetJson<FamilyOfficeOverview>(`${FAMILY_OFFICE_API_ENDPOINTS.overview}${suffix}`, { ...options, allowDevelopmentFallback: false });
}

/** Empty dates mean the longest period the accounts support. */
export async function getFamilyReturns(familyOfficeId: string, from: string, to: string, signal: AbortSignal): Promise<FamilyReturns> {
  const result = await apiGetJson<FamilyReturns>(`${FAMILY_OFFICE_API_ENDPOINTS.returns}${queryString({
    familyOfficeId, from: from || null, to: to || null })}`, { signal, allowDevelopmentFallback: false });
  if (result?.familyOfficeId !== familyOfficeId || !Array.isArray(result.notes) || !Array.isArray(result.scopes) ||
      !result.scopes.every(scope => scope.scopeId && Array.isArray(scope.figures) && Array.isArray(scope.missingHistory) && Array.isArray(scope.notes))) {
    throw new Error("Meridian returned incomplete or mismatched returns.");
  }
  return result;
}
