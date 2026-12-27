import type { OperationsCloseChecklistTask } from "@/types";
import type { OperationsContinuityChecklistSummary, OperationsContinuityTone } from "./operations-continuity-screen.view-model";
import { formatDate } from "./operations-continuity-screen.date-format";
import { isChecklistTaskReady, isChecklistTaskBlocked } from "./operations-continuity-screen.workflow-selection";

export function buildChecklistSummary(tasks: OperationsCloseChecklistTask[],
  gateLabel: (gate: OperationsCloseChecklistTask["gate"]) => string): OperationsContinuityChecklistSummary {
  const readyCount = tasks.filter(isChecklistTaskReady).length;
  const blockedCount = tasks.filter(isChecklistTaskBlocked).length;
  const acknowledgementCount = tasks.filter((task) => Boolean(task.acknowledgedAtUtc)).length;
  const approvalCount = tasks.reduce((total, task) => total + Math.max(0, task.requiredApprovalCount ?? 0), 0);
  const evidenceCount = tasks.filter((task) => Boolean(task.evidencePointer?.trim())).length;
  const dueSoon = tasks
    .filter((task) => task.dueDate && !isChecklistTaskReady(task))
    .sort((left, right) => String(left.dueDate).localeCompare(String(right.dueDate)))[0] ?? null;
  const tone: OperationsContinuityTone = blockedCount > 0
    ? "blocked"
    : tasks.length > 0 && readyCount === tasks.length
      ? "ready"
      : tasks.length > 0
        ? "review"
        : "neutral";

  return {
    taskCountLabel: `${tasks.length} close task${tasks.length === 1 ? "" : "s"}`,
    readyCountLabel: `${readyCount} ready`,
    blockedCountLabel: `${blockedCount} blocked`,
    acknowledgementCountLabel: `${acknowledgementCount} acknowledged`,
    approvalCountLabel: approvalCount === 0
      ? "No control approvals required"
      : `${approvalCount} control approval${approvalCount === 1 ? "" : "s"} required`,
    evidenceCountLabel: `${evidenceCount}/${tasks.length} evidence pointer${tasks.length === 1 ? "" : "s"}`,
    dueSoonLabel: dueSoon?.dueDate ? `Next due ${formatDate(dueSoon.dueDate)}: ${dueSoon.label || gateLabel(dueSoon.gate)}` : "No open due dates",
    statusTone: tone
  };
}
