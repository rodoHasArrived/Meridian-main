import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { securityMasterCorporateActionSourceProposalImpactEndpoint } from "@/lib/workstation-endpoints";
import type { CorporateActionImpactPreview } from "@/types/workstation-corporate-actions";

/** Lots and posted journals a source proposal could affect. Never answered from development fixtures. */
export function getCorporateActionSourceProposalImpact(proposalId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<CorporateActionImpactPreview>(
    securityMasterCorporateActionSourceProposalImpactEndpoint(proposalId),
    { ...options, allowDevelopmentFallback: false }
  );
}
