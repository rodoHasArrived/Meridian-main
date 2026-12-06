/**
 * Client functions for the `/api/quality/*` rollup routes.
 *
 * Thin wrappers over the shared workstation API client so errors, aborts, and
 * no-host fixture semantics stay aligned with the rest of the dashboard.
 */

import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import {
  qualityCompletenessSummaryEndpoint,
  qualityDropsEndpoint,
  qualityHealthEndpoint,
  qualityHighLatencySymbolsEndpoint,
  qualityLatencyStatisticsEndpoint,
  qualityLowCompletenessEndpoint,
  qualityStaleSymbolsEndpoint,
  qualitySymbolGapAnalysisEndpoint,
  qualityTopErrorSymbolsEndpoint,
  qualityUnacknowledgedAnomaliesEndpoint,
  qualityUnhealthySymbolsEndpoint
} from "@/lib/workstation-endpoints";
import type {
  QualityAnomaly,
  QualityCompletenessScore,
  QualityCompletenessSummary,
  QualityDroppedEvents,
  QualityHealthSnapshot,
  QualityHighLatencySymbol,
  QualityLatencyStatistics,
  QualitySymbolHealth,
  QualitySymbolGapAnalysis,
  QualityTopErrorSymbol
} from "@/types/data-quality-watch.types";

/** Events the pipeline discarded under backpressure since the host started. */
export function getQualityDroppedEvents(options: ApiRequestOptions = {}): Promise<QualityDroppedEvents> {
  return apiGetJson<QualityDroppedEvents>(qualityDropsEndpoint(), { ...options, allowDevelopmentFallback: false });
}

export function getQualityHealth(options: ApiRequestOptions = {}): Promise<QualityHealthSnapshot> {
  return apiGetJson<QualityHealthSnapshot>(qualityHealthEndpoint(), options);
}

export function getUnhealthyQualitySymbols(options: ApiRequestOptions = {}): Promise<QualitySymbolHealth[]> {
  return apiGetJson<QualitySymbolHealth[]>(qualityUnhealthySymbolsEndpoint(), options);
}

export function getQualityLatencyStatistics(options: ApiRequestOptions = {}): Promise<QualityLatencyStatistics> {
  return apiGetJson<QualityLatencyStatistics>(qualityLatencyStatisticsEndpoint(), options);
}

export function getHighLatencyQualitySymbols(
  thresholdMs?: number,
  options: ApiRequestOptions = {}
): Promise<QualityHighLatencySymbol[]> {
  return apiGetJson<QualityHighLatencySymbol[]>(qualityHighLatencySymbolsEndpoint(thresholdMs), options);
}

export function getTopErrorQualitySymbols(
  count?: number,
  options: ApiRequestOptions = {}
): Promise<QualityTopErrorSymbol[]> {
  return apiGetJson<QualityTopErrorSymbol[]>(qualityTopErrorSymbolsEndpoint(count), options);
}

export function getQualityCompletenessSummary(
  options: ApiRequestOptions = {}
): Promise<QualityCompletenessSummary> {
  return apiGetJson<QualityCompletenessSummary>(qualityCompletenessSummaryEndpoint(), options);
}

export function getLowCompletenessQualitySymbols(
  query: { date?: string; threshold?: number } = {},
  options: ApiRequestOptions = {}
): Promise<QualityCompletenessScore[]> {
  return apiGetJson<QualityCompletenessScore[]>(qualityLowCompletenessEndpoint(query), options);
}

export function getUnacknowledgedQualityAnomalies(
  count?: number,
  options: ApiRequestOptions = {}
): Promise<QualityAnomaly[]> {
  return apiGetJson<QualityAnomaly[]>(qualityUnacknowledgedAnomaliesEndpoint(count), options);
}

/** Symbols the detector has stopped seeing data for; the route returns bare tickers. */
export function getStaleQualitySymbols(options: ApiRequestOptions = {}): Promise<string[]> {
  return apiGetJson<string[]>(qualityStaleSymbolsEndpoint(), options);
}

/** Only return detector evidence for the selected row, including every row's scope. */
export async function getQualitySymbolGapAnalysis(
  symbol: string, date: string, options: ApiRequestOptions = {}
): Promise<QualitySymbolGapAnalysis> {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(date)) {
    throw new Error("The completeness observation is missing a valid date.");
  }
  const analysis = await apiGetJson<QualitySymbolGapAnalysis>(
    qualitySymbolGapAnalysisEndpoint(symbol, date), { ...options, allowDevelopmentFallback: false }
  );
  if (analysis?.symbol !== symbol || analysis.date !== date) {
    throw new Error("The detector returned a different symbol or date.");
  }
  if (!Array.isArray(analysis.gaps) || analysis.totalGaps !== analysis.gaps.length ||
      !Number.isFinite(Date.parse(analysis.analyzedAt)) || analysis.gaps.some(gap => {
        const start = Date.parse(gap.gapStart);
        const end = Date.parse(gap.gapEnd);
        return gap.symbol?.toUpperCase() !== symbol.toUpperCase() || !Number.isFinite(start) ||
          !Number.isFinite(end) || end < start || new Date(start).toISOString().slice(0, 10) !== date ||
          !gap.eventType || !gap.duration;
      })) {
    throw new Error("The detector returned incomplete or inconsistent gap evidence.");
  }
  return analysis;
}
