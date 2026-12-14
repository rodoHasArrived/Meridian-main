import { buildEvidenceTimelineCandidate, type EvidenceTimelineCandidate } from "@/app-shell.evidence-timeline";
import { pluralizeCount } from "@/lib/format";
import {
  appendRouteQuery,
  WORKSTATION_ROUTE_CATALOG
} from "@/lib/workspace";
import { reconciliationBreakHref, reconciliationBreakKey } from "@/lib/reconciliation-break-links";
import type { AccountingWorkspaceResponse, ReconciliationBreakQueueItem } from "@/types";

export function buildAccountingEvidenceTimelineItems(accounting: AccountingWorkspaceResponse | null): EvidenceTimelineCandidate[] {
  if (!accounting) {
    return [];
  }

  return [
    ...(accounting.breakQueue ?? []).map(buildAccountingBreakEvidence),
    ...(accounting.reconciliationQueue ?? []).map((row, index) => buildEvidenceTimelineCandidate({
      id: `reconciliation-run:${row.runId}`,
      label: `${row.strategyName} reconciliation ${formatAccountingTimelineStatus(row.reconciliationStatus)}`,
      detail: `${formatAccountingEvidenceCount(row.openBreakCount, "open break")} across ${formatAccountingEvidenceCount(row.breakCount, "total break")}. Status: ${row.status}.`,
      route: appendRouteQuery(WORKSTATION_ROUTE_CATALOG.accountingReconciliation, { reconciliationRun: row.runId }),
      workspaceLabel: "Accounting",
      timestamp: row.lastUpdated,
      tone: row.openBreakCount > 0 ? row.reconciliationStatus === "SecurityCoverageOpen" ? "blocked" : "review" : "ready",
      sourcePriority: 11,
      sourceIndex: index
    }))
  ].filter((item): item is EvidenceTimelineCandidate => Boolean(item));
}

export function buildAccountingBreakEvidence(item: ReconciliationBreakQueueItem, index: number) {
  return buildEvidenceTimelineCandidate({
    id: reconciliationBreakKey(item),
    label: `${formatAccountingBreakCategory(item.category)} break ${item.status.toLowerCase()}`,
    detail: item.recommendedAction ?? item.explainabilitySummary ?? item.reason,
    route: reconciliationBreakHref(item),
    workspaceLabel: "Accounting",
    timestamp: item.lastUpdatedAt || item.detectedAt,
    tone: item.status === "Open" || item.status === "InReview"
      ? item.severity === "Critical" ? "blocked" : "review"
      : "ready",
    sourcePriority: 10,
    sourceIndex: index
  });
}

function formatAccountingBreakCategory(category: string | null | undefined): string {
  const normalized = category?.trim().toLowerCase() ?? "";
  if (normalized.includes("amount") || normalized.includes("cash") || normalized.includes("fee")) {
    return "Cash variance";
  }
  if (normalized.includes("quantity") || normalized.includes("position")) {
    return "Position variance";
  }
  if (normalized.includes("timing")) {
    return "Timing variance";
  }
  return formatAccountingTimelineStatus(category);
}

function formatAccountingTimelineStatus(value: string | null | undefined): string {
  const words = (value ?? "")
    .trim()
    .replace(/[_-]+/g, " ")
    .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
    .replace(/\s+/g, " ")
    .toLowerCase();
  return words ? `${words.charAt(0).toUpperCase()}${words.slice(1)}` : "Accounting";
}

function formatAccountingEvidenceCount(count: number, singular: string, plural = `${singular}s`): string {
  return pluralizeCount(count, singular, { plural });
}
