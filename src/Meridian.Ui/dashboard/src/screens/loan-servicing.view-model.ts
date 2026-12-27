/**
 * Presentation rules for loan servicing: labels for the host's numeric enums, the payment
 * allocation the server calculated, and the receipts and journals a command left behind.
 * Amounts are never recalculated here.
 */
import { formatCurrencyAmount, VALUE_STATE_LABELS } from "@/lib/format";
import { loanCurrencyLabel, loanStatusLabel } from "@/screens/loan-book-screen.view-model";
import type { LoanCurrency } from "@/types/direct-lending.types";
import type {
  LoanBalances,
  LoanCashTransaction,
  LoanJournal,
  LoanPaymentAllocation,
  LoanPaymentPreview,
  LoanPaymentResolution,
  LoanReconciliationException,
  LoanReconciliationResult,
  LoanServicingState
} from "@/types/loan-servicing.types";

export function loanMoney(value: number | null | undefined, currency: LoanCurrency | null | undefined): string {
  return formatCurrencyAmount(value ?? null, loanCurrencyLabel(currency));
}

/** Local calendar date, because an operator enters the date they are looking at. */
export function todayIso(now = new Date()): string {
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
}

const ALLOCATION_LABELS: Record<string, string> = {
  InterestAccrued: "Interest",
  CommitmentFeeAccrued: "Commitment fee",
  FeeBalance: "Fees",
  PenaltyAccrued: "Penalty",
  PrincipalOutstanding: "Principal",
  PrincipalPrepayment: "Principal prepayment",
  PrepaidInterest: "Prepaid interest",
  UnappliedCash: "Held as unapplied cash"
};

/** An unrecognised target is shown as the server named it rather than dropped. */
export function allocationLabel(targetType: string): string {
  return ALLOCATION_LABELS[targetType] ?? targetType;
}

export interface AllocationLine {
  id: string;
  label: string;
  amount: number;
}

/** Every non-zero part of the payment, so the lines account for all of the cash. */
export function resolutionLines(resolution: LoanPaymentResolution): AllocationLine[] {
  const parts: Array<[string, number]> = [
    ["InterestAccrued", resolution.breakdown.toInterest],
    ["CommitmentFeeAccrued", resolution.breakdown.toCommitmentFee],
    ["FeeBalance", resolution.breakdown.toFees],
    ["PenaltyAccrued", resolution.breakdown.toPenalty],
    ["PrincipalOutstanding", resolution.breakdown.toPrincipal],
    ["PrincipalPrepayment", resolution.excessToPrincipal],
    ["PrepaidInterest", resolution.excessToPrepaidInterest],
    ["UnappliedCash", resolution.unappliedAmount]
  ];
  return parts.filter(([, amount]) => amount !== 0).map(([id, amount]) => ({ id, label: allocationLabel(id), amount }));
}

/**
 * Whether a second preview would record the same thing the operator reviewed. The servicing revision
 * alone is not enough to refuse: an unrelated revision that leaves the allocation unchanged is fine.
 */
export function sameAllocation(reviewed: LoanPaymentPreview, current: LoanPaymentPreview): boolean {
  return JSON.stringify([reviewed.resolution, reviewed.balancesAfter, reviewed.warnings.map((warning) => warning.code)])
    === JSON.stringify([current.resolution, current.balancesAfter, current.warnings.map((warning) => warning.code)]);
}

const BALANCES: Array<[keyof LoanBalances, string]> = [
  ["principalOutstanding", "Principal"],
  ["interestAccruedUnpaid", "Interest"],
  ["commitmentFeeAccruedUnpaid", "Commitment fee"],
  ["feesAccruedUnpaid", "Fees"],
  ["penaltyAccruedUnpaid", "Penalty"],
  ["prepaidInterest", "Prepaid interest (owed to borrower)"],
  ["unappliedCash", "Unapplied cash (owed to borrower)"]
];

/** Balances a payment changes; an unchanged balance is left out of the before/after list. */
export function changedBalances(before: LoanBalances, after: LoanBalances) {
  return BALANCES.filter(([key]) => before[key] !== after[key])
    .map(([key, label]) => ({ id: key, label, before: before[key], after: after[key] }));
}

export function balanceFigures(state: LoanServicingState, currency: LoanCurrency) {
  return [
    { id: "available", label: "Available to draw", value: loanMoney(state.availableToDraw, currency) },
    // Principal and interest always show; the other balances only when they carry an amount.
    ...BALANCES.filter(([key]) => key === "principalOutstanding" || key === "interestAccruedUnpaid" || state.balances[key] !== 0)
      .map(([key, label]) => ({ id: key, label, value: loanMoney(state.balances[key], currency) }))
  ];
}

export interface LoanReceiptRow {
  id: string;
  date: string;
  type: string;
  amount: string;
  reference: string;
  allocation: string;
  voided: boolean;
}

/** "MixedPayment" → "Mixed payment". */
export function readableName(value: string): string {
  const spaced = value.replace(/([a-z0-9])([A-Z])/g, "$1 $2").toLowerCase();
  return spaced.charAt(0).toUpperCase() + spaced.slice(1);
}

export function buildReceiptRows(transactions: LoanCashTransaction[], allocations: LoanPaymentAllocation[]): LoanReceiptRow[] {
  return [...transactions]
    .sort((left, right) => right.effectiveDate.localeCompare(left.effectiveDate) || right.recordedAt.localeCompare(left.recordedAt))
    .map((transaction) => {
      const parts = allocations
        .filter((allocation) => allocation.cashTransactionId === transaction.cashTransactionId)
        .sort((left, right) => left.allocationSequenceNumber - right.allocationSequenceNumber);
      return {
        id: transaction.cashTransactionId,
        date: transaction.effectiveDate,
        type: readableName(transaction.transactionType),
        amount: loanMoney(transaction.amount, transaction.currency),
        reference: transaction.externalRef?.trim() || "No reference",
        allocation: parts.length > 0
          ? parts.map((part) => `${allocationLabel(part.targetType)} ${loanMoney(part.allocatedAmount, transaction.currency)}`).join(" · ")
          : "No allocation retained",
        voided: transaction.isVoided
      };
    });
}

const JOURNAL_STATUSES = ["Draft", "Posted", "Failed"];

export function journalStatus(status: string | number): string {
  return typeof status === "number" ? JOURNAL_STATUSES[status] ?? `Unknown (${status})` : status;
}

export function sortJournals(journals: LoanJournal[]): LoanJournal[] {
  return [...journals].sort((left, right) => right.accountingDate.localeCompare(left.accountingDate) || right.recordedAt.localeCompare(left.recordedAt));
}

const MATCH_LABELS: Record<string, string> = {
  Matched: "Matched",
  MissingCash: "Expected, no cash found",
  UnexpectedCash: "Cash with nothing expected",
  LedgerCoverageUnavailable: "Ledger not available to compare"
};

export function matchLabel(status: string): string {
  return MATCH_LABELS[status] ?? readableName(status);
}

export interface LoanReconciliationRow {
  id: string;
  label: string;
  matched: boolean;
  expected: string;
  actual: string;
  variance: string;
  dates: string;
  notes: string;
  exception: LoanReconciliationException | null;
}

/** Exceptions are listed for every loan by the host; only those of this run's results are kept. */
export function buildReconciliationRows(
  results: LoanReconciliationResult[],
  exceptions: LoanReconciliationException[],
  currency: LoanCurrency
): LoanReconciliationRow[] {
  const byResult = new Map(exceptions.map((exception) => [exception.reconciliationResultId, exception]));
  return results
    .map((result) => {
      const money = (value: number | null) => value === null ? VALUE_STATE_LABELS.unavailable : loanMoney(value, result.currency ?? currency);
      return {
        id: result.reconciliationResultId,
        label: matchLabel(result.matchStatus),
        matched: result.matchStatus === "Matched",
        expected: money(result.expectedAmount),
        actual: money(result.actualAmount),
        variance: money(result.varianceAmount),
        dates: [result.expectedDate ? `expected ${result.expectedDate}` : "", result.actualDate ? `received ${result.actualDate}` : ""].filter(Boolean).join(" · "),
        notes: (result.notes ?? []).join(" "),
        exception: byResult.get(result.reconciliationResultId) ?? null
      };
    })
    .sort((left, right) => Number(left.matched) - Number(right.matched));
}

export const isOpenException = (exception: LoanReconciliationException | null): boolean =>
  exception !== null && !exception.resolvedAt;

/** Draft and approved loans are activated; every other status is already in or past servicing. */
export function canActivate(status: LoanServicingState["status"]): boolean {
  return ["draft", "approved"].includes(loanStatusLabel(status).toLowerCase());
}

export const isActive = (status: LoanServicingState["status"]) => loanStatusLabel(status).toLowerCase() === "active";

export type LoanAdjustment = "fee" | "applyCash" | "refundCash" | "addCollateral" | "revalueCollateral" | "removeCollateral" | "pik" | "status" | "restructure" | "writeOff";

/** Statuses an operator may choose for a loan in servicing: Active, Suspended, Matured, Closed, Defaulted, NonPerforming, Workout. */
export const STATUS_TARGETS = [2, 3, 4, 5, 6, 7, 8];

/** Only actions that can do something for this loan now. The server still decides each one. */
export function adjustmentsFor(state: LoanServicingState): LoanAdjustment[] {
  // Before activation only collateral can be recorded; a closed loan can only have its status changed.
  const started = !canActivate(state.status);
  const closed = loanStatusLabel(state.status).toLowerCase() === "closed";
  if (closed) return ["status"];
  const hasCollateral = (state.collateral?.length ?? 0) > 0;
  const owesPrincipal = state.balances.principalOutstanding > 0;
  return [
    ...(started ? ["fee"] as const : []),
    ...(isActive(state.status) && state.balances.unappliedCash > 0 ? ["applyCash", "refundCash"] as const : []),
    "addCollateral",
    ...(hasCollateral ? ["revalueCollateral", "removeCollateral"] as const : []),
    ...(started ? ["pik", "status", "restructure"] as const : []),
    ...(started && owesPrincipal ? ["writeOff"] as const : [])
  ];
}
