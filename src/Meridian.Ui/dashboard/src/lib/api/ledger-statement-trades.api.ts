import { apiGetJson, apiPostJson } from "@/lib/api/http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { isTaxDecimalText as isExactDecimal } from "@/lib/ledger-tax-results-format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { LedgerSaleMethod, LedgerStatementTrades, PostLedgerStatementTradesRequest } from "@/types/ledger-statement-trades";

export interface LedgerStatementTradesChoice {
  accountId?: string;
  periodId?: string;
  saleMethod?: LedgerSaleMethod;
}

const same = (left: string | null | undefined, right: string | null | undefined) => (left ?? "").toLowerCase() === (right ?? "").toLowerCase();
const path = (ledgerBookId: string) => routeWithParam(UI_API_ROUTES.LedgerStatementTrades, "ledgerBookId", ledgerBookId);

function checked(result: LedgerStatementTrades, ledgerBookId: string, choice: LedgerStatementTradesChoice): LedgerStatementTrades {
  const review = result?.review;
  if (!same(result?.ledgerBookId, ledgerBookId) || !same(result.accountId, choice.accountId) || !Array.isArray(result.accounts) ||
      (choice.periodId && !same(result.periodId, choice.periodId)) ||
      (review && (!review.trades.every(trade => isExactDecimal(trade.quantity) &&
          [trade.price, trade.fees, trade.netCash, trade.cost, trade.gain].every(value => value === null || isExactDecimal(value)) &&
          trade.lots.every(lot => isExactDecimal(lot.quantity) && isExactDecimal(lot.cost)) &&
          (trade.status !== "Blocked" || !!trade.reason)) ||
        (review.status === "Ready" && (!review.reviewToken || !result.periodId)) ||
        (review.status === "Blocked" && review.blockers.length === 0 && !review.trades.some(trade => trade.status === "Blocked"))))) {
    throw new Error("Meridian returned an incomplete or mismatched review. Reload the trades.");
  }
  return result;
}

/** Reads the choices for a book and, once an account is chosen, the trades of one period. It posts nothing. */
export async function getLedgerStatementTrades(ledgerBookId: string, choice: LedgerStatementTradesChoice, signal: AbortSignal) {
  const query = new URLSearchParams();
  for (const [key, value] of Object.entries(choice)) if (value) query.set(key, value);
  const suffix = query.size > 0 ? `?${query}` : "";
  return checked(await apiGetJson<LedgerStatementTrades>(`${path(ledgerBookId)}${suffix}`,
    { signal, allowDevelopmentFallback: false }), ledgerBookId, choice);
}

/** Posts exactly the trades reviewed as ready. The server refuses when anything behind them changed since. */
export async function postLedgerStatementTrades(ledgerBookId: string, request: PostLedgerStatementTradesRequest, signal: AbortSignal) {
  return checked(await apiPostJson<LedgerStatementTrades>(path(ledgerBookId), request,
    { signal, allowDevelopmentFallback: false }), ledgerBookId, request);
}
