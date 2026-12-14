/**
 * Presentation for the book-wide debt-service agenda (Portfolio → Loan book).
 *
 * The server owns every figure: each row is one loan's own obligation view. This file filters and
 * labels. It never sums across currencies, never derives a received amount from an expected one,
 * never treats a passed due date as covered, and passes `DateOnly` strings through unparsed.
 */

import { formatCurrency } from "@/lib/format";
import type {
  LoanObligationAgenda,
  LoanObligationAgendaAttention,
  LoanObligationAgendaItem
} from "@/types/direct-lending.types";

export type LoanObligationAgendaTone = "default" | "success" | "warning" | "danger";
export type LoanObligationAgendaFilter = "attention" | "outstanding" | "all";

export const AGENDA_FILTERS: { id: LoanObligationAgendaFilter; label: string }[] = [
  { id: "attention", label: "Needs attention" },
  { id: "outstanding", label: "Outstanding" },
  { id: "all", label: "All in window" }
];

export interface LoanObligationAgendaRowViewModel {
  id: string;
  loanId: string;
  facilityLabel: string;
  dueDate: string;
  component: string;
  expectedLabel: string;
  coveredLabel: string;
  outstandingLabel: string;
  amendmentLabel: string | null;
  attentionLabel: string;
  attentionTone: LoanObligationAgendaTone;
  detailLabel: string;
  ariaLabel: string;
}

export interface LoanObligationAgendaTotalViewModel {
  id: string;
  label: string;
  loansLabel: string;
  expectedLabel: string;
  coveredLabel: string;
  outstandingLabel: string;
  pastDueLabel: string;
  excessLabel: string | null;
}

export interface LoanObligationAgendaLoanNoticeViewModel {
  id: string;
  loanId: string;
  label: string;
  detail: string;
  tone: LoanObligationAgendaTone;
}

export interface LoanObligationAgendaViewModel {
  loaded: boolean;
  statusTone: LoanObligationAgendaTone;
  statusTitle: string;
  statusDetail: string;
  methodLabel: string;
  counts: Record<LoanObligationAgendaFilter, number>;
  rows: LoanObligationAgendaRowViewModel[];
  totals: LoanObligationAgendaTotalViewModel[];
  loanNotices: LoanObligationAgendaLoanNoticeViewModel[];
  warnings: string[];
  emptyText: string;
  announcement: string;
}

const ATTENTION: Record<string, { label: string; tone: LoanObligationAgendaTone }> = {
  PastDue: { label: "Past due", tone: "danger" },
  DueToday: { label: "Due today", tone: "warning" },
  DueSoon: { label: "Due soon", tone: "warning" },
  Covered: { label: "Covered", tone: "success" },
  Scheduled: { label: "Scheduled", tone: "default" }
};

const NEEDS_ATTENTION = new Set<LoanObligationAgendaAttention>(["PastDue", "DueToday", "DueSoon"]);

function money(amount: number | null | undefined, currency: string): string {
  // Always the obligation's own currency; a missing figure is never shown as zero.
  return typeof amount === "number" && currency.trim() ? formatCurrency(amount, { currency: currency.trim().toUpperCase(), minimumFractionDigits: 2 }) : "Not available";
}

function plural(count: number, word: string): string {
  return `${count} ${word}${count === 1 ? "" : "s"}`;
}

function matches(item: LoanObligationAgendaItem, filter: LoanObligationAgendaFilter): boolean {
  if (filter === "attention") return NEEDS_ATTENTION.has(item.attention);
  if (filter === "outstanding") return item.outstandingAmount > 0;
  return true;
}

function detail(item: LoanObligationAgendaItem): string {
  if (item.attention === "PastDue") return item.daysPastDue > 0 ? `${plural(item.daysPastDue, "day")} past due` : "Past due date";
  if (item.fulfillmentStatus === "Fulfilled") return item.daysLate ? `Covered ${plural(item.daysLate, "day")} late` : "Covered on time";
  if (item.fulfillmentStatus === "Partial") return "Partly covered";
  if (item.fulfillmentStatus === "NothingDue") return "Nothing due";
  return item.receiptCount === 0 ? "No receipt yet" : "Not covered";
}

export function buildLoanObligationAgendaViewModel(
  agenda: LoanObligationAgenda | null,
  filter: LoanObligationAgendaFilter = "attention"
): LoanObligationAgendaViewModel {
  const empty: LoanObligationAgendaViewModel = {
    loaded: false,
    statusTone: "default",
    statusTitle: "Agenda not loaded",
    statusDetail: "",
    methodLabel: "",
    counts: { attention: 0, outstanding: 0, all: 0 },
    rows: [],
    totals: [],
    loanNotices: [],
    warnings: [],
    emptyText: "",
    announcement: ""
  };
  if (!agenda || typeof agenda !== "object" || !Array.isArray(agenda.items) || !Array.isArray(agenda.loans)) return empty;

  const counts = {
    attention: agenda.items.filter((item) => matches(item, "attention")).length,
    outstanding: agenda.items.filter((item) => matches(item, "outstanding")).length,
    all: agenda.items.length
  };
  const pastDue = agenda.items.filter((item) => item.attention === "PastDue").length;
  const unavailable = agenda.status === "Unavailable";

  const rows = agenda.items.filter((item) => matches(item, filter)).map((item): LoanObligationAgendaRowViewModel => {
    const attention = ATTENTION[item.attention] ?? { label: String(item.attention), tone: "default" as const };
    const facility = item.facilityName?.trim() || item.loanId;
    const rowDetail = detail(item);
    return {
      id: `${item.loanId}:${item.projectedCashFlowId}`,
      loanId: item.loanId,
      facilityLabel: facility,
      dueDate: item.dueDate,
      component: item.component,
      expectedLabel: money(item.expectedAmount, item.currency),
      coveredLabel: money(item.attributedAmount, item.currency),
      outstandingLabel: money(item.outstandingAmount, item.currency),
      amendmentLabel: typeof item.priorExpectedAmount === "number" ? `Was ${money(item.priorExpectedAmount, item.currency)} under prior terms` : null,
      attentionLabel: attention.label,
      attentionTone: attention.tone,
      detailLabel: rowDetail,
      ariaLabel: `${facility}, ${item.component} due ${item.dueDate}: expected ${money(item.expectedAmount, item.currency)}, covered ${money(item.attributedAmount, item.currency)}, outstanding ${money(item.outstandingAmount, item.currency)}. ${attention.label}, ${rowDetail}. Select to open the facility's obligations.`
    };
  });

  const loanNotices = agenda.loans
    .filter((loan) => loan.viewStatus !== "Current")
    .map((loan): LoanObligationAgendaLoanNoticeViewModel => ({
      id: loan.loanId,
      loanId: loan.loanId,
      label: `${loan.facilityName?.trim() || loan.loanId} · ${loan.viewStatus === "ReadFailed" ? "could not be read" : loan.viewStatus === "Unavailable" ? "no established obligations" : "review warnings"}`,
      detail: [loan.statusDetail, ...loan.warnings].filter(Boolean).join(" "),
      tone: loan.viewStatus === "Partial" ? "warning" : "danger"
    }));

  const partial = agenda.status === "Partial";
  const scope = partial ? "in reviewed facilities" : "across the book";
  const filterLabel = filter === "attention" ? "needing attention" : filter === "outstanding" ? "with an amount outstanding" : "in the window";
  return {
    loaded: true,
    statusTone: unavailable ? "warning" : pastDue > 0 ? "danger" : agenda.status === "Partial" ? "warning" : "success",
    statusTitle: unavailable
      ? "Obligations unavailable"
      : pastDue > 0 ? `${plural(pastDue, "past-due obligation")} outstanding ${scope}` : `No past-due amount outstanding ${scope}`,
    statusDetail: agenda.statusDetail,
    methodLabel: `As of ${agenda.asOf}, ${agenda.horizonDays} days ahead; "due soon" means outstanding within ${plural(agenda.dueSoonDays, "day")}. Each row is the facility's own obligation view (${agenda.attributionMethod}): coverage for review, not a posting or a reconciliation result.`,
    counts,
    rows,
    totals: agenda.totals.map((total) => ({
      id: `${total.currency}:${total.component}`,
      label: `${total.component} (${total.currency})`,
      loansLabel: `${total.loanCount} ${total.loanCount === 1 ? "facility" : "facilities"}, ${plural(total.obligationCount, "obligation")}`,
      expectedLabel: money(total.expectedAmount, total.currency),
      coveredLabel: money(total.attributedAmount, total.currency),
      outstandingLabel: money(total.outstandingAmount, total.currency),
      pastDueLabel: money(total.pastDueOutstandingAmount, total.currency),
      excessLabel: total.excessAmount > 0 ? money(total.excessAmount, total.currency) : null
    })),
    loanNotices,
    warnings: agenda.warnings,
    emptyText: unavailable
      ? "No facility's obligations could be established."
      : partial ? `No obligation ${filterLabel} in reviewed facilities. Coverage is incomplete.`
        : agenda.items.length === 0 ? "No obligation falls in this window." : `No obligation ${filterLabel}.`,
    announcement: unavailable ? "Debt-service agenda unavailable." : `${rows.length} obligations shown. ${pastDue} past due ${scope}.${partial ? " Coverage is incomplete." : ""}`
  };
}
