import type { AccountingIntent, AccountingSimulation, SimulationInput, StatementScope, StatementWorkspace } from "@/lib/api/statement-accounting.api";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";

export interface StatementActions {
  workspace: StatementWorkspace;
  busy: boolean;
  disabledReason?: string;
  preview: AccountingSimulation | null;
  simulate: (input: SimulationInput) => void;
  clearPreview: () => void;
  execute: (input: AccountingIntent) => void;
}

export const scopeLabels: Record<keyof StatementScope, string> = {
  fundProfileId: "Fund profile", ledgerBookId: "Ledger book", fundAccountId: "Fund account",
  entityId: "Entity", periodId: "Accounting period"
};
export const scopeKeys = Object.keys(scopeLabels) as Array<keyof StatementScope>;

export function sameScope(actual: StatementScope, expected: StatementScope) {
  return actual.fundProfileId === expected.fundProfileId &&
    scopeKeys.every(key => actual[key]?.toLowerCase() === expected[key].toLowerCase());
}
export function statementPath(scope: StatementScope, journalEntryId?: string, search = "", posted = false) {
  const params = new URLSearchParams({ ...scope });
  const origin = new URLSearchParams(search);
  if (origin.get("closeReturn") === "1" && scopeKeys.every(key => origin.getAll(key).length === 1 && origin.get(key) === scope[key])) {
    for (const key of ["closeReturn", "workflowId", "workflowVersion", "workflowPeriodId", "asOfDate", "recordScope"]) {
      if (origin.getAll(key).length === 1) params.set(key, origin.get(key)!);
    }
  }
  if (journalEntryId) {
    // The journal detail screen uses periodId for posted-ledger lookup. Preserve the
    // close period separately so this handoff always selects the retained draft.
    params.set("closePeriodId", scope.periodId);
    if (!posted) params.delete("periodId");
    params.set("journalEntryId", journalEntryId);
    return routes.accountingJournalEntryDetail + "?" + params;
  }
  params.set("classification", "1");
  return routes.accountingJournalEntries + "?" + params;
}
