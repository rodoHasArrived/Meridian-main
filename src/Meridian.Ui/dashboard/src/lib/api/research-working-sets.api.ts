/**
 * Client functions for research working sets (`/api/storage/working-sets`).
 *
 * The host is the only authority: it hashes the stored partitions when sealing, re-reads them when
 * verifying, and keeps a retired manifest as evidence. Nothing here moves, copies or exports market
 * data, and no call is queued or retried automatically.
 */

import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { routeWithParam } from "@/lib/endpoint-route";
import type {
  ResearchWorkingSetListing,
  ResearchWorkingSetManifest,
  ResearchWorkingSetRequest,
  ResearchWorkingSetVerification
} from "@/types/research-working-sets.types";

export const RESEARCH_WORKING_SET_API_ENDPOINTS = {
  list: UI_API_ROUTES.StorageWorkingSets,
  byId: UI_API_ROUTES.StorageWorkingSetById,
  verify: UI_API_ROUTES.StorageWorkingSetVerify,
  retire: UI_API_ROUTES.StorageWorkingSetRetire
} as const;

export function researchWorkingSetEndpoint(route: keyof typeof RESEARCH_WORKING_SET_API_ENDPOINTS, workingSetId: string): string {
  return routeWithParam(RESEARCH_WORKING_SET_API_ENDPOINTS[route], "workingSetId", workingSetId);
}

export function getResearchWorkingSets(options: ApiRequestOptions = {}): Promise<ResearchWorkingSetListing> {
  return apiGetJson<ResearchWorkingSetListing>(RESEARCH_WORKING_SET_API_ENDPOINTS.list, options);
}

export function sealResearchWorkingSet(
  request: ResearchWorkingSetRequest,
  options: ApiRequestOptions = {}
): Promise<ResearchWorkingSetManifest> {
  return apiPostJson<ResearchWorkingSetManifest>(RESEARCH_WORKING_SET_API_ENDPOINTS.list, request, options);
}

/** Read-only: the host re-hashes the sealed files and reports what changed. */
export function verifyResearchWorkingSet(workingSetId: string, options: ApiRequestOptions = {}): Promise<ResearchWorkingSetVerification> {
  return apiPostJson<ResearchWorkingSetVerification>(researchWorkingSetEndpoint("verify", workingSetId), undefined, options);
}

/** Keeps the manifest as evidence and stops protecting the data from retention. */
export function retireResearchWorkingSet(
  workingSetId: string,
  reason: string,
  options: ApiRequestOptions = {}
): Promise<ResearchWorkingSetManifest> {
  return apiPostJson<ResearchWorkingSetManifest>(researchWorkingSetEndpoint("retire", workingSetId), { reason }, options);
}
