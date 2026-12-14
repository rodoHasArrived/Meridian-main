import { formatFixed } from "@/lib/format";
import { safeTableCsv } from "@/lib/table-workbench";
import type { ReconciliationBreakQueueItem } from "@/types";
import { caseResidual, caseResidualUnit, caseVarianceLabel } from "./reconciliation-case-values";

export function isOpenCase(row: ReconciliationBreakQueueItem) {
  return row.status === "Open" || row.status === "InReview";
}

/** The operator can hide columns in the queue. Handoff retains a fixed set of case and deadline fields. */
export function openCaseHandoffCsv(filtered: readonly ReconciliationBreakQueueItem[], asOf: Date) {
  const exportedAt = asOf.toISOString();
  return safeTableCsv([
    "Case ID", "Run ID", "Fund account", "Strategy", "Case", "Case status", "Owner", "Team",
    "Detected", "Elapsed age (hours)", "SLA age band", "SLA", "SLA due", "Follow-up due (UTC)",
    "Variance", "Unit", "Variance display", "Version", "Exported at UTC"
  ], filtered.filter(isOpenCase).map((row) => {
    const detected = Date.parse(row.detectedAt);
    const elapsed = asOf.getTime() - detected;
    const residual = caseResidual(row);
    return [
      row.breakId, row.runId, row.fundAccountId, row.strategyName, row.category, row.status, row.assigneeId ?? row.assignedTo,
      row.team, row.detectedAt, elapsed >= 0 ? Number(formatFixed(elapsed / 3_600_000, 2)) : null, row.ageBand,
      row.slaState, row.slaDueAt, row.followUpDueDate, typeof residual === "string" ? { kind: "decimal" as const, value: residual } : residual,
      caseResidualUnit(row), caseVarianceLabel(row), row.version, exportedAt
    ];
  }));
}
