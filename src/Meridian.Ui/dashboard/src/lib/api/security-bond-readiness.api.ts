import { apiGetJson } from "@/lib/api";
import { securityMasterBondReadinessEndpoint } from "@/lib/workstation-endpoints";

export interface BondReadinessRequest {
  securityId: string;
  asOf: string;
  knownAt: string;
  fundProfileId: string | null;
}

export interface BondWorkflowAssessment {
  workflow: "ContractualIncomeProjection" | "QuotedValuation";
  status: "Ready" | "Blocked" | "Unavailable" | "Unsupported";
  code: string;
  reason: string;
  evidenceAsOf?: string | null;
  modelVersion?: string | null;
}

export interface SecurityBondReadiness extends BondReadinessRequest {
  securityVersion: number | null;
  couponKind: string | null;
  termsValidFrom: string | null;
  termsRecordedAt: string | null;
  workflows: BondWorkflowAssessment[];
}

function instant(value: unknown): number {
  return typeof value === "string" && /(?:Z|[+-]\d{2}:\d{2})$/.test(value) ? Date.parse(value) : NaN;
}

function present(value: unknown): value is string {
  return typeof value === "string" && value.trim().length > 0;
}

/** A response is evidence only for the requested instrument, fund and pair of UTC cutoffs. */
export async function getSecurityBondReadiness(request: BondReadinessRequest, signal?: AbortSignal): Promise<SecurityBondReadiness> {
  const { securityId, asOf, knownAt, fundProfileId } = request;
  const url = securityMasterBondReadinessEndpoint(securityId, asOf, knownAt, fundProfileId);
  const result = await apiGetJson<SecurityBondReadiness>(url, { signal, allowDevelopmentFallback: false });
  if (!result || !present(result.securityId) || result.securityId.toLowerCase() !== securityId.toLowerCase()
    || instant(result.asOf) !== instant(asOf) || instant(result.knownAt) !== instant(knownAt)
    || (result.fundProfileId?.toLowerCase() ?? null) !== (fundProfileId?.toLowerCase() ?? null)) {
    throw new Error("The bond check returned a different instrument, fund or cutoff. Check again.");
  }
  const rows = result.workflows;
  if (!Array.isArray(rows) || rows.length !== 2
    || !rows.some(row => row?.workflow === "ContractualIncomeProjection") || !rows.some(row => row?.workflow === "QuotedValuation")
    || rows.some(row => !["Ready", "Blocked", "Unavailable", "Unsupported"].includes(row.status)
      || !present(row.code) || !present(row.reason) || (row.modelVersion != null && !present(row.modelVersion))
      || (row.evidenceAsOf != null && !(instant(row.evidenceAsOf) <= instant(row.workflow === "QuotedValuation" ? asOf : knownAt)))
      || (row.status === "Ready" && (!row.evidenceAsOf || !result.securityVersion)))
    || (result.couponKind != null && !["Fixed", "Floating"].includes(result.couponKind))
    || (result.securityVersion != null && (!Number.isSafeInteger(result.securityVersion) || result.securityVersion < 1
      || !(instant(result.termsValidFrom) <= instant(asOf)) || !(instant(result.termsRecordedAt) <= instant(knownAt))))) {
    throw new Error("The bond check returned incomplete evidence. Check again.");
  }
  return result;
}
