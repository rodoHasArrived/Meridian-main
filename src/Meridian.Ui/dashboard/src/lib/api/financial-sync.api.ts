import { apiGetJson, apiPostJson } from "@/lib/api";
import { routeWithParam } from "@/lib/endpoint-route";
import { UI_API_ROUTES as routes } from "@/lib/ui-api-routes.generated";

export type Verification = "Unavailable" | "Variance" | "Verified";
export type Decision = "Exclude" | "AcknowledgeVariance" | "Revalidate";
export interface FinancialRun {
  runId: string;
  itemId: string;
  connectionId: string;
  environment: string;
  version: number;
  startedAt: string;
  updatedAt: string;
  status: string;
  retrievalComplete: boolean;
  receiptId: string | null;
  failureCode: string | null;
  verification: Verification;
  attempt: number;
  pageCount: number;
  counts: Record<"received" | "accepted" | "quarantined" | "duplicates" | "excluded" | "pending" | "removed" | "posted", number>;
}

export interface FinancialDeliveryFailure {
  accountId: string;
  currency: string;
  cycle: number;
  attempts: number;
  code: string;
}

export interface FinancialConnection {
  itemId: string;
  connectionId: string;
  institution: string;
  environment: string;
  accessStatus: string;
  delivery?: { outstanding: number; exhausted: number; pendingReviewDates: number; suggestedRunId?: string | null } | null;
  canSync: boolean;
  accountIds: string[];
  accountNames?: Record<string, string>;
  lastAttempt: FinancialRun | null;
  lastSuccessfulAt: string | null;
  nextDueAt: string | null;
}

export interface FinancialIssue {
  issueId: string;
  sourceOrdinal: number;
  accountId: string | null;
  code: string;
  blocking: boolean;
  resolved: boolean;
}

// Keep the exact decimal strings from the service, including sub-cent precision.
export interface FinancialControl {
  accountId: string;
  currency: string;
  from: string | null;
  through: string | null;
  opening: string | null;
  inflows: string;
  outflows: string;
  expectedClosing: string | null;
  observedClosing: string | null;
  variance: string | null;
  verification: Verification;
  openingBatchId?: string | null;
  closingBatchId?: string | null;
}

export interface BalanceAssessment {
  assessmentId: string;
  previousAssessmentId: string | null;
  checkpointVersion: number;
  feedReceiptId: string;
  recordedAt: string;
  openingRevision: number | null;
  closingRevision: number | null;
  movementCount: number;
  evidenceDigest: string;
  reason: string;
  control: FinancialControl;
}

export interface FinancialRunView {
  retryableDelivery?: FinancialDeliveryFailure | null;
  canRetry: boolean;
  canRefetch: boolean;
  canRevalidate: boolean;
  canReview: boolean;
  excludableIssueIds: string[];
  guidance: string;
  detail: {
    balanceAssessments?: BalanceAssessment[];
    balanceRefreshPending?: boolean;
    failedDeliveries?: FinancialDeliveryFailure[];
    run: FinancialRun;
    attempts: { number: number; requestedBy: string; refetchReason: string | null; checkpointVersion: number; outcome: string | null; pageCount: number }[];
    pages: { attempt: number; ordinal: number; requestId: string | null; received: number; hasMore: boolean; digest: string }[];
    exceptions: FinancialIssue[];
    controls: FinancialControl[];
    decisions: { issueId: string; action: Decision; actor: string; reason: string; decidedAt: string }[];
    revisions: { accountId: string; operation: string; revision: number; previousDate: string | null;
      bookingDate: string | null; currency: string | null; cashMovement: string | null }[];
  };
}

const strict = (signal: AbortSignal) => ({ signal, allowDevelopmentFallback: false, requireCompleteResponse: true });
const query = (itemId: string) => "?itemId=" + encodeURIComponent(itemId);

export const financialSync = {
  connections: (signal: AbortSignal) => apiGetJson<FinancialConnection[]>(routes.FinancialSyncConnections, strict(signal)),
  runs: (itemId: string, offset: number, limit: number, signal: AbortSignal) =>
    apiGetJson<FinancialRun[]>(routes.FinancialSyncRuns + query(itemId) + "&offset=" + offset + "&limit=" + limit, strict(signal)),
  detail: (itemId: string, runId: string, signal: AbortSignal) =>
    apiGetJson<FinancialRunView>(routeWithParam(routes.FinancialSyncRun, "runId", runId) + query(itemId), strict(signal)),
  sync: (itemId: string, commandId: string, signal: AbortSignal) =>
    apiPostJson(routeWithParam(routes.PlaidItemSync, "itemId", itemId),
      { itemId, commandId, syncTransactions: true, syncBalances: true, syncInvestments: false, syncIdentity: false }, { signal }),
  recover: (run: FinancialRun, revalidate: boolean, signal: AbortSignal, refetchReason?: string,
    delivery?: Pick<FinancialDeliveryFailure, "accountId" | "currency" | "cycle"> & { reason: string }) =>
    apiPostJson<FinancialRunView>(routeWithParam(revalidate ? routes.FinancialSyncRevalidate : routes.FinancialSyncRetry, "runId", run.runId),
      { itemId: run.itemId, expectedVersion: run.version, refetchReason: refetchReason?.trim(), delivery }, { signal }),
  decide: (run: FinancialRun, issueId: string, action: Decision, reason: string, signal: AbortSignal) =>
    apiPostJson<FinancialRunView>(routeWithParam(routes.FinancialSyncResolve, "exceptionId", issueId),
      { itemId: run.itemId, runId: run.runId, expectedVersion: run.version, action, reason: reason.trim() }, { signal })
};
