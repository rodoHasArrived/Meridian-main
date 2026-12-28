import { apiGetJson } from "@/lib/api";
import { securityMasterContractNoticesEndpoint } from "@/lib/workstation-endpoints";

export type SecurityNoticeDateRole = "FirstNotice" | "LastTrade" | "Expiry" | "Call" | "Put" | "Fixing";

export interface SecurityContractNotice {
  securityId: string;
  displayName: string;
  assetClass: string;
  primaryIdentifier: string | null;
  kind: SecurityNoticeDateRole;
  noticeDate: string;
  /** The event the notice concerns; equal to `noticeDate` when the terms state no separate notice. */
  contractDate: string;
  daysAway: number;
  deadlineElapsed: boolean;
  fieldPath: string;
}

export interface SecurityContractNoticeGap {
  securityId: string;
  displayName: string;
  assetClass: string;
  reason: string;
}

export interface SecurityContractNoticeList {
  asOf: string;
  through: string;
  days: number;
  accountId: string | null;
  holdingsAsOf: string | null;
  unidentifiedHoldings: number;
  securitiesRead: number;
  notices: SecurityContractNotice[];
  unresolved: SecurityContractNoticeGap[];
  covered: string[];
  notCovered: string[];
}

/** Contract dates needing attention. Read-only: it records no notice and exercises nothing. */
export function getSecurityContractNotices(
  filter: { days: number; accountId?: string | null },
  signal?: AbortSignal
): Promise<SecurityContractNoticeList> {
  return apiGetJson<SecurityContractNoticeList>(securityMasterContractNoticesEndpoint(filter), { signal, allowDevelopmentFallback: false })
    .then((list) => {
      if (!list || !Array.isArray(list.notices) || !Array.isArray(list.notCovered)) throw new Error("The contract notice list is incomplete.");
      return list;
    });
}
