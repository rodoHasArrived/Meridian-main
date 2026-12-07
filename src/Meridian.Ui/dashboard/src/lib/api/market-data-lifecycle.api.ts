/**
 * Client functions for the market-data lifecycle endpoints (`/api/storage/lifecycle/*`).
 *
 * The host's preservation-hold register is the authority the retention sweep consults. These
 * wrappers read it, place and release holds, read the disposition preview (which deletes
 * nothing), and read the retained disposal receipts.
 */

import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import {
  STORAGE_LIFECYCLE_API_ENDPOINTS,
  storageLifecycleDispositionPreviewEndpoint,
  storageLifecycleHoldReleaseEndpoint
} from "@/lib/workstation-endpoints";
import type {
  MarketDataDispositionPreview,
  MarketDataDispositionReceiptLog,
  MarketDataPreservationHold,
  MarketDataPreservationHoldRegister,
  MarketDataPreservationHoldRequest
} from "@/types/market-data-lifecycle.types";

export function getMarketDataDispositionPreview(
  retentionDays?: number,
  options: ApiRequestOptions = {}
): Promise<MarketDataDispositionPreview> {
  return apiGetJson<MarketDataDispositionPreview>(storageLifecycleDispositionPreviewEndpoint(retentionDays), options);
}

export function getMarketDataPreservationHolds(options: ApiRequestOptions = {}): Promise<MarketDataPreservationHoldRegister> {
  return apiGetJson<MarketDataPreservationHoldRegister>(STORAGE_LIFECYCLE_API_ENDPOINTS.holds, options);
}

export function placeMarketDataPreservationHold(
  request: MarketDataPreservationHoldRequest,
  options: ApiRequestOptions = {}
): Promise<MarketDataPreservationHold> {
  return apiPostJson<MarketDataPreservationHold>(STORAGE_LIFECYCLE_API_ENDPOINTS.holds, request, options);
}

export function releaseMarketDataPreservationHold(
  holdId: string,
  reason: string,
  options: ApiRequestOptions = {}
): Promise<MarketDataPreservationHold> {
  return apiPostJson<MarketDataPreservationHold>(storageLifecycleHoldReleaseEndpoint(holdId), { reason }, options);
}

export function getMarketDataDispositionReceipts(options: ApiRequestOptions = {}): Promise<MarketDataDispositionReceiptLog> {
  return apiGetJson<MarketDataDispositionReceiptLog>(STORAGE_LIFECYCLE_API_ENDPOINTS.dispositionReceipts, options);
}
