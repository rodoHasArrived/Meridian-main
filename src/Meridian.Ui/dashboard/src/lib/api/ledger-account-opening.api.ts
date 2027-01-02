import { apiGetJson, apiPostJson } from "@/lib/api/http-client";
import { ApiResponseFormatError } from "@/lib/api-errors";
import { routeWithParam } from "@/lib/endpoint-route";
import { equalExactDecimals, sumExactDecimals } from "@/lib/exact-financial-value";
import { isTaxDecimalText as isExactDecimal } from "@/lib/ledger-tax-results-format";
import { addDays, fromISO, toISO } from "@/lib/local-date";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { LedgerAccountOpening, PostLedgerAccountOpeningRequest } from "@/types/ledger-account-opening";

export interface LedgerAccountOpeningChoice {
  accountId?: string;
  statementDate?: string;
  lotFileId?: string;
}

const same = (left: string | null | undefined, right: string | null | undefined) => (left ?? "").toLowerCase() === (right ?? "").toLowerCase();
const optionalAmount = (value: string | null) => value === null || isExactDecimal(value);
const present = (value: unknown): value is string => typeof value === "string" && !!value.trim();
const zero = (value: string) => /^-?0(?:\.0+)?$/.test(value);
const path = (ledgerBookId: string) => routeWithParam(UI_API_ROUTES.LedgerAccountOpening, "ledgerBookId", ledgerBookId);

function consistentReview(review: NonNullable<LedgerAccountOpening["review"]>, statementDate: string): boolean {
  const { status, posted, reviewToken, blockers } = review;
  const closing = fromISO(statementDate);
  if (!Array.isArray(blockers) || !blockers.every(present) || !Array.isArray(review.notes) || !review.notes.every(present)
    || !closing || review.openingDate !== toISO(addDays(closing, 1)) || !present(review.attestation)
    || !isExactDecimal(review.securitiesCost) || !optionalAmount(review.cash) || !optionalAmount(review.total)
    || !Array.isArray(review.lots) || !review.lots.every(lot => present(lot?.symbol) && present(lot.lotId)
      && fromISO(lot.acquiredDate) && fromISO(lot.holdingPeriodStart) && isExactDecimal(lot.quantity) && isExactDecimal(lot.cost))
    || !Array.isArray(review.positions) || !review.positions.every(row => present(row?.symbol) && typeof row.matches === "boolean"
      && [row.statementQuantity, row.lotQuantity, row.cost].every(optionalAmount))) return false;
  if (status !== "Posted" && review.lots.some(lot => lot.journalEntryId != null)) return false;
  if (status === "Blocked") return !posted && !reviewToken && blockers.length > 0;
  if (blockers.length > 0 || review.cash === null || review.total === null) return false;
  // A preview counts source lots. A receipt counts the parts actually posted into the journal.
  const hasCash = !zero(review.cash);
  if ((review.lots.length === 0 && (!hasCash || !zero(review.securitiesCost))) ||
    !review.positions.every(row => Number.isSafeInteger(row.lots) && row.lots > 0 && row.lotQuantity !== null && row.cost !== null)) return false;
  // Losing part of a split lot can leave the source count intact. Verify the server's control
  // totals in book currency before showing the review. Never replace missing values with our sums.
  if (!equalExactDecimals(sumExactDecimals(review.lots.map(lot => lot.cost)), review.securitiesCost)
    || !equalExactDecimals(sumExactDecimals(review.positions.map(row => row.cost!)), review.securitiesCost)
    || !equalExactDecimals(sumExactDecimals([review.cash, review.securitiesCost]), review.total)) return false;
  const count = review.positions.reduce((sum, row) => sum + row.lots, 0);
  if (status === "Ready") return !posted && present(reviewToken) && count <= review.lots.length && (count > 0 || !review.lots.length)
    && review.positions.every(row => row.matches && equalExactDecimals(row.statementQuantity, row.lotQuantity));
  if (status !== "Posted" || reviewToken || count !== review.lots.length || !present(posted?.journalEntryId) || !present(posted.periodId)
    || !Number.isFinite(Date.parse(posted.postedAtUtc))) return false;
  // One acquisition per lot part, plus a separate opening journal if there was cash.
  if (posted.journals < 1 || posted.journals !== review.lots.length + Number(hasCash)) return false;
  const ids = review.lots.map(lot => lot.journalEntryId?.toLowerCase());
  if (ids.every(id => id === undefined)) return true; // Older responses carry only the opening journal.
  const distinct = new Set(ids);
  return ids.every(id => id?.trim()) && distinct.size === ids.length
    && distinct.has(posted.journalEntryId.toLowerCase()) === !hasCash;
}

function checked(opening: LedgerAccountOpening, ledgerBookId: string, accountId: string | undefined): LedgerAccountOpening {
  const review = opening?.review;
  if (!same(opening?.ledgerBookId, ledgerBookId) || !same(opening.accountId, accountId) || !present(opening.currency) ||
      typeof opening.canPost !== "boolean" || !Array.isArray(opening.accounts) ||
      !opening.accounts.every(account => present(account?.accountId) && present(account.displayName)) ||
      !Array.isArray(opening.lotFiles) || !opening.lotFiles.every(file => present(file?.lotFileId) && present(file.fileName)
        && Number.isFinite(Date.parse(file.stagedAtUtc))) ||
      !Array.isArray(opening.statementDates) || !opening.statementDates.every(date => fromISO(date)) ||
      (opening.accountId && !opening.accounts.some(account => same(account.accountId, opening.accountId))) ||
      (opening.statementDate && (!review || !opening.statementDates.includes(opening.statementDate))) ||
      (review && (!opening.accountId || !opening.statementDate || !consistentReview(review, opening.statementDate))) ||
      (review?.status === "Ready" && review.lots.length > 0 && !opening.lotFiles.some(file => file.lotFileId === opening.lotFileId))) {
    throw new ApiResponseFormatError(path(ledgerBookId), "Incomplete or mismatched opening.");
  }
  return opening;
}

/** Reads the choices for a book and, once an account is chosen, the opening that would be posted. It posts nothing. */
export async function getLedgerAccountOpening(ledgerBookId: string, choice: LedgerAccountOpeningChoice, signal: AbortSignal) {
  const query = new URLSearchParams();
  for (const [key, value] of Object.entries(choice)) if (value) query.set(key, value);
  const suffix = query.size > 0 ? `?${query}` : "";
  const opening = checked(await apiGetJson<LedgerAccountOpening>(`${path(ledgerBookId)}${suffix}`,
    { signal, allowDevelopmentFallback: false, requireCompleteResponse: true }), ledgerBookId, choice.accountId);
  // An existing posting supplies its own date. A pending review must describe this exact selection.
  if (opening.review?.status !== "Posted" && ((opening.lotFileId ?? null) !== (choice.lotFileId ?? null)
    || (choice.statementDate && choice.statementDate !== opening.statementDate))) {
    throw new ApiResponseFormatError(path(ledgerBookId), "The opening belongs to a different statement or lot file.");
  }
  return opening;
}

/** Posts exactly the reviewed opening. The server refuses when anything behind it changed since. */
export async function postLedgerAccountOpening(ledgerBookId: string, request: PostLedgerAccountOpeningRequest, signal: AbortSignal) {
  const result = checked(await apiPostJson<LedgerAccountOpening>(path(ledgerBookId), request,
    { signal, allowDevelopmentFallback: false, requireCompleteResponse: true }), ledgerBookId, request.accountId);
  if (result.review?.status !== "Posted" || result.statementDate !== request.statementDate) {
    throw new Error("The service did not confirm that the opening was posted.");
  }
  return result;
}
