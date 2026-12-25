// Mirrors Meridian.Strategies: StrategyRunExpectedBehaviourDto and ExpectedBehaviourEnvelope
// (GET /api/workstation/runs/{runId}/expected-behaviour) and StrategyRunPostMortem
// (GET/POST /api/workstation/runs/{runId}/retirement, GET /api/workstation/run-retirements).
import type { StrategyRunThesisLink } from "./investment-thesis";

export type ExpectedBehaviourStatus =
  | "compared"
  | "not-promoted"
  | "no-envelope"
  | "no-realized-result"
  | "envelope-detail-not-retained"
  | "figures-withheld"
  | "realized-detail-not-retained";

export type ExpectedBehaviourBasis = "walk-forward-out-of-sample" | "in-sample-backtest" | "detail-not-retained";

export type ExpectedBehaviourMeasureCode =
  | "trade-return-bps"
  | "hit-rate"
  | "mean-holding-period-hours"
  | "daily-return-bps"
  | "mean-daily-turnover"
  | "commission-cost-bps";

export type ExpectedBehaviourMeasureStatus = "placed" | "insufficient-sample" | "unavailable";

export type ExpectedBehaviourBand = "below-p5" | "p5-p25" | "p25-p75" | "p75-p95" | "above-p95";

/** The 5th, 25th, 50th, 75th and 95th percentiles of a distribution. */
export interface BehaviourQuantiles {
  p5: number;
  p25: number;
  p50: number;
  p75: number;
  p95: number;
}

/** Recorded with a promotion. Returns and costs are basis points; hit rate and turnover are fractions of 1. */
export interface ExpectedBehaviourEnvelope {
  basis: ExpectedBehaviourBasis | string;
  isInSample: boolean;
  sourceRunIds: string[];
  walkForwardReportId?: string | null;
  tradeCount: number;
  fillCount: number;
  tradeReturnBps?: BehaviourQuantiles | null;
  hitRate?: number | null;
  meanHoldingPeriodHours?: number | null;
  dayCount: number;
  dailyReturnBps?: BehaviourQuantiles | null;
  meanDailyTurnover?: number | null;
  commissionCostBps?: number | null;
  slippageAssumptionBps: number;
  recordedAt: string;
}

export interface ExpectedBehaviourMeasureReading {
  measure: ExpectedBehaviourMeasureCode | string;
  status: ExpectedBehaviourMeasureStatus | string;
  realizedSampleSize: number;
  envelopeSampleSize: number;
  /** For a distribution measure, the realized median. */
  realized?: number | null;
  /** For a distribution measure, the envelope median. */
  expected?: number | null;
  envelope?: BehaviourQuantiles | null;
  band?: ExpectedBehaviourBand | string | null;
  realizedBelowP5Fraction?: number | null;
  realizedAboveP95Fraction?: number | null;
  detail: string;
}

export interface ExpectedBehaviourComparison {
  basis: string;
  envelopeIsInSample: boolean;
  minimumTrades: number;
  minimumDays: number;
  measures: ExpectedBehaviourMeasureReading[];
  method: string;
}

/** One day-end against the run's first day-end with positive equity. */
export interface ExpectedBehaviourRealizedDay {
  date: string;
  /** Day-on-day observations since the first day-end; 0 on the first. */
  dayIndex: number;
  equity: number;
  cumulativePnl: number;
  cumulativeReturnBps: number;
}

export interface ExpectedBehaviourRealizedPath {
  /** Day-ends read; `days` may hold fewer when the path was thinned. */
  dayCount: number;
  thinned: boolean;
  days: ExpectedBehaviourRealizedDay[];
}

export interface StrategyRunExpectedBehaviour {
  runId: string;
  runMode: string;
  status: ExpectedBehaviourStatus | string;
  promotionId?: string | null;
  envelope?: ExpectedBehaviourEnvelope | null;
  comparison?: ExpectedBehaviourComparison | null;
  detail: string;
  /** Only on a live read whose status is "compared"; never on a retained post-mortem. */
  realizedPath?: ExpectedBehaviourRealizedPath | null;
}

/** StrategyRetirementReasons.All, in the server's order. */
export type StrategyRetirementReasonCode = "Decay" | "Data" | "ExecutionCost" | "Capacity" | "Operator" | "Other";

export interface RetireStrategyRunRequest {
  reasonCode: StrategyRetirementReasonCode;
  reasonText: string;
}

export interface StrategyRunRealizedSummary {
  startedAt: string;
  endedAt?: string | null;
  terminalStatus?: string | null;
  /** Null when the run's figures are withheld (a whole-account paper session). */
  netPnl?: number | null;
  totalReturn?: number | null;
  maxDrawdown?: number | null;
  sharpeRatio?: number | null;
  fillCount: number;
  totalCommissions?: number | null;
}

export interface StrategyRunPostMortem {
  postMortemId: string;
  runId: string;
  strategyId: string;
  strategyName: string;
  runMode: string;
  strategyArtifactId?: string | null;
  tenantId?: string | null;
  companyId?: string | null;
  reasonCode: StrategyRetirementReasonCode | string;
  reasonText: string;
  retiredBy: string;
  retiredAt: string;
  stoppedByRetirement: boolean;
  stopOperationId?: string | null;
  theses: StrategyRunThesisLink[];
  expectedBehaviour?: StrategyRunExpectedBehaviour | null;
  realized: StrategyRunRealizedSummary;
}

export interface StrategyRunPostMortemList {
  postMortems: StrategyRunPostMortem[];
  unreadableRecords: number;
}
