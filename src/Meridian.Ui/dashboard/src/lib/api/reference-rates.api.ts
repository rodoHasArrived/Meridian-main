/**
 * Public reference-rate publishers: exchange fixings resolved for one pair and date, and loan index
 * fixings compared with a publisher. Every call contacts the publisher on request; nothing is cached
 * or fabricated, so development fixtures are never substituted.
 */

import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  PublishedIndexFixingReview,
  RecordPublishedIndexFixingsRequest,
  RecordPublishedIndexFixingsResult,
  ReferenceFxResolution,
  ReferenceRateSource
} from "@/types/reference-rates.types";

const live = (options: ApiRequestOptions) => ({ ...options, allowDevelopmentFallback: false });

export function listReferenceRateSources(options: ApiRequestOptions = {}) {
  return apiGetJson<ReferenceRateSource[]>(UI_API_ROUTES.ReferenceRateSources, live(options));
}

export function resolveReferenceFxRate(
  request: { source?: string; from: string; to: string; date: string },
  options: ApiRequestOptions = {}
) {
  const query = new URLSearchParams({ from: request.from, to: request.to, date: request.date });
  if (request.source) query.set("source", request.source);
  return apiGetJson<ReferenceFxResolution>(`${UI_API_ROUTES.ReferenceFxResolve}?${query.toString()}`, live(options));
}

export function getPublishedIndexFixingReview(
  request: { index: string; provider: string; series?: string; from: string; to: string },
  options: ApiRequestOptions = {}
) {
  const query = new URLSearchParams({ index: request.index, provider: request.provider, from: request.from, to: request.to });
  if (request.series) query.set("series", request.series);
  return apiGetJson<PublishedIndexFixingReview>(`${UI_API_ROUTES.DirectLendingPublishedIndexFixings}?${query.toString()}`, live(options));
}

export function recordPublishedIndexFixings(request: RecordPublishedIndexFixingsRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<RecordPublishedIndexFixingsResult>(UI_API_ROUTES.DirectLendingRecordPublishedIndexFixings, request, live(options));
}
