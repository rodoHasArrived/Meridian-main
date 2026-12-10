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

export type QualityWatchSnapshot = Awaited<ReturnType<typeof loadQualityWatch>>;

export async function loadQualityWatch(signal: AbortSignal) {
  const options = { signal, allowDevelopmentFallback: false };
  // Store a slot per request so the unavailable reads are named in display order.
  const failures: (string | undefined)[] = [];
  async function read<T>(label: string, request: Promise<T>): Promise<T | null> {
    const index = failures.push(undefined) - 1;
    try {
      return await request;
    } catch (reason) {
      failures[index] = `${label}: ${reason instanceof Error ? reason.message : "Request failed."}`;
      return null;
    }
  }

  const [health, unhealthy, latency, slowSymbols, errorSymbols, completeness, lowCompleteness, anomalies, staleSymbols] =
    await Promise.all([
      read("Health", getQualityHealth(options)),
      read("Unhealthy symbols", getUnhealthyQualitySymbols(options)),
      read("Latency statistics", getQualityLatencyStatistics(options)),
      read("High latency", getHighLatencyQualitySymbols(HIGH_LATENCY_THRESHOLD_MS, options)),
      read("Top error symbols", getTopErrorQualitySymbols(TOP_ERROR_SYMBOL_COUNT, options)),
      read("Completeness summary", getQualityCompletenessSummary(options)),
      read("Low completeness", getLowCompletenessQualitySymbols({}, options)),
      read("Unacknowledged anomalies", getUnacknowledgedQualityAnomalies(UNACKNOWLEDGED_ANOMALY_COUNT, options)),
      read("Stale symbols", getStaleQualitySymbols(options))
    ]);

  const errors = failures.filter((failure): failure is string => failure !== undefined);
  return {
    health, unhealthy, latency, slowSymbols, errorSymbols, completeness, lowCompleteness, anomalies, staleSymbols,
    errors, allUnavailable: errors.length === failures.length
  };
}
