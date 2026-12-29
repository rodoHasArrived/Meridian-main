import { useCallback, useEffect, useRef, useState } from "react";
import type { ApiRequestOptions } from "@/lib/api";
import { isApiError } from "@/lib/api-errors";
import {
  getHighLatencyQualitySymbols,
  getLowCompletenessQualitySymbols,
  getQualityCompletenessSummary,
  getQualityHealth,
  getQualityLatencyStatistics,
  getStaleQualitySymbols,
  getTopErrorQualitySymbols,
  getUnacknowledgedQualityAnomalies,
  getUnhealthyQualitySymbols
} from "./quality-read.api";

export const HIGH_LATENCY_THRESHOLD_MS = 100;
export const TOP_ERROR_SYMBOL_COUNT = 10;
export const UNACKNOWLEDGED_ANOMALY_COUNT = 25;

type ReadState<T> =
  | { status: "loading"; data: null; reason: null }
  | { status: "available"; data: T; reason: null }
  | { status: "failed" | "denied" | "unavailable"; data: null; reason: string };

export type QualityRead<T> = ReadState<T> & { label: string; reload: () => Promise<void> };

function query<T>(label: string, load: (options: ApiRequestOptions) => Promise<T>, valid: (value: T) => boolean) {
  return { label, load, valid };
}

const text = (value: unknown) => typeof value === "string" && value.trim().length > 0;
const count = (value: number) => Number.isSafeInteger(value) && value >= 0;
const timestamp = (value: string) => text(value) && Number.isFinite(Date.parse(value));

// A successful HTTP request can still lack evidence. Validate the fields used by the
// watch and its gap inspector before publishing any counts or issuing an empty verdict.
const health = query("Health", getQualityHealth, value =>
  text(value.status) && Number.isFinite(value.score) && timestamp(value.timestamp)
  && [value.activeSymbols, value.symbolsWithIssues, value.gapsLast5Min, value.errorsLast5Min, value.anomaliesLast5Min].every(count));
const unhealthy = query("Unhealthy symbols", getUnhealthyQualitySymbols, rows =>
  Array.isArray(rows) && rows.every(row => text(row?.symbol) && count(row.state) && Number.isFinite(row.score)
    && timestamp(row.lastEvent) && text(row.timeSinceLastEvent) && Array.isArray(row.activeIssues) && row.activeIssues.every(text)));
const latency = query("Latency statistics", getQualityLatencyStatistics, value =>
  count(value.totalSamples) && count(value.symbolsTracked) && timestamp(value.calculatedAt)
  && [value.globalMeanMs, value.globalP50Ms, value.globalP90Ms, value.globalP99Ms].every(Number.isFinite));
const slow = query("High latency", options => getHighLatencyQualitySymbols(HIGH_LATENCY_THRESHOLD_MS, options), rows =>
  Array.isArray(rows) && rows.every(row => text(row?.symbol) && Number.isFinite(row.p99Ms)));
const errors = query("Top error symbols", options => getTopErrorQualitySymbols(TOP_ERROR_SYMBOL_COUNT, options), rows =>
  Array.isArray(rows) && rows.every(row => text(row?.symbol) && count(row.errorCount)));
const completeness = query("Completeness summary", getQualityCompletenessSummary, value =>
  [value.totalSymbolDates, value.symbolsTracked, value.datesTracked, value.totalExpectedEvents].every(count)
  && [value.overallCoverage, value.averageScore, value.minScore, value.maxScore].every(Number.isFinite)
  && timestamp(value.calculatedAt) && value.gradeDistribution != null && typeof value.gradeDistribution === "object"
  && !Array.isArray(value.gradeDistribution) && Object.values(value.gradeDistribution).every(count));
const low = query("Low completeness", options => getLowCompletenessQualitySymbols({}, options), rows =>
  Array.isArray(rows) && rows.every(row => text(row?.symbol) && text(row.grade) && timestamp(row.calculatedAt)
    && /^\d{4}-\d{2}-\d{2}$/.test(row.date) && timestamp(row.date) && Number.isFinite(row.score)
    && Number.isFinite(row.coveragePercent) && [row.actualEvents, row.expectedEvents, row.missingEvents].every(count)));
const anomalies = query("Unacknowledged anomalies", options => getUnacknowledgedQualityAnomalies(UNACKNOWLEDGED_ANOMALY_COUNT, options), rows =>
  Array.isArray(rows) && rows.every(row => text(row?.id) && text(row.symbol) && count(row.type) && count(row.severity)
    && typeof row.description === "string" && timestamp(row.detectedAt) && row.isAcknowledged === false
    && Number.isFinite(row.deviationPercent) && Number.isFinite(row.zScore)));
const stale = query("Stale symbols", getStaleQualitySymbols, rows => Array.isArray(rows) && rows.every(text));

const loading = { status: "loading", data: null, reason: null } as const;

type QualityQuery<T> = ReturnType<typeof query<T>>;

function useQualityRead<T>({ label, load, valid }: QualityQuery<T>) {
  const [state, setState] = useState<ReadState<T>>(loading);
  const active = useRef<AbortController | null>(null);
  const reload = useCallback(async () => {
    active.current?.abort();
    const controller = new AbortController();
    active.current = controller;
    setState(loading);
    try {
      const data = await load({ signal: controller.signal, allowDevelopmentFallback: false });
      if (controller.signal.aborted) return;
      setState(data != null && valid(data)
        ? { status: "available", data, reason: null }
        : { status: "unavailable", data: null, reason: "The service returned incomplete or invalid evidence." });
    } catch (error) {
      if (controller.signal.aborted) return;
      const status = isApiError(error) ? error.status : null;
      if (status === 401 || status === 403) {
        setState({ status: "denied", data: null, reason: "Access unavailable." });
      } else {
        setState({
          status: status === 404 || status === 503 ? "unavailable" : "failed",
          data: null,
          reason: error instanceof Error && error.message ? error.message : "Request failed."
        });
      }
    }
  }, [load, valid]);
  useEffect(() => {
    void reload();
    return () => active.current?.abort();
  }, [reload]);
  return { ...state, label, reload } satisfies QualityRead<T>;
}

/** Each read settles and retries on its own. A header refresh supersedes all nine. */
export function useQualityWatch() {
  return {
    health: useQualityRead(health),
    unhealthy: useQualityRead(unhealthy),
    latency: useQualityRead(latency),
    slowSymbols: useQualityRead(slow),
    errorSymbols: useQualityRead(errors),
    completeness: useQualityRead(completeness),
    lowCompleteness: useQualityRead(low),
    anomalies: useQualityRead(anomalies),
    staleSymbols: useQualityRead(stale)
  };
}
