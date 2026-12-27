/**
 * Presentation for the financial obligation agenda (Portfolio → Obligations).
 *
 * The server owns every figure and status: each row is one owning domain's own read model. This
 * file filters and labels. It never sums across currencies, never turns a missing amount into
 * zero, never treats a passed date as covered, and passes `DateOnly` strings through unparsed.
 */

import { formatCurrency } from "@/lib/format";
import type {
  ObligationAgenda,
  ObligationAgendaAttention,
  ObligationAgendaItem,
  ObligationAgendaSource
} from "@/types/obligation-agenda.types";

export type ObligationAgendaTone = "default" | "success" | "warning" | "danger";
export type ObligationAgendaFilter = "attention" | "open" | "all";

export const OBLIGATION_AGENDA_FILTERS: { id: ObligationAgendaFilter; label: string }[] = [
  { id: "attention", label: "Needs attention" },
  { id: "open", label: "Open" },
  { id: "all", label: "All in window" }
];

export interface ObligationAgendaRowViewModel {
  id: string;
  source: string;
  sourceLabel: string;
  dueDate: string;
  subject: string;
  eventLabel: string;
  expectedLabel: string;
  settledLabel: string;
  outstandingLabel: string;
  attentionLabel: string;
  attentionTone: ObligationAgendaTone;
  detail: string;
  amountBasis: string;
  drillThrough: string | null;
  ariaLabel: string;
}

export interface ObligationAgendaSourceViewModel {
  id: string;
  label: string;
  statusLabel: string;
  tone: ObligationAgendaTone;
  detail: string;
  countLabel: string;
}

export interface ObligationAgendaTotalViewModel {
  id: string;
  label: string;
  expectedLabel: string;
  settledLabel: string;
  outstandingLabel: string;
  pastDueLabel: string;
}

export interface ObligationAgendaViewModel {
  loaded: boolean;
  statusTone: ObligationAgendaTone;
  statusTitle: string;
  statusDetail: string;
  methodLabel: string;
  counts: Record<ObligationAgendaFilter, number>;
  sourceOptions: { id: string; label: string }[];
  rows: ObligationAgendaRowViewModel[];
  sources: ObligationAgendaSourceViewModel[];
  totals: ObligationAgendaTotalViewModel[];
  warnings: string[];
  emptyText: string;
  announcement: string;
}

const ATTENTION: Record<string, { label: string; tone: ObligationAgendaTone }> = {
  PastDue: { label: "Past due", tone: "danger" },
  NeedsReview: { label: "Needs review", tone: "danger" },
  DueToday: { label: "Due today", tone: "warning" },
  DueSoon: { label: "Due soon", tone: "warning" },
  Covered: { label: "Covered", tone: "success" },
  Scheduled: { label: "Scheduled", tone: "default" },
  Elapsed: { label: "Date passed, outcome not tracked here", tone: "default" }
};

const SOURCE_STATUS: Record<string, { label: string; tone: ObligationAgendaTone }> = {
  Included: { label: "Included", tone: "success" },
  Partial: { label: "Included with warnings", tone: "warning" },
  Unavailable: { label: "Nothing established", tone: "warning" },
  RequiresLedgerBook: { label: "Choose a ledger book", tone: "default" },
  NotAuthorized: { label: "Not authorized", tone: "warning" },
  NotConfigured: { label: "Not configured", tone: "warning" },
  NoRetainedObservation: { label: "No retained run", tone: "warning" },
  NoAuthority: { label: "No source record in Meridian", tone: "danger" },
  ReadFailed: { label: "Could not be read", tone: "danger" }
};

const NEEDS_ATTENTION = new Set<ObligationAgendaAttention>(["PastDue", "NeedsReview", "DueToday", "DueSoon"]);
const CLOSED = new Set<ObligationAgendaAttention>(["Covered", "Elapsed"]);

function money(amount: number | null | undefined, currency: string | null | undefined): string {
  // A null amount means the owning source does not establish one; it is never shown as zero.
  return typeof amount === "number" && currency?.trim()
    ? formatCurrency(amount, { currency: currency.trim().toUpperCase(), minimumFractionDigits: 2 })
    : "Not established";
}

function matches(item: ObligationAgendaItem, filter: ObligationAgendaFilter): boolean {
  if (filter === "attention") return NEEDS_ATTENTION.has(item.attention);
  if (filter === "open") return !CLOSED.has(item.attention);
  return true;
}

function eventLabel(item: ObligationAgendaItem): string {
  const kind = item.eventKind.replace(/([a-z])([A-Z])/g, "$1 $2");
  return item.direction === "Payable" ? `${kind} (payable)` : kind;
}

function sourceViewModel(source: ObligationAgendaSource): ObligationAgendaSourceViewModel {
  const status = SOURCE_STATUS[source.status] ?? { label: source.status, tone: "default" as const };
  const included = source.status === "Included" || source.status === "Partial";
  return {
    id: source.source,
    label: source.label,
    statusLabel: status.label,
    tone: status.tone,
    detail: source.detail,
    countLabel: included
      ? `${source.itemCount} item${source.itemCount === 1 ? "" : "s"}${source.observedAsOf ? ` · observed ${source.observedAsOf}` : ""}`
      : "Not on this agenda"
  };
}

export function buildObligationAgendaViewModel(
  agenda: ObligationAgenda | null,
  filter: ObligationAgendaFilter = "attention",
  sourceFilter = "all"
): ObligationAgendaViewModel {
  const empty: ObligationAgendaViewModel = {
    loaded: false,
    statusTone: "default",
    statusTitle: "Agenda not loaded",
    statusDetail: "",
    methodLabel: "",
    counts: { attention: 0, open: 0, all: 0 },
    sourceOptions: [],
    rows: [],
    sources: [],
    totals: [],
    warnings: [],
    emptyText: "",
    announcement: ""
  };
  if (!agenda || typeof agenda !== "object" || !Array.isArray(agenda.items) || !Array.isArray(agenda.sources)) return empty;

  const labels = new Map(agenda.sources.map((source) => [source.source, source.label]));
  const inSource = agenda.items.filter((item) => sourceFilter === "all" || item.source === sourceFilter);
  const counts = {
    attention: inSource.filter((item) => matches(item, "attention")).length,
    open: inSource.filter((item) => matches(item, "open")).length,
    all: inSource.length
  };
  const rows = inSource.filter((item) => matches(item, filter)).map((item): ObligationAgendaRowViewModel => {
    const attention = ATTENTION[item.attention] ?? { label: String(item.attention), tone: "default" as const };
    const sourceLabel = labels.get(item.source) ?? item.source;
    return {
      id: item.itemId,
      source: item.source,
      sourceLabel,
      dueDate: item.dueDate,
      subject: item.subject,
      eventLabel: eventLabel(item),
      expectedLabel: money(item.expectedAmount, item.currency),
      settledLabel: money(item.settledAmount, item.currency),
      outstandingLabel: money(item.outstandingAmount, item.currency),
      attentionLabel: attention.label,
      attentionTone: attention.tone,
      detail: item.detail,
      amountBasis: item.amountBasis,
      drillThrough: item.drillThrough?.startsWith("/") ? item.drillThrough : null,
      ariaLabel: `${sourceLabel}: ${item.subject}, ${eventLabel(item)} on ${item.dueDate}. Expected ${money(item.expectedAmount, item.currency)}, settled ${money(item.settledAmount, item.currency)}, outstanding ${money(item.outstandingAmount, item.currency)}. ${attention.label}.`
    };
  });

  const pastDue = agenda.items.filter((item) => item.attention === "PastDue").length;
  const review = agenda.items.filter((item) => item.attention === "NeedsReview").length;
  const unavailable = agenda.status === "Unavailable";
  const missing = agenda.sources.filter((source) => source.status !== "Included" && source.status !== "Partial").length;
  return {
    loaded: true,
    statusTone: unavailable ? "warning" : pastDue + review > 0 ? "danger" : agenda.status === "Partial" ? "warning" : "success",
    statusTitle: unavailable
      ? "No source could be read"
      : pastDue + review > 0
        ? `${pastDue} past due and ${review} needing review`
        : missing > 0 ? `Nothing past due in the ${agenda.sources.length - missing} source(s) read` : "Nothing past due",
    statusDetail: agenda.statusDetail,
    methodLabel: `As of ${agenda.asOf}, ${agenda.horizonDays} days ahead; "due soon" means within ${agenda.dueSoonDays} day${agenda.dueSoonDays === 1 ? "" : "s"}. Each row keeps its owning source's figures and status. This is a read-only view: nothing here records a payment, runs a reconciliation or posts.`,
    counts,
    sourceOptions: [{ id: "all", label: "All sources" }, ...agenda.sources
      .filter((source) => source.status === "Included" || source.status === "Partial")
      .map((source) => ({ id: source.source, label: source.label }))],
    rows,
    sources: agenda.sources.map(sourceViewModel),
    totals: agenda.totals.map((total) => ({
      id: `${total.currency}:${total.category}`,
      label: `${total.category.replace(/([a-z])([A-Z])/g, "$1 $2")} (${total.currency})`,
      expectedLabel: money(total.expectedAmount, total.currency),
      settledLabel: money(total.settledAmount, total.currency),
      outstandingLabel: money(total.outstandingAmount, total.currency),
      pastDueLabel: money(total.pastDueOutstandingAmount, total.currency)
    })),
    warnings: agenda.warnings,
    emptyText: unavailable
      ? "No source's obligations could be read."
      : inSource.length === 0 ? "Nothing falls in this window for the selected sources." : "No item matches this filter.",
    announcement: unavailable ? "Obligation agenda unavailable." : `${rows.length} items shown; ${pastDue} past due.`
  };
}
