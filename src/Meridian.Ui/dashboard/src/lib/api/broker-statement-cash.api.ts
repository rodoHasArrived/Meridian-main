import { apiGetJson, apiPostJson } from "@/lib/api/http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { isTaxDecimalText as isExactDecimal } from "@/lib/ledger-tax-results-format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { BrokerStatementCashLeg, BrokerStatementCashQueue } from "@/types/broker-statement-cash.types";

function validLeg(leg: BrokerStatementCashLeg | null | undefined) {
  return leg == null || (isExactDecimal(leg.amount) && (leg.feesCommission == null || isExactDecimal(leg.feesCommission)));
}

function checkedQueue(queue: BrokerStatementCashQueue, runId: string, reviewId?: string): BrokerStatementCashQueue {
  const review = queue?.selected;
  const invalid = () => new Error("Meridian returned incomplete or mismatched cash evidence. Reload this statement run.");
  if (queue?.runId !== runId || !queue.fundAccountId || !queue.periodStart || !queue.periodEnd ||
      !Array.isArray(queue.reviews) || (reviewId && review?.summary.reviewId !== reviewId)) throw invalid();
  if (!review) {
    if (queue.reviews.length) throw invalid();
    return queue;
  }

  const summary = queue.reviews.find(item => item.reviewId === review.summary.reviewId);
  if (!summary || !Array.isArray(review.rows) || !Array.isArray(review.warnings) ||
      summary.openCount !== review.summary.openCount || summary.matchedCount !== review.summary.matchedCount ||
      review.rows.length !== summary.openCount + summary.matchedCount ||
      review.rows.filter(row => row.classification === "Matched").length !== summary.matchedCount) throw invalid();

  const ids = new Set<string>();
  for (const row of review.rows) {
    if (!row.rowId || ids.has(row.rowId) || !row.classification || (!row.statement && !row.broker) ||
        !validLeg(row.statement) || !validLeg(row.broker) ||
        (row.brokerMinusStatement != null && !isExactDecimal(row.brokerMinusStatement))) throw invalid();
    ids.add(row.rowId);
  }
  return queue;
}

export async function loadBrokerCash(runId: string, signal: AbortSignal, reviewId?: string) {
  const path = routeWithParam(UI_API_ROUTES.ReconciliationStatementRunBrokerCash, "runId", runId);
  const query = reviewId ? `?reviewId=${encodeURIComponent(reviewId)}` : "";
  const queue = await apiGetJson<BrokerStatementCashQueue>(path + query, { signal, allowDevelopmentFallback: false });
  return checkedQueue(queue, runId, reviewId);
}

export async function compareBrokerCash(runId: string, signal: AbortSignal) {
  const path = routeWithParam(UI_API_ROUTES.ReconciliationStatementRunBrokerCash, "runId", runId);
  const queue = await apiPostJson<BrokerStatementCashQueue>(path, {}, { signal, allowDevelopmentFallback: false });
  if (!queue?.selected) throw new Error("Comparison response missing its review.");
  return checkedQueue(queue, runId);
}

export async function investigateBrokerCash(runId: string, reviewId: string, rowId: string, signal: AbortSignal) {
  const path = routeWithParam(UI_API_ROUTES.ReconciliationStatementRunBrokerCashInvestigate, "runId", runId);
  const queue = await apiPostJson<BrokerStatementCashQueue>(path, { reviewId, rowId }, { signal, allowDevelopmentFallback: false });
  const result = checkedQueue(queue, runId, reviewId);
  const row = result.selected?.rows.find(item => item.rowId === rowId);
  if (!row?.investigator || row.classification === "Matched") throw new Error("Claim response missing its investigation.");
  return result;
}

/** Opens the finding's reconciliation case, or returns the one already open. No journal is created. */
export async function createBrokerCashCase(runId: string, reviewId: string, rowId: string, signal: AbortSignal) {
  const path = routeWithParam(UI_API_ROUTES.ReconciliationStatementRunBrokerCashCases, "runId", runId);
  const queue = await apiPostJson<BrokerStatementCashQueue>(path, { reviewId, rowId }, { signal, allowDevelopmentFallback: false });
  const result = checkedQueue(queue, runId, reviewId);
  if (!result.selected?.rows.find(item => item.rowId === rowId)?.case?.caseId) throw new Error("Case response missing its case.");
  return result;
}
