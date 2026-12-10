import type * as qualityApi from "./quality-read.api";

type Sample<Read extends (...args: never[]) => unknown> = Awaited<ReturnType<Read>>;

// Synthetic operator scenario shared by the quality-watch tests and browser validation.
export const qualityWatchScenario = {
  health: {
    status: "degraded",
    score: 0.812,
    activeSymbols: 42,
    symbolsWithIssues: 5,
    gapsLast5Min: 2,
    errorsLast5Min: 7,
    anomaliesLast5Min: 1,
    timestamp: "2026-08-26T16:00:00Z"
  } satisfies Sample<typeof qualityApi.getQualityHealth>,
  unhealthy: [
    {
      symbol: "AAPL",
      state: 2,
      score: 0.41,
      lastEvent: "2026-08-26T15:52:00Z",
      timeSinceLastEvent: "00:08:00",
      activeIssues: ["Sequence gaps"]
    }
  ] satisfies Sample<typeof qualityApi.getUnhealthyQualitySymbols>,
  latency: {
    symbolsTracked: 42,
    totalSamples: 128_400,
    globalMeanMs: 18.4,
    globalP50Ms: 12,
    globalP90Ms: 44.5,
    globalP99Ms: 1240,
    fastestSymbol: "MSFT",
    slowestSymbol: "TSLA",
    distributionsBySymbol: {},
    calculatedAt: "2026-08-26T16:00:00Z"
  } satisfies Sample<typeof qualityApi.getQualityLatencyStatistics>,
  slow: [{ symbol: "TSLA", p99Ms: 1240 }] satisfies Sample<typeof qualityApi.getHighLatencyQualitySymbols>,
  noisy: [{ symbol: "NVDA", errorCount: 1200 }] satisfies Sample<typeof qualityApi.getTopErrorQualitySymbols>,
  completeness: {
    totalSymbolDates: 210,
    averageScore: 0.94,
    minScore: 0.32,
    maxScore: 1,
    symbolsTracked: 42,
    datesTracked: 5,
    totalEvents: 900_000,
    totalExpectedEvents: 950_000,
    overallCoverage: 0.947,
    gradeDistribution: { A: 180, F: 8 },
    calculatedAt: "2026-08-26T16:00:00Z"
  } satisfies Sample<typeof qualityApi.getQualityCompletenessSummary>,
  lowCompleteness: [
    {
      symbol: "TSLA",
      date: "2026-08-26",
      score: 0.42,
      expectedEvents: 20_000,
      actualEvents: 8_400,
      isAutoCalibrated: true,
      missingEvents: 11_600,
      tradingDuration: "06:30:00",
      coveredDuration: "02:44:00",
      coveragePercent: 42,
      calculatedAt: "2026-08-26T16:00:00Z",
      grade: "F"
    }
  ] satisfies Sample<typeof qualityApi.getLowCompletenessQualitySymbols>,
  anomalies: [
    {
      id: "anomaly-1",
      timestamp: "2026-08-26T15:40:00Z",
      symbol: "TSLA",
      type: 0,
      severity: 3,
      description: "Price moved 12 standard deviations in one tick.",
      expectedValue: 250,
      actualValue: 310,
      deviationPercent: 24,
      zScore: 12.4,
      provider: "polygon",
      isAcknowledged: false,
      detectedAt: "2026-08-26T15:40:01Z"
    }
  ] satisfies Sample<typeof qualityApi.getUnacknowledgedQualityAnomalies>,
  stale: [] satisfies Sample<typeof qualityApi.getStaleQualitySymbols>
};
