// Benchmark-relative metrics and the source-comparison overlay, split out of
// strategy-builder.types.ts, which is at the file-size limit.

/** `Available`: measured. `Unavailable`: every number is null and `unavailableReason` says why. */
export type BenchmarkMetricsStatus = "Available" | "Unavailable";

/**
 * The run measured against a benchmark symbol on the dates both series have. Returns are fractions
 * (0.05 = 5%); alpha and tracking error are annualized over `periodsPerYear` observations.
 */
export interface BenchmarkRelativeMetrics {
  benchmarkSymbol: string;
  status: BenchmarkMetricsStatus | string;
  unavailableReason?: string | null;
  /** Paired return observations used. */
  alignedObservations: number;
  minimumObservations: number;
  periodsPerYear: number;
  alphaRiskFreeRate?: number | null;
  firstAlignedDate?: string | null;
  lastAlignedDate?: string | null;
  priceBasis?: string | null;
  /** `AdjustedBars`, `RawWithRunActions` or `RawPriceOnly`; absent when the engine did not choose one. */
  priceTreatment?: string | null;
  beta?: number | null;
  annualizedAlpha?: number | null;
  correlation?: number | null;
  annualizedTrackingError?: number | null;
  informationRatio?: number | null;
  /** Strategy less benchmark compounded return over the aligned window. */
  activeReturn?: number | null;
  strategyAlignedReturn?: number | null;
  benchmarkTotalReturn?: number | null;
  /** Positive fraction. */
  benchmarkMaxDrawdown?: number | null;
}

/** Portfolio value at one day's close in one source's run. */
export interface StrategyBuilderProviderEquityPoint {
  date: string;
  equity: number;
}

/** Both sources' closes for one instrument on the day a trade was entered by one run only. */
export interface StrategyBuilderProviderDayClose {
  alias: string;
  symbol: string;
  /** The pair's first source; null when it has no bar that day. */
  firstClose: number | null;
  /** The pair's second source; null when it has no bar that day. */
  secondClose: number | null;
  /** Relative to the closes' average, in basis points; null unless both have a bar. */
  differenceBasisPoints: number | null;
  /** True when the difference is above the study's tolerance. */
  disputed: boolean;
}
