import { isOpenBreakStatus } from "@/lib/cross-screen-counts";
import { appendRouteQuery, WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import type { ReconciliationBreakQueueItem } from "@/types";

type BreakSubject = Pick<ReconciliationBreakQueueItem, "runId" | "breakId" | "fundAccountId" | "ledgerBookId" | "accountingPeriodId">;

/** Both ids are opaque. Encoding the parts separately keeps punctuation in either id unambiguous. */
export function reconciliationBreakKey({ runId, breakId }: BreakSubject): string {
  return `break:${encodeURIComponent(runId)}:${encodeURIComponent(breakId)}`;
}

export function reconciliationBreakHref(item: BreakSubject): string {
  return appendRouteQuery(WORKSTATION_ROUTE_CATALOG.accountingReconciliation, {
    reconciliationRun: item.runId,
    reconciliationBreak: item.breakId,
    fundAccountId: item.fundAccountId,
    recordScope: item.fundAccountId ? "1" : undefined,
    ledgerBookId: item.ledgerBookId,
    periodId: item.accountingPeriodId
  });
}

/** Select the first outstanding case, skipping any resolved cases ahead of it in the queue. */
export function openBreaksHref(queue: readonly ReconciliationBreakQueueItem[]): string {
  const first = queue.find((item) => isOpenBreakStatus(item.status));
  return first ? reconciliationBreakHref(first) : WORKSTATION_ROUTE_CATALOG.accountingReconciliation;
}
