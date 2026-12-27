import { postJson } from "./http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { reconciliationBreakAdjustmentEndpoint } from "@/lib/workstation-endpoints";
import type { ManualJournalEntryDraft, ReconciliationBreakQueueItem } from "@/types";

interface PrepareAdjustment {
  breakId: string;
  expectedVersion: number;
  accountingDate: string;
  periodId: string;
  currency: string;
  debitAccountPath: string;
  creditAccountPath: string;
  reason: string;
  /** Required for a bank case: the server refuses the save if its current proposal differs. */
  proposalFingerprint?: string;
  /** The open item a deposit settles. The server derives it again and refuses the save if it changed. */
  settlementId?: string;
}

export function prepareReconciliationAdjustment(request: PrepareAdjustment) {
  // The server takes the amount from the versioned case or bank proposal, never a browser-rounded number.
  return postJson<{ break: ReconciliationBreakQueueItem; draft: ManualJournalEntryDraft; draftAlreadyExisted: boolean }>(
    reconciliationBreakAdjustmentEndpoint(request.breakId), request, { allowDevelopmentFallback: false });
}

export interface ReconciliationMatchCheckResult {
  break: ReconciliationBreakQueueItem;
  matchCount: number;
  breakCount: number;
  agreesWithRetainedRun: boolean;
  checkedAtUtc: string;
}

/** Compares the statement behind a case with the current books. The result is kept on the case, which stays open. */
export function checkReconciliationMatch(breakId: string, expectedVersion: number) {
  return postJson<ReconciliationMatchCheckResult>(
    routeWithParam(UI_API_ROUTES.ReconciliationBreakMatchCheck, "breakId", breakId), { expectedVersion }, { allowDevelopmentFallback: false });
}
