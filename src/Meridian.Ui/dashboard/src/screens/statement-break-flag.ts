// "Flag break" in the statement matcher. Every unmatched record already belongs to an open break case,
// so flagging starts its investigation through the governed bulk casework path: dry run, then execute
// exactly the reviewed cases.
import { dryRunReconciliationBreakBulkAction, executeReconciliationBreakBulkAction } from "@/lib/api";
import type { ReconciliationBreakQueueItem, ReconciliationBulkCaseworkRequest, ReconciliationBulkCaseworkResult } from "@/types";
import { caseCommandRestriction } from "./reconciliation-break-lifecycle";
import { BULK_TRIAGE_MAX_BREAKS, BULK_TRIAGE_SOURCE, newBulkOperationId } from "./reconciliation-bulk-triage";

export interface FlagSelection { breakId: string; version: number }

export function isFlaggedBreak(item: ReconciliationBreakQueueItem): boolean {
  return item.lifecycleState === "Investigating" || item.lifecycleState === "AwaitingEvidence";
}

/** Why the selected cases cannot be flagged, or null when they can. */
export function flagRestriction(
  selection: readonly FlagSelection[], cases: ReadonlyMap<string, ReconciliationBreakQueueItem>, operatorId: string | null
): string | null {
  if (!selection.length) return "Select at least one record to flag.";
  if (selection.length > BULK_TRIAGE_MAX_BREAKS) return `Select at most ${BULK_TRIAGE_MAX_BREAKS} cases.`;
  const items = selection.map(row => cases.get(row.breakId));
  if (items.some(item => !item)) return "A selected case is not in the current queue. Open casework to investigate it.";
  if (items.some(item => isFlaggedBreak(item!))) return "A selected case is already flagged for investigation.";
  const restriction = items.map(item => caseCommandRestriction(item!, "TransitionStatus")).find(Boolean);
  if (restriction) return restriction;
  if (!operatorId && items.some(item => !item!.assignedTo?.trim())) return "Investigation needs an owner. Sign in or assign the case first.";
  return null;
}

function covers(result: ReconciliationBulkCaseworkResult, breakIds: readonly string[]): boolean {
  const returned = new Set(result.results.map(entry => entry.breakId));
  return result.results.length === breakIds.length && breakIds.every(id => returned.has(id));
}

async function flagGroup(group: readonly FlagSelection[], reason: string, assignee: string | null): Promise<void> {
  const operationId = newBulkOperationId();
  const breakIds = group.map(row => row.breakId);
  const request = (dryRun: boolean, previewBulkActionId?: string): ReconciliationBulkCaseworkRequest => {
    const commandId = `${operationId}:${dryRun ? "dry-run" : "execute"}`;
    return {
      breakIds, action: "TransitionStatus", status: "Investigating",
      // The server replaces the actor and source with the authenticated session.
      actor: assignee ?? "workstation-operator", source: BULK_TRIAGE_SOURCE,
      commandId, correlationId: operationId, idempotencyKey: commandId, dryRun,
      allowPartialSuccess: dryRun, maxCaseCount: BULK_TRIAGE_MAX_BREAKS, reason, note: reason,
      ...(assignee ? { assignee } : {}), ...(previewBulkActionId ? { previewBulkActionId } : {})
    };
  };
  const checked = await dryRunReconciliationBreakBulkAction(request(true));
  const versions = new Map(group.map(row => [row.breakId, row.version]));
  if (!checked.dryRun || !covers(checked, breakIds)) throw new Error("The check did not cover the selected cases. Nothing was changed.");
  const refused = checked.results.find(entry => !entry.wouldSucceed || entry.error);
  if (refused) throw new Error(refused.error?.trim() || "A selected case cannot be flagged. Nothing was changed.");
  if (checked.results.some(entry => entry.item?.version !== versions.get(entry.breakId)))
    throw new Error("A selected case changed. Refresh the cases and review the selection.");
  const saved = await executeReconciliationBreakBulkAction(request(false, checked.bulkActionId));
  const failed = saved.results.find(entry => !entry.succeeded);
  if (saved.dryRun || !covers(saved, breakIds) || failed)
    throw new Error(failed?.error?.trim() || "The flag could not be confirmed. Refresh the cases to verify.");
}

/** Cases that already have an owner keep it; the signed-in operator takes only the unowned ones. */
export async function flagBreaks(
  selection: readonly FlagSelection[], cases: ReadonlyMap<string, ReconciliationBreakQueueItem>, reason: string, operatorId: string | null
): Promise<void> {
  const owned = selection.filter(row => cases.get(row.breakId)?.assignedTo?.trim());
  const unowned = selection.filter(row => !owned.includes(row));
  if (owned.length) await flagGroup(owned, reason, null);
  if (unowned.length) await flagGroup(unowned, reason, operatorId);
}
