import { apiGetJson, apiPostJson } from "@/lib/api/http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { isTaxDecimalText as isExactDecimal } from "@/lib/ledger-tax-results-format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { LedgerAccountOpening, PostLedgerAccountOpeningRequest } from "@/types/ledger-account-opening";

export interface LedgerAccountOpeningChoice {
  accountId?: string;
  statementDate?: string;
  lotFileId?: string;
}

const same = (left: string | null | undefined, right: string | null | undefined) => (left ?? "").toLowerCase() === (right ?? "").toLowerCase();
const optionalAmount = (value: string | null) => value === null || isExactDecimal(value);
const path = (ledgerBookId: string) => routeWithParam(UI_API_ROUTES.LedgerAccountOpening, "ledgerBookId", ledgerBookId);

function checked(opening: LedgerAccountOpening, ledgerBookId: string, accountId: string | undefined): LedgerAccountOpening {
  const review = opening?.review;
  if (!same(opening?.ledgerBookId, ledgerBookId) || !same(opening.accountId, accountId) || !Array.isArray(opening.accounts) ||
      (review && (!isExactDecimal(review.securitiesCost) || !optionalAmount(review.cash) || !optionalAmount(review.total) ||
        !review.lots.every(lot => isExactDecimal(lot.quantity) && isExactDecimal(lot.cost)) ||
        !review.positions.every(row => [row.statementQuantity, row.lotQuantity, row.cost].every(optionalAmount)) ||
        (review.status === "Ready" && (!review.reviewToken || !opening.statementDate)) ||
        (review.status === "Blocked" && review.blockers.length === 0)))) {
    throw new Error("Meridian returned an incomplete or mismatched opening. Reload the review.");
  }
  return opening;
}

/** Reads the choices for a book and, once an account is chosen, the opening that would be posted. It posts nothing. */
export async function getLedgerAccountOpening(ledgerBookId: string, choice: LedgerAccountOpeningChoice, signal: AbortSignal) {
  const query = new URLSearchParams();
  for (const [key, value] of Object.entries(choice)) if (value) query.set(key, value);
  const suffix = query.size > 0 ? `?${query}` : "";
  return checked(await apiGetJson<LedgerAccountOpening>(`${path(ledgerBookId)}${suffix}`,
    { signal, allowDevelopmentFallback: false }), ledgerBookId, choice.accountId);
}

/** Posts exactly the reviewed opening. The server refuses when anything behind it changed since. */
export async function postLedgerAccountOpening(ledgerBookId: string, request: PostLedgerAccountOpeningRequest, signal: AbortSignal) {
  const result = checked(await apiPostJson<LedgerAccountOpening>(path(ledgerBookId), request,
    { signal, allowDevelopmentFallback: false }), ledgerBookId, request.accountId);
  if (result.review?.status !== "Posted") throw new Error("The service did not confirm that the opening was posted.");
  return result;
}
