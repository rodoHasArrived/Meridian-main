import type { LossToleranceAction } from "./strategy-deployment-draft";
import type { StrategyRunBehaviourMeasure, StrategyRunBehaviourWindow } from "./strategy-lifecycle";

export type StrategyRunActivityStatus = "active" | "paused" | "not-loaded" | "ended" | "unknown";

/** What the trading engine is doing with a run at the moment it is asked. */
export interface StrategyRunActivity {
  status: StrategyRunActivityStatus;
  detail: string;
  activationStartedAt: string | null;
  lastMarketEventAt: string | null;
  eventsProcessed: number | null;
}

export interface StrategyRunMonitoringFinding {
  code: string;
  /** Orders attention. It is not a risk measure. */
  severity: "act" | "review" | "information";
  summary: string;
  detail: string;
  /** When it arose. Null for an operational condition, which a review does not clear. */
  since: string | null;
}

/** What a run had done since its activation, retained at a day close and when the activation ended. */
export interface StrategyRunObservation {
  observationId: string;
  runId: string;
  activationId: string;
  activationStartedAt: string;
  resumesRun: boolean;
  kind: "opened" | "day-close" | "ended" | "failed";
  sequence: number;
  sessionDate: string;
  observedAt: string;
  startingCapital: number;
  cash: number;
  equity: number;
  /** True when equity is the whole financial account's and not the run's own. */
  describesWholeAccount: boolean;
  maxDrawdown: number;
  maxDrawdownFraction: number;
  openPositions: number;
  fillCount: number;
  tradedNotional: number;
  fillPrincipal: number;
  commissions: number;
  fillsWithReportedCommission: number;
  eventsProcessed: number;
  lastMarketEventAt: string | null;
  ordersPlaced: number;
  ordersRefused: number;
  ordersAwaitingApproval: number;
  ordersWorking: number;
  /** The activation the run record names before this one. */
  previousActivationId?: string | null;
  /** The price each holding was valued at. Absent in older records and for a whole account. */
  holdingMarks?: Record<string, number> | null;
  /** True when a restarted run is valued from its own capital, fills and holdings. */
  continuesRunBook?: boolean;
  /** Why a restarted run's own book could not be continued. */
  runBookGap?: string | null;
  /** Orders the run stopped tracking without knowing all they filled. */
  ordersNotAccounted?: number;
}

/** The run's largest measured fall beside the tolerance it was approved under. Null is not stated or not measured, never zero. */
export interface StrategyRunToleranceReading {
  draftId: string | null;
  draftRevision: number | null;
  lossTolerance: number | null;
  currency: string | null;
  plannedCapital: number | null;
  runCapital: number | null;
  maxDrawdown: number | null;
  exceeded: boolean | null;
  /** What the cited draft chose for a passed tolerance. Null when no tolerance is stated. */
  onExceeded?: LossToleranceAction | null;
}

/** A paper or live run as its retained observations describe it. Reading it changes nothing. */
export interface StrategyRunMonitoring {
  runId: string;
  runMode: string;
  strategyId: string;
  strategyName: string;
  asOf: string;
  activity: StrategyRunActivity;
  summary: string;
  findings: StrategyRunMonitoringFinding[];
  researchRunId: string | null;
  sameStrategyVersion: boolean | null;
  observed: StrategyRunBehaviourWindow | null;
  research: StrategyRunBehaviourWindow | null;
  measures: StrategyRunBehaviourMeasure[];
  tolerance: StrategyRunToleranceReading;
  observations: StrategyRunObservation[];
  observationCount: number;
  unreadableRecords: number;
  method: string;
  authorityStatement: string;
}
