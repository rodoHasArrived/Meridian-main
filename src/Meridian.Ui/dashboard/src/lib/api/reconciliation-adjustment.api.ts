import { postJson } from "./http-client";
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
}

export function prepareReconciliationAdjustment(request: PrepareAdjustment) {
  // The server takes the amount from the versioned case, never a browser-rounded number.
  return postJson<{ break: ReconciliationBreakQueueItem; draft: ManualJournalEntryDraft; draftAlreadyExisted: boolean }>(
    reconciliationBreakAdjustmentEndpoint(request.breakId), request, { allowDevelopmentFallback: false });
}
