import { apiGetJson } from "@/lib/api";
import { securityMasterRevisionUsageEndpoint } from "@/lib/workstation-endpoints";

/** One retained record that used the revision. */
export interface SecurityRevisionUsageItem {
  kind: string;
  id: string;
  label: string;
  asOf: string | null;
  status: string | null;
  journalEntryId: string | null;
  ledgerBookId?: string | null;
  priceReceiptId?: string | null;
  mutationBatchId?: string | null;
  periodId?: string | null;
}

/** A kind of record that keeps no security version, so its use of the revision cannot be traced. */
export interface SecurityRevisionUsageGap {
  kind: string;
  reason: string;
}

export interface SecurityRevisionUsage {
  securityId: string;
  version: number;
  items: SecurityRevisionUsageItem[];
  untraced: SecurityRevisionUsageGap[];
  truncated: boolean;
}

export async function getSecurityRevisionUsage(securityId: string, version: number, signal?: AbortSignal): Promise<SecurityRevisionUsage> {
  const usage = await apiGetJson<SecurityRevisionUsage>(securityMasterRevisionUsageEndpoint(securityId, version), { signal, allowDevelopmentFallback: false });
  if (!usage || !Array.isArray(usage.items) || !Array.isArray(usage.untraced)) throw new Error("The revision usage list is incomplete.");
  if (usage.securityId.toLowerCase() !== securityId.toLowerCase() || usage.version !== version) {
    throw new Error("The revision usage list belongs to a different revision.");
  }
  return usage;
}
