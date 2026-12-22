import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import type {
  BondOpportunityRecheck, BondOpportunityRequest, BondOpportunityResult, BondOpportunityStudy, BondOpportunityStudyList
} from "@/types/bond-opportunity.types";

const root = "/api/reference-data/bonds/opportunities";
const live = (options: ApiRequestOptions) => ({ ...options, allowDevelopmentFallback: false });
const studyPath = (studyId: string) => `${root}/studies/${encodeURIComponent(studyId)}`;

export function screenBondOpportunities(request: BondOpportunityRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<BondOpportunityResult>(`${root}/screen`, request, live(options));
}
export function listBondOpportunityStudies(options: ApiRequestOptions = {}) {
  return apiGetJson<BondOpportunityStudyList>(`${root}/studies`, live(options));
}
export function getBondOpportunityStudy(studyId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<BondOpportunityStudy>(studyPath(studyId), live(options));
}
export function retainBondOpportunityStudy(
  request: { name: string; request: BondOpportunityRequest; expectedContentSha256: string }, options: ApiRequestOptions = {}
) {
  return apiPostJson<BondOpportunityStudy>(`${root}/studies`, request, live(options));
}
export function recheckBondOpportunityStudy(
  studyId: string, request: { asOf: string; knownAtUtc: string; settlementDate: string }, options: ApiRequestOptions = {}
) {
  return apiPostJson<BondOpportunityRecheck>(`${studyPath(studyId)}/recheck`, request, live(options));
}
