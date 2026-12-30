import { apiGetJson, apiPostJson } from "@/lib/api/http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { isTaxDecimalText as isExactDecimal } from "@/lib/ledger-tax-results-format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { StatementHoldingPromotion } from "@/types/statement-holdings.types";

const optionalAmount = (value: string | null | undefined) => value == null || isExactDecimal(value);

function checked(holdings: StatementHoldingPromotion, runId: string): StatementHoldingPromotion {
  const acceptable = holdings?.status === "Ready" || holdings?.status === "Unfinished";
  if (holdings?.runId !== runId || !holdings.fundAccountId || !Array.isArray(holdings.positions) ||
      !Array.isArray(holdings.refusals) || !Array.isArray(holdings.cautions) ||
      ![holdings.cash, holdings.securities, holdings.accruedInterest, holdings.total, holdings.statedEquity, holdings.change, holdings.current?.total].every(optionalAmount) ||
      !holdings.positions.every(row => row.symbol && isExactDecimal(row.quantity) && isExactDecimal(row.marketValue) &&
        optionalAmount(row.contractMultiplier) && optionalAmount(row.accruedInterest)) ||
      (acceptable && (!holdings.reviewToken || !holdings.asOfDate || holdings.total == null)) ||
      (holdings.status === "Refused" && holdings.refusals.length === 0)) {
    throw new Error("Meridian returned incomplete or mismatched statement holdings. Reload this statement run.");
  }
  return holdings;
}

const path = (runId: string) => routeWithParam(UI_API_ROUTES.ReconciliationStatementRunHoldings, "runId", runId);

export async function loadStatementHoldings(runId: string, signal: AbortSignal) {
  return checked(await apiGetJson<StatementHoldingPromotion>(path(runId), { signal, allowDevelopmentFallback: false }), runId);
}

/** Accepts exactly the reviewed figures. The server refuses when the statement or account changed since. */
export async function acceptStatementHoldings(runId: string, reviewToken: string, signal: AbortSignal) {
  const result = checked(await apiPostJson<StatementHoldingPromotion>(path(runId), { reviewToken },
    { signal, allowDevelopmentFallback: false }), runId);
  if (result.status !== "Accepted") throw new Error("The service did not confirm that the statement was accepted.");
  return result;
}
