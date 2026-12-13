/**
 * Client functions for the market-data lifecycle endpoints (`/api/storage/lifecycle/*`).
 *
 * The host's preservation-hold register is the authority the retention sweep consults. These
 * wrappers read it, place and release holds, read the disposition preview (which deletes
 * nothing), read the retained disposal receipts, and re-check archived partitions against the
 * hashes tier migration recorded (read-only).
 */

import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { queryString } from "@/lib/endpoint-query-string";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { routeWithParam } from "@/lib/workstation-endpoints";
import type {
  MarketDataArchiveIntegrityReport,
  MarketDataDispositionPreview,
  MarketDataDispositionReceiptLog,
  MarketDataPreservationHold,
  MarketDataPreservationHoldRegister,
  MarketDataPreservationHoldRequest
} from "@/types/market-data-lifecycle.types";

/** Market-data lifecycle: host preservation holds, the read-only disposition preview, and disposal receipts. */
export const STORAGE_LIFECYCLE_API_ENDPOINTS = {
  holds: UI_API_ROUTES.StorageLifecycleHolds,
  holdRelease: UI_API_ROUTES.StorageLifecycleHoldRelease,
  dispositionPreview: UI_API_ROUTES.StorageLifecycleDispositionPreview,
  dispositionReceipts: UI_API_ROUTES.StorageLifecycleDispositionReceipts,
  archiveIntegrity: UI_API_ROUTES.StorageLifecycleArchiveIntegrity
} as const;

export function storageLifecycleHoldReleaseEndpoint(holdId: string): string {
  return routeWithParam(STORAGE_LIFECYCLE_API_ENDPOINTS.holdRelease, "holdId", holdId);
}

export function storageLifecycleDispositionPreviewEndpoint(retentionDays?: number, maxItems?: number): string {
  return `${STORAGE_LIFECYCLE_API_ENDPOINTS.dispositionPreview}${queryString({ retentionDays, maxItems })}`;
}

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

/** Read-only: re-hashes archived partitions and compares each with the hash recorded when it was archived. */
export function getMarketDataArchiveIntegrity(options: ApiRequestOptions = {}): Promise<MarketDataArchiveIntegrityReport> {
  return apiGetJson<MarketDataArchiveIntegrityReport>(STORAGE_LIFECYCLE_API_ENDPOINTS.archiveIntegrity, options);
}
