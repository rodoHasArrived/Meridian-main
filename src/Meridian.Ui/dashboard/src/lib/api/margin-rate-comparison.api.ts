import { getJson, postJson } from "@/lib/api/http-client";
import { UI_API_ROUTES as routes } from "@/lib/ui-api-routes.generated";
import type { ChargeQuery, InterestSelection, MarginRateRequest, MarginRateResult } from "@/types/margin-rate-comparison";

const options = (signal: AbortSignal) => ({ signal, allowDevelopmentFallback: false, requireCompleteResponse: true });

export async function getInterestCharges(query: ChargeQuery, signal: AbortSignal) {
  const path = routes.PortfolioMarginInterestEvents + "?" + new URLSearchParams({ ...query });
  const reports = await getJson<InterestSelection>(path, options(signal));
  if (reports.fundAccountId !== query.fundAccountId || reports.linkId !== query.linkId ||
      reports.chargedOn !== query.chargedOn || !Array.isArray(reports.charges) ||
      reports.charges.some(row => !row.version || typeof row.signedAmount !== "string" || !row.signedAmount.startsWith("-")))
    throw new Error("Review the original charge again.");
  return reports.charges;
}

export async function compareMarginInterest(request: MarginRateRequest, signal: AbortSignal) {
  const result = await postJson<MarginRateResult>(routes.PortfolioMarginRateComparison, request, options(signal));
  if (result.fundAccountId !== request.fundAccountId || result.linkId !== request.linkId ||
      result.charge.version !== request.chargeVersion || result.firstDay !== request.firstDay ||
      result.lastDay !== request.lastDay || !result.dailyReports?.length ||
      !result.opening || !result.closing || !Array.isArray(result.notes))
    throw new Error("The account, charge or period changed. Select the charge again.");
  return result;
}
