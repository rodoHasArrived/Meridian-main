// Client for posted prices whose source later changed, and for the retained research that used a price.
// Nothing here drafts or posts a journal.
import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { queryString } from "@/lib/endpoint-query-string";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export type PostedPriceChangeKind = "PriceChanged" | "SourceChanged" | "MarkUnavailable";
/**
 * "Unknown" is never treated as open. In "JournalLocked" and "DateLocked" the period is open, but a close
 * locked the journal, or another locked period of the book covers its date.
 */
export type PostedPricePeriodState = "Unknown" | "Open" | "SoftClosed" | "HardClosed" | "JournalLocked" | "DateLocked";

export interface PostedPriceReview {
  changeKey: string;
  reason: string;
  reviewedBy: string;
  reviewedAtUtc: string;
}

/** A prior-period adjustment that reverses the journal behind a posted price. */
export interface PostedPriceCorrection {
  journalEntryId: string;
  state: "InProgress" | "Posted";
  /** The routine next-period reversal of a period-end mark. It does not correct the price. */
  isPeriodEndReversal: boolean;
  periodId: string | null;
  /** Someone started to reverse or rebook it. The ledger still holds it until that posts. */
  isBeingUndone?: boolean;
}

export interface PostedPriceChange {
  /** Names the exact old and new values; a further revision has another key. */
  changeKey: string;
  kind: PostedPriceChangeKind;
  journalEntryId: string;
  symbol: string;
  securityId: string | null;
  financialAccountId: string | null;
  valuationDate: string;
  postedPrice: number;
  postedObservedOn: string | null;
  postedSource: string | null;
  newPrice: number | null;
  newObservedOn: string | null;
  newSource: string | null;
  sourcesDiffer: boolean;
  /** Null when the amount cannot be tied to this price alone. Never zero for "unknown". */
  postedAmount: number | null;
  currency: string;
  periodState: PostedPricePeriodState;
  periodLabel: string | null;
  periodId: string | null;
  review: PostedPriceReview | null;
  correction: PostedPriceCorrection | null;
}

export interface PostedPriceChangeReport {
  checkedAtUtc: string;
  fundProfileId: string;
  ledgerBookId: string;
  bookName: string | null;
  from: string;
  to: string;
  isComplete: boolean;
  problems: string[];
  postedPriceCount: number;
  unchangedCount: number;
  changes: PostedPriceChange[];
  canReview: boolean;
}

export interface ResearchUsingPrice {
  id: string;
  kind: string;
  name: string;
  recordedAtUtc: string;
  from: string | null;
  to: string | null;
  symbolRecorded: boolean;
  finished: boolean;
  runId: string | null;
  definitionId: string | null;
  evidenceId: string | null;
  canRunAgain: boolean;
}

export interface ResearchUsingPriceReport {
  symbol: string;
  dates: string[];
  isComplete: boolean;
  problems: string[];
  research: ResearchUsingPrice[];
}

const live = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });

export function getPostedPriceChanges(
  scope: { fundProfileId: string; ledgerBookId: string; from: string; to: string }, options: ApiRequestOptions = {}
) {
  return apiGetJson<PostedPriceChangeReport>(`${UI_API_ROUTES.LedgerPostedPriceChanges}${queryString({ ...scope })}`, live(options));
}

/** Leaves one exact change as posted. The server refuses it when the price has moved again. */
export function acceptPostedPriceChange(
  report: PostedPriceChangeReport, change: PostedPriceChange, reason: string, options: ApiRequestOptions = {}
) {
  return apiPostJson<PostedPriceReview>(UI_API_ROUTES.LedgerPostedPriceChangeReviews, {
    fundProfileId: report.fundProfileId, ledgerBookId: report.ledgerBookId, valuationDate: change.valuationDate, changeKey: change.changeKey, reason
  }, live(options));
}

export function getResearchUsingPrice(symbol: string, dates: readonly string[], options: ApiRequestOptions = {}) {
  const search = new URLSearchParams([["symbol", symbol], ...dates.map((date) => ["date", date])]);
  return apiGetJson<ResearchUsingPriceReport>(`${UI_API_ROUTES.WorkstationResearchUsingPrice}?${search}`, live(options));
}
