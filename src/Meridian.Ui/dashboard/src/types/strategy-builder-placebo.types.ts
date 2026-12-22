// Wire types of the Strategy Builder placebo (random-timing) study. Kept apart from
// strategy-builder.types.ts, which is at the file-size limit.
import type { StrategyBuilderBacktestRequest, StrategyBuilderValidation } from "./strategy-builder.types";

// --- Placebo study (`/placebo`) ---

export interface StrategyBuilderPlaceboRequest {
  backtest: StrategyBuilderBacktestRequest;
  /** Random-timing portfolios to draw, 100 to 5000; the service defaults to 1000. */
  draws?: number;
  /** Seed of the draws; the same seed and run give the same figures. */
  seed?: number;
}

export type StrategyBuilderPlaceboReading = "BeatsRandomTiming" | "Inconclusive" | "WorseThanRandomTiming";

export type StrategyBuilderPlaceboActualPosition = "WithinRange" | "BelowRange" | "AboveRange";

export interface StrategyBuilderPlaceboBin {
  lower: number;
  upper: number;
  count: number;
}

/** Every return is a fraction per trade, from close to close and before costs. */
export interface StrategyBuilderPlaceboResult {
  tradesCompared: number;
  /** Closed trades left out because they could not be priced close to close; never counted as zero. */
  excludedTrades: number;
  sessions: number;
  draws: number;
  seed: number;
  actualMeanReturn: number;
  /** The engine's mean return per trade at its fills, after costs. For reference; not part of the comparison. */
  realizedNetMeanReturn?: number | null;
  placeboMeanReturn: number;
  placeboMedian: number;
  placeboP05: number;
  placeboP95: number;
  placeboStandardDeviation: number;
  /** Actual less the random-timing mean: what is left after the instruments' own drift. */
  timingContribution: number;
  drawsAtOrAboveActual: number;
  drawsAtOrBelowActual: number;
  /** One-sided, (drawsAtOrAboveActual + 1) / (draws + 1). */
  pValue: number;
  lowerTailPValue: number;
  histogram: StrategyBuilderPlaceboBin[];
  actualPosition: StrategyBuilderPlaceboActualPosition;
  /** Null when the actual lies outside the range of the draws. */
  actualBin?: number | null;
  reading: StrategyBuilderPlaceboReading;
  reason: string;
}

export interface StrategyBuilderPlaceboResponse {
  validation: StrategyBuilderValidation;
  /** Null when the study did not run. */
  result?: StrategyBuilderPlaceboResult | null;
  /** The assumptions the figures rest on. */
  method?: string[] | null;
  warnings?: string[] | null;
  error?: string | null;
}
