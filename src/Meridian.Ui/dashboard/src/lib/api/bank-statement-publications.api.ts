import { apiGetJson, apiPostJson } from "@/lib/api";
import { routeWithParam } from "@/lib/endpoint-route";
import { UI_API_ROUTES as routes } from "@/lib/ui-api-routes.generated";

export type StatementDelivery = {
  accountId: string;
  runId: string;
  statementDate: string;
  version: number;
  revision: number;
  currency: string;
  channel: string;
  profileId: string;
  profileVersion: number;
  sourceDigest: string;
  receiptId?: string | null;
  batchId?: string | null;
  replacesBatchId?: string | null;
  closingBalance?: string | null;
  status: "Staged" | "Published" | "Conflict" | "ReviewOnly" | "Retryable";
  failureCode?: string | null;
  counts: { received: number; accepted: number; duplicates: number; quarantined: number; excluded: number };
};

export const publicationPageSize = 10;
export const bankStatementPublications = {
  list: (account: string, offset: number, signal: AbortSignal) => apiGetJson<StatementDelivery[]>(
    routeWithParam(routes.WorkstationBankStatementPublications, "accountId", account)
      + "?offset=" + offset + "&limit=" + publicationPageSize,
    { signal, allowDevelopmentFallback: false, requireCompleteResponse: true }),
  retry: (run: StatementDelivery, reason: string, signal: AbortSignal) => apiPostJson<StatementDelivery>(
    routeWithParam(routeWithParam(routes.WorkstationBankStatementRetry, "accountId", run.accountId), "runId", run.runId),
    { reason: reason.trim(), expectedVersion: run.version }, { signal })
};
