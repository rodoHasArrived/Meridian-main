import { apiGetJson, apiPostJson } from "@/lib/api/http-client";
import { isApiError } from "@/lib/api-errors";
import { routeWithParam } from "@/lib/endpoint-route";
import { isTaxDecimalText as isExactDecimal } from "@/lib/ledger-tax-results-format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { ExpectLedgerMonthStatementsRequest, LedgerMonthClose } from "@/types/ledger-month-close";

/** A gap or problem in an account's expected statements that a person may accept with a reason. */
export interface StatementGap {
  snapshotId: string;
  exceptionId: string;
  dataset: string;
  kind: string;
  start: string;
  end: string;
}

interface CoverageSnapshot {
  id: string;
  rows: { expectation: { source: { accountId: string; dataset: string } };
    exceptions: { id: string; kind: string; start: string; end: string; disposition: unknown }[] }[];
}

const same = (left: string | null | undefined, right: string | null | undefined) => (left ?? "").toLowerCase() === (right ?? "").toLowerCase();
const path = (route: string, ledgerBookId: string) => routeWithParam(route, "ledgerBookId", ledgerBookId);
const strict = { allowDevelopmentFallback: false } as const;

function checked(month: LedgerMonthClose, ledgerBookId: string, periodId?: string): LedgerMonthClose {
  const checks = month?.accounts?.flatMap(account => account.checks).concat(month.bookChecks) ?? [];
  const open = checks.filter(check => check.status !== "Done" && check.status !== "NotNeeded").length;
  const selected = month?.periods?.filter(row => same(row.periodId, month.periodId)) ?? [];
  if (!same(month?.ledgerBookId, ledgerBookId) || !Array.isArray(month.accounts) || (periodId && !same(month.periodId, periodId)) ||
      !Array.isArray(month.periods) || !Array.isArray(month.notes) || !Array.isArray(month.bookChecks) ||
      (month.periodId ? selected.length !== 1 : month.periods.length > 0) ||
      (month.status === "Locked") !== (selected[0]?.status === "HardClosed") ||
      open !== month.openChecks || (month.status === "ReadyToLock" && open > 0) ||
      (month.trialBalance && ![month.trialBalance.debits, month.trialBalance.credits].every(isExactDecimal))) {
    throw new Error("Meridian returned an incomplete or mismatched month. Reload it.");
  }
  return month;
}

/** Reads what one month still needs. Without a period the server picks the earliest one that is not locked. */
export async function getLedgerMonthClose(ledgerBookId: string, periodId: string | undefined, signal: AbortSignal) {
  const suffix = periodId ? `?${new URLSearchParams({ periodId })}` : "";
  return checked(await apiGetJson<LedgerMonthClose>(`${path(UI_API_ROUTES.LedgerMonthClose, ledgerBookId)}${suffix}`, { ...strict, signal, requireCompleteResponse: true }), ledgerBookId, periodId);
}

/** Lists the statements an account needs for the whole month. Statements already listed stay as they are. */
export async function expectLedgerMonthStatements(ledgerBookId: string, request: ExpectLedgerMonthStatementsRequest, signal: AbortSignal) {
  return checked(await apiPostJson<LedgerMonthClose>(path(UI_API_ROUTES.LedgerMonthCloseExpectedStatements, ledgerBookId), request,
    { ...strict, signal }), ledgerBookId, request.periodId);
}

/** Closes a month to ordinary posting. It does not lock it. */
export async function closeLedgerMonthToPosting(periodId: string, signal: AbortSignal) {
  // The server records the signed-in user, whatever is sent here.
  await apiPostJson(routeWithParam(UI_API_ROUTES.LedgerPeriodClose, "periodId", periodId), { closeKind: "SoftClose", closedBy: "signed-in user" }, { ...strict, signal });
}

/** Reads the open gaps of one account. An account without expected statements has none. */
export async function getStatementGaps(month: LedgerMonthClose, accountId: string, signal: AbortSignal): Promise<StatementGap[]> {
  const query = new URLSearchParams({ fundProfileId: month.fundProfileId, ledgerBookId: month.ledgerBookId, fundAccountId: accountId, periodId: month.periodId ?? "" });
  try {
    const snapshot = await apiGetJson<CoverageSnapshot>(`${UI_API_ROUTES.ReconciliationSourceCoverage}?${query}`, { ...strict, signal });
    return snapshot.rows.filter(row => same(row.expectation.source.accountId, accountId)).flatMap(row => row.exceptions
      .filter(gap => !gap.disposition)
      .map(gap => ({ snapshotId: snapshot.id, exceptionId: gap.id, dataset: row.expectation.source.dataset, kind: gap.kind, start: gap.start, end: gap.end })));
  } catch (error) {
    if (isApiError(error) && error.status === 404) return [];
    throw error;
  }
}

/** Accepts one gap. The reason stays with the evidence, and a changed statement asks for a new decision. */
export async function acceptStatementGap(gap: StatementGap, rationale: string, signal: AbortSignal) {
  await apiPostJson(UI_API_ROUTES.ReconciliationSourceCoverageAccept, { snapshotId: gap.snapshotId, exceptionId: gap.exceptionId, rationale }, { ...strict, signal });
}
