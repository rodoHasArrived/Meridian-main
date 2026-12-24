// Decisions behind Accounting → Price changes: how a changed price reads, where its correction is made,
// and what an incomplete check may and may not claim.
import type { PostedPriceChange, PostedPriceChangeReport, PostedPricePeriodState, ResearchUsingPrice } from "@/lib/api/posted-price-changes.api";
import { isApiError } from "@/lib/api-errors";
import { pluralizeCount } from "@/lib/format";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import type { PageFailure } from "@/screens/ledger-book-picker";

export const PERIOD_STATES: Record<PostedPricePeriodState, { label: string; status: string }> = {
  Open: { label: "Open", status: "ready" },
  SoftClosed: { label: "Closed", status: "blocked" },
  HardClosed: { label: "Closed and locked", status: "blocked" },
  Unknown: { label: "Unknown", status: "warning" }
};

export function changeStatus(change: PostedPriceChange): { label: string; status: string } {
  if (change.review) return { label: "Accepted as posted", status: "ready" };
  if (change.kind === "MarkUnavailable") return { label: "Could not compare", status: "warning" };
  return { label: change.kind === "SourceChanged" ? "Source record changed" : "Needs review", status: "action" };
}

/** Where the correction is made. A closed or unknown period is never offered a direct re-mark. */
export function correctionPath(change: PostedPriceChange, report: PostedPriceChangeReport): { label: string; href: string; note: string } {
  const href = `${WORKSTATION_ROUTE_CATALOG.accounting}/workflow?${new URLSearchParams({
    fundProfileId: report.fundProfileId, ledgerBookId: report.ledgerBookId, ...(change.periodId ? { periodId: change.periodId } : {})
  })}`;
  if (change.periodState === "Open") {
    return { label: "Open valuation", href, note: "The period is open. Rerun the valuation there to draft a new price adjustment for approval." };
  }
  if (change.periodState === "Unknown") {
    return { label: "Open period work", href, note: "The period state could not be read. Treat it as closed until it is confirmed." };
  }
  return { label: "Open prior-period adjustments", href, note: "The period is closed and stays closed. A correction goes through a prior-period adjustment in an open period." };
}

export function journalHref(change: PostedPriceChange, report: PostedPriceChangeReport): string {
  return `${WORKSTATION_ROUTE_CATALOG.accountingJournalEntries}?${new URLSearchParams({
    fundProfileId: report.fundProfileId, ledgerBookId: report.ledgerBookId, periodId: change.periodId ?? "", journalEntryId: change.journalEntryId
  })}`;
}

export function reportSummary(report: PostedPriceChangeReport): { tone: "success" | "warning" | "info"; title: string } {
  if (!report.isComplete) return { tone: "warning", title: "This check is incomplete" };
  if (report.postedPriceCount === 0) return { tone: "info", title: "No price was posted in this book for these dates" };
  const open = report.changes.filter((change) => !change.review).length;
  if (open > 0) return { tone: "warning", title: `${pluralizeCount(open, "posted price")} ${open === 1 ? "needs" : "need"} review` };
  return { tone: "success", title: report.changes.length > 0 ? "Every changed price has been reviewed" : "No posted price has changed" };
}

/** The market days research would have read: when each price was observed, not only the valuation date. */
export function researchDates(change: PostedPriceChange): string[] {
  const observed = [change.postedObservedOn, change.newObservedOn].filter((date): date is string => Boolean(date));
  return [...new Set(observed.length > 0 ? observed : [change.valuationDate])];
}

export function researchHref(item: ResearchUsingPrice): string | null {
  if (item.runId) return `${WORKSTATION_ROUTE_CATALOG.strategyRunLedger}?${new URLSearchParams({ runId: item.runId })}`;
  return item.definitionId ? `/strategy/builder?${new URLSearchParams({ definitionId: item.definitionId })}` : null;
}

export function describePriceChangeError(error: unknown, title: string, permission = "Reading posted prices needs View ledger reports. Accepting one needs Manage ledger reports."): PageFailure {
  if (!isApiError(error)) return { title, detail: "Meridian did not respond. No accounting record was changed.", retryable: true };
  if (error.status === 401 || error.status === 403) return { title: "Permission required", detail: `${permission} Both need access to this fund.`, retryable: false };
  if (error.status === 429) return { title, detail: "Too many checks were sent in a short time. Wait a minute, then try again.", retryable: true };
  return { title, detail: error.validationIssues.flatMap((issue) => issue.messages).join(" ") || error.detail || error.message, retryable: error.status >= 500 || error.status === 409 };
}
