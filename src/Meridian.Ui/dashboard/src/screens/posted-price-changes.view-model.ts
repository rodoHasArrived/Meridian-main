// Decisions behind Accounting → Price changes: how a changed price reads, where its correction is made,
// and what an incomplete check may and may not claim.
import type { PostedPriceChange, PostedPriceChangeReport, PostedPriceCorrection, PostedPricePeriodState, ResearchUsingPrice } from "@/lib/api/posted-price-changes.api";
import { isApiError } from "@/lib/api-errors";
import { pluralizeCount } from "@/lib/format";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import type { PageFailure } from "@/screens/ledger-book-picker";

export const PERIOD_STATES: Record<PostedPricePeriodState, { label: string; status: string }> = {
  Open: { label: "Open", status: "ready" },
  SoftClosed: { label: "Closed", status: "blocked" },
  HardClosed: { label: "Closed and locked", status: "blocked" },
  JournalLocked: { label: "Open, posting locked", status: "blocked" },
  DateLocked: { label: "Open, date locked", status: "blocked" },
  Unknown: { label: "Unknown", status: "warning" }
};

/** A posted adjustment settles the price. A routine period-end reversal does not. */
export function isCorrected(change: PostedPriceChange): boolean {
  return change.correction?.state === "Posted" && !change.correction.isPeriodEndReversal;
}

export function changeStatus(change: PostedPriceChange): { label: string; status: string } {
  if (isCorrected(change)) return { label: "Correction posted", status: "ready" };
  if (change.review) return { label: "Accepted as posted", status: "ready" };
  if (change.correction && !change.correction.isPeriodEndReversal) return { label: "Correction in progress", status: "action" };
  if (change.kind === "MarkUnavailable") return { label: "Could not compare", status: "warning" };
  return { label: change.kind === "SourceChanged" ? "Source record changed" : "Needs review", status: "action" };
}

/**
 * Where the correction is made. No web page can value a past date again, so an open period says so.
 * Only a locked period may use a prior-period adjustment, and only when none exists already.
 */
export function correctionPath(change: PostedPriceChange, report: PostedPriceChangeReport): { label: string; href: string; note: string } {
  if (change.correction) return existingCorrection(change.correction, report);
  const href = `${WORKSTATION_ROUTE_CATALOG.accounting}/workflow?${new URLSearchParams({
    fundProfileId: report.fundProfileId, ledgerBookId: report.ledgerBookId, ...(change.periodId ? { periodId: change.periodId } : {})
  })}`;
  switch (change.periodState) {
    case "HardClosed":
      return { label: "Open prior-period adjustments", href, note: "The period is closed and stays closed. A correction goes through a prior-period adjustment in a later open period. It accepts only amounts in the book's own currency." };
    case "SoftClosed":
      return { label: "Open period work", href, note: "This period is closed but not locked, so the price cannot be corrected yet. A closed period cannot be opened again. Ask a controller to lock it, then make a prior-period adjustment." };
    case "JournalLocked":
      return { label: "Open period work", href, note: "The period is open, but a close locked this posting, so it cannot be changed. A prior-period adjustment needs the period closed and locked first. Ask a controller how to proceed." };
    case "DateLocked":
      return { label: "Open period work", href, note: "The period is open, but another locked period of this book covers the same date, so the ledger refuses new postings on it. Ask a controller to resolve the overlapping periods." };
    case "Open":
      return { label: "Open period work", href, note: `The period is open, but no page here can value ${change.valuationDate} again. Ask an administrator to rerun the daily valuation for that date. It drafts an adjustment for approval. Bonds and most contracts cannot be valued this way.` };
    default:
      return { label: "Open period work", href, note: "The period state could not be read. Treat it as closed until it is confirmed." };
  }
}

function existingCorrection(correction: PostedPriceCorrection, report: PostedPriceChangeReport) {
  const href = entryHref(correction.journalEntryId, correction.periodId, report);
  const posted = correction.state === "Posted";
  if (correction.isPeriodEndReversal) {
    return { label: "Open the period-end reversal", href, note: `A routine period-end reversal of this posting ${posted ? "is already posted" : "is already drafted"}. Another adjustment would reverse it twice.` };
  }
  if (correction.isBeingUndone) {
    return { label: "Open the posted correction", href, note: "Someone has started to reverse or replace this correction. It still counts until that is posted, so do not make another adjustment." };
  }
  return posted
    ? { label: "Open the posted correction", href, note: "A prior-period adjustment has reversed this posting. It reverses the whole amount and does not post the new price." }
    : { label: "Open the drafted correction", href, note: "A prior-period adjustment for this posting is waiting to be posted. Finish or reject it before making another." };
}

function entryHref(journalEntryId: string, periodId: string | null, report: PostedPriceChangeReport): string {
  return `${WORKSTATION_ROUTE_CATALOG.accountingJournalEntries}?${new URLSearchParams({
    fundProfileId: report.fundProfileId, ledgerBookId: report.ledgerBookId, periodId: periodId ?? "", journalEntryId
  })}`;
}

export function journalHref(change: PostedPriceChange, report: PostedPriceChangeReport): string {
  return entryHref(change.journalEntryId, change.periodId, report);
}

export function reportSummary(report: PostedPriceChangeReport): { tone: "success" | "warning" | "info"; title: string } {
  if (!report.isComplete) return { tone: "warning", title: "This check is incomplete" };
  if (report.postedPriceCount === 0) return { tone: "info", title: "No price was posted in this book for these dates" };
  const open = report.changes.filter((change) => !change.review && !isCorrected(change)).length;
  if (open > 0) return { tone: "warning", title: `${pluralizeCount(open, "posted price")} ${open === 1 ? "needs" : "need"} review` };
  return { tone: "success", title: report.changes.length > 0 ? "Every changed price has been reviewed or corrected" : "No posted price has changed" };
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
