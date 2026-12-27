// Client for the holdings period replay and kept ones. They describe the caller's own holdings, so none
// of these falls back to development fixtures.
import { forRecord, scopedToAccount, withoutFixtures } from "@/lib/api/holdings-api-scope";
import { apiGetJson, apiPostJson, deleteJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { HoldingsPeriodReplay, HoldingsPeriodReplayRequest, HoldingsReplayRecord, HoldingsReplayRecordList, HoldingsReplaySince } from "@/types/holdings-period-replay";

const recordRoute = (recordId: string, fundAccountId: string | null) => scopedToAccount(forRecord(UI_API_ROUTES.PortfolioReplayRecordById, recordId), fundAccountId);

export function replayHoldingsPeriod(request: HoldingsPeriodReplayRequest, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return apiPostJson<HoldingsPeriodReplay>(scopedToAccount(UI_API_ROUTES.PortfolioPeriodReplay, fundAccountId), request, withoutFixtures(options));
}

/** Replays again on the holdings and prices at that moment, and keeps that result. */
export function keepHoldingsReplay(request: { replay: HoldingsPeriodReplayRequest; name: string; note: string | null }, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return apiPostJson<HoldingsReplayRecord>(scopedToAccount(UI_API_ROUTES.PortfolioReplayRecords, fundAccountId), request, withoutFixtures(options));
}

export function listHoldingsReplayRecords(fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return apiGetJson<HoldingsReplayRecordList>(scopedToAccount(UI_API_ROUTES.PortfolioReplayRecords, fundAccountId), withoutFixtures(options));
}

export function readHoldingsReplayRecord(recordId: string, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return apiGetJson<HoldingsReplayRecord>(recordRoute(recordId, fundAccountId), withoutFixtures(options));
}

/** Deletes it for good; nothing else depends on it. */
export function deleteHoldingsReplayRecord(recordId: string, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return deleteJson<null>(recordRoute(recordId, fundAccountId), withoutFixtures(options));
}

export function compareHoldingsReplaySince(recordId: string, fundAccountId: string | null, options: ApiRequestOptions = {}) {
  return apiPostJson<HoldingsReplaySince>(scopedToAccount(forRecord(UI_API_ROUTES.PortfolioReplayRecordSince, recordId), fundAccountId), undefined, withoutFixtures(options));
}
