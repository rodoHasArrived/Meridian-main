import { apiGetJson, apiPostJson } from "@/lib/api/http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { isTaxDecimalText as isExactDecimal } from "@/lib/ledger-tax-results-format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { ObservedBalanceReview } from "@/types/observed-balance.types";

const optionalAmount = (value: string | null | undefined) => value == null || isExactDecimal(value);

function checked(review: ObservedBalanceReview, accountId: string): ObservedBalanceReview {
  if (review?.fundAccountId?.toLowerCase() !== accountId.toLowerCase() || !review.asOfDate || !review.observedAtUtc ||
      !["Ready", "Refused", "Accepted"].includes(review.status) ||
      !Array.isArray(review.positions) || !Array.isArray(review.refusals) || !Array.isArray(review.cautions) ||
      ![review.cash, review.securities, review.total, review.change, review.current?.total].every(optionalAmount) ||
      !review.positions.every(row => row.symbol && isExactDecimal(row.quantity) && optionalAmount(row.marketValue)) ||
      (review.status === "Ready" && (!review.reviewToken || review.total == null || review.cash == null)) ||
      (review.status === "Refused" && review.refusals.length === 0)) {
    throw new Error("Meridian returned an incomplete or mismatched balance review. Review the account again.");
  }
  return review;
}

const path = (accountId: string) => routeWithParam(UI_API_ROUTES.FundAccountObservedBalance, "accountId", accountId);

export async function loadObservedBalance(accountId: string, signal: AbortSignal) {
  return checked(await apiGetJson<ObservedBalanceReview>(path(accountId), { signal, allowDevelopmentFallback: false }), accountId);
}

/** Accepts exactly the reviewed read. The server refuses when a newer read or balance arrived since. */
export async function acceptObservedBalance(accountId: string, reviewToken: string, signal: AbortSignal) {
  const result = checked(await apiPostJson<ObservedBalanceReview>(path(accountId), { reviewToken },
    { signal, allowDevelopmentFallback: false }), accountId);
  if (result.status !== "Accepted") throw new Error("The service did not confirm that the balance was accepted.");
  return result;
}
