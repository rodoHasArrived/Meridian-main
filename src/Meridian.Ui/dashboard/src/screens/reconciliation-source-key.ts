import type { ReconciliationBreakQueueItem } from "@/types";

type QueueScope = Pick<ReconciliationBreakQueueItem, "tenantId" | "companyId" | "fundAccountId" | "runId">;

/** Keep the saved table identity independent of break order and multiplicity. */
export function reconciliationSourceKey(rows: readonly QueueScope[] | undefined): string {
  if (!rows) return "unverified";

  const keys = new Set<string>();
  for (const item of rows) {
    keys.add(`${item.tenantId}:${item.companyId}:${item.fundAccountId}:${item.runId}`);
  }
  return [...keys].sort().join("|");
}
