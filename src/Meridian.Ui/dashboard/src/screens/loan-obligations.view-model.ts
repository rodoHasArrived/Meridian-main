/**
 * Presentation for one facility's due obligations (Portfolio → Loan book).
 *
 * The server owns every figure: the projection run supplies the expected amounts and the
 * retained receipts supply the covered amounts. This file only labels them. It never derives a
 * received amount from an expected one, never sums across currencies, and passes `DateOnly`
 * strings through unparsed so a due date cannot shift with the browser's time zone.
 */

import { formatCurrency } from "@/lib/format";
import type {
  LoanObligation,
  LoanObligationFulfillment,
  LoanObligationUnattributedReceipt
} from "@/types/direct-lending.types";

export type LoanObligationTone = "default" | "success" | "warning" | "danger";

export interface LoanObligationRowViewModel {
  id: string;
  dueDate: string;
  component: string;
  expectedLabel: string;
  coveredLabel: string;
  outstandingLabel: string;
  statusLabel: string;
  statusTone: LoanObligationTone;
  timingLabel: string;
  amendmentLabel: string | null;
  receiptsLabel: string;
  ariaLabel: string;
}

export interface LoanObligationTotalViewModel {
  id: string;
  label: string;
  expectedLabel: string;
  coveredLabel: string;
  outstandingLabel: string;
  pastDueLabel: string;
  excessLabel: string | null;
}

export interface LoanObligationUnattributedViewModel {
  id: string;
  settlementDate: string;
  amountLabel: string;
  reasonLabel: string;
  detail: string;
  reference: string;
}

export interface LoanObligationsViewModel {
  available: boolean;
  statusTone: LoanObligationTone;
  statusTitle: string;
  statusDetail: string;
  basisLabel: string | null;
  priorBasisLabel: string | null;
  methodLabel: string;
  rows: LoanObligationRowViewModel[];
  totals: LoanObligationTotalViewModel[];
  unattributed: LoanObligationUnattributedViewModel[];
  retired: { id: string; label: string }[];
  reconciliationLabel: string | null;
  reconciliationTone: LoanObligationTone;
  warnings: string[];
  pastDueCount: number;
  announcement: string;
}

const REASON_LABELS: Record<string, string> = {
  ExceedsExpected: "Exceeds expected",
  CurrencyMismatch: "Different currency",
  NoObligationInWindow: "No obligation in window",
  HeldAsUnapplied: "Held, not applied",
  Unallocated: "No component named",
  InvalidAllocation: "Invalid allocation",
  UnsupportedAllocation: "Unsupported allocation",
  PossibleDuplicate: "Possible duplicate",
  Reversed: "Reversed"
};

function money(amount: number | null | undefined, currency: string): string {
  // Always the obligation's own currency at two decimals; a missing figure is never shown as zero.
  return typeof amount === "number" && currency.trim() ? formatCurrency(amount, { currency: currency.trim().toUpperCase(), minimumFractionDigits: 2 }) : "Not available";
}

function status(row: LoanObligation): { label: string; tone: LoanObligationTone } {
  switch (row.fulfillmentStatus) {
    case "Fulfilled":
      return { label: row.daysLate ? `Covered, ${row.daysLate} day${row.daysLate === 1 ? "" : "s"} late` : "Covered", tone: row.daysLate ? "warning" : "success" };
    case "Partial":
      return { label: row.timingStatus === "PastDue" ? "Partly covered, past due" : "Partly covered", tone: row.timingStatus === "PastDue" ? "danger" : "warning" };
    case "NothingDue":
      return { label: "Nothing due", tone: "default" };
    case "Unfulfilled":
      return row.timingStatus === "PastDue"
        ? { label: "Not received, past due", tone: "danger" }
        : row.timingStatus === "DueToday" ? { label: "Due today", tone: "warning" } : { label: "Not yet due", tone: "default" };
    default:
      return { label: String(row.fulfillmentStatus), tone: "default" };
  }
}

function timing(row: LoanObligation): string {
  if (row.timingStatus === "PastDue") return row.daysPastDue > 0 ? `${row.daysPastDue} day${row.daysPastDue === 1 ? "" : "s"} past due` : "Past due date";
  if (row.timingStatus === "DueToday") return "Due today";
  return "Upcoming";
}

function unattributedRow(item: LoanObligationUnattributedReceipt, index: number): LoanObligationUnattributedViewModel {
  return {
    id: `${item.cashTransactionId}:${item.paymentAllocationId ?? ""}:${item.reason}:${index}`,
    settlementDate: item.settlementDate,
    amountLabel: money(item.amount, item.currency),
    reasonLabel: REASON_LABELS[item.reason] ?? item.reason,
    detail: item.detail,
    reference: item.externalRef?.trim() || item.cashTransactionId
  };
}

export function buildLoanObligationsViewModel(view: LoanObligationFulfillment | null): LoanObligationsViewModel {
  const empty: LoanObligationsViewModel = {
    available: false,
    statusTone: "default",
    statusTitle: "Obligations not loaded",
    statusDetail: "Select a facility to read its due obligations.",
    basisLabel: null,
    priorBasisLabel: null,
    methodLabel: "",
    rows: [],
    totals: [],
    unattributed: [],
    retired: [],
    reconciliationLabel: null,
    reconciliationTone: "default",
    warnings: [],
    pastDueCount: 0,
    announcement: ""
  };
  if (!view || typeof view !== "object" || !Array.isArray(view.obligations)) return empty;

  const rows = view.obligations.map((row): LoanObligationRowViewModel => {
    const state = status(row);
    const amendment = typeof row.priorExpectedAmount === "number"
      ? `Was ${money(row.priorExpectedAmount, row.currency)} under the prior terms`
      : null;
    const receipts = row.receipts.length === 0
      ? "No receipt"
      : row.receipts.map((slice) => `${slice.settlementDate} ${money(slice.amount, row.currency)}${slice.source === "HeldCashApplication" ? " (held cash applied)" : ""}`).join("; ");
    return {
      id: row.projectedCashFlowId,
      dueDate: row.dueDate,
      component: row.component,
      expectedLabel: money(row.expectedAmount, row.currency),
      coveredLabel: money(row.attributedAmount, row.currency),
      outstandingLabel: money(row.outstandingAmount, row.currency),
      statusLabel: state.label,
      statusTone: state.tone,
      timingLabel: timing(row),
      amendmentLabel: amendment,
      receiptsLabel: receipts,
      ariaLabel: `${row.component} due ${row.dueDate}: expected ${money(row.expectedAmount, row.currency)}, covered ${money(row.attributedAmount, row.currency)}, outstanding ${money(row.outstandingAmount, row.currency)}. ${state.label}.`
    };
  });

  const pastDueCount = view.obligations.filter((row) => row.timingStatus === "PastDue" && row.outstandingAmount > 0).length;
  const unavailable = view.status === "Unavailable";
  const basis = view.basis;
  const reconciliation = view.reconciliation;
  return {
    available: !unavailable,
    statusTone: unavailable ? "warning" : pastDueCount > 0 ? "danger" : view.status === "Partial" ? "warning" : "success",
    statusTitle: unavailable ? "Obligations unavailable" : pastDueCount > 0 ? `${pastDueCount} past-due obligation${pastDueCount === 1 ? "" : "s"} outstanding` : "No past-due amount outstanding",
    statusDetail: view.statusDetail,
    basisLabel: basis ? `Projection run ${basis.projectionRunId} · terms v${basis.loanTermsVersion} · ${basis.engineVersion} · projected as of ${basis.projectionAsOf}` : null,
    priorBasisLabel: view.priorBasis ? `Prior terms v${view.priorBasis.loanTermsVersion} · run ${view.priorBasis.projectionRunId}` : null,
    methodLabel: `As of ${view.asOf}, ${view.horizonDays} days ahead. Receipts are attributed oldest-due-first within each component and currency (${view.attributionMethod}); this is coverage for review, not a posting or a reconciliation result.`,
    rows,
    totals: view.totals.map((total) => ({
      id: `${total.component}:${total.currency}`,
      label: `${total.component} (${total.currency})`,
      expectedLabel: money(total.expectedAmount, total.currency),
      coveredLabel: money(total.attributedAmount, total.currency),
      outstandingLabel: money(total.outstandingAmount, total.currency),
      pastDueLabel: money(total.pastDueOutstandingAmount, total.currency),
      excessLabel: total.excessAmount > 0 ? money(total.excessAmount, total.currency) : null
    })),
    unattributed: view.unattributedReceipts.map(unattributedRow),
    retired: view.retiredObligations.map((item) => ({
      id: item.projectedCashFlowId,
      label: `${item.flowType} due ${item.dueDate}: ${money(item.expectedAmount, item.currency)} (prior run ${item.projectionRunId})`
    })),
    reconciliationLabel: reconciliation
      ? `Latest reconciliation run ${reconciliation.reconciliationRunId}${reconciliation.asOfDate ? ` as of ${reconciliation.asOfDate}` : ""}: ${reconciliation.matchedCount} matched, ${reconciliation.unmatchedCount} unmatched, ${reconciliation.openExceptionCount} open exception${reconciliation.openExceptionCount === 1 ? "" : "s"}.`
      : unavailable ? null : "No reconciliation run is retained for this facility.",
    reconciliationTone: reconciliation && (reconciliation.openExceptionCount > 0 || !reconciliation.usesCurrentProjection) ? "warning" : "default",
    warnings: view.warnings,
    pastDueCount,
    announcement: unavailable ? "Obligations unavailable." : `${rows.length} obligations loaded; ${pastDueCount} past due.`
  };
}
