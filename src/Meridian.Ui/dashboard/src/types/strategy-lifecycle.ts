// Read models for the strategy intervention preview (Trading) and the research comparison (Strategy).

/** "observed" holds rows, "observed-empty" is a measured zero, "unavailable" is unknown and never zero. */
export type StrategyInterventionReadState = "observed" | "observed-empty" | "unavailable";

export interface StrategyInterventionOrder {
  orderId: string;
  symbol: string;
  side: string;
  type: string;
  quantity: number;
  filledQuantity: number;
  remainingQuantity: number;
  limitPrice: number | null;
  stopPrice: number | null;
  status: string;
  createdAt: string;
}

export interface StrategyInterventionEffect {
  code: string;
  applies: "will" | "will-not" | "blocks";
  text: string;
}

export interface StrategyInterventionPreview {
  strategyId: string;
  action: "pause" | "stop";
  observedAt: string;
  status: string;
  runId: string | null;
  runMode: "Paper" | "Live" | "Backtest" | null;
  commandAccepted: boolean;
  commandRefusal: string | null;
  workingOrders: {
    state: StrategyInterventionReadState;
    count: number | null;
    awaitingApprovalCount: number | null;
    partiallyFilledCount: number | null;
    withheldCount: number | null;
    otherRunCount: number | null;
    orders: StrategyInterventionOrder[];
    detail: string;
  };
  positions: {
    state: StrategyInterventionReadState;
    count: number | null;
    rowsWithheld: boolean;
    positions: Array<{ symbol: string; quantity: number }>;
    detail: string;
  };
  authorization: {
    state: "not-applicable" | "unavailable" | "Active" | "Blocked" | "Expired" | "Revoked";
    detail: string;
  };
  effects: StrategyInterventionEffect[];
  warnings: string[];
}

export type StrategyRunResearchComparisonStatus =
  | "compared"
  | "not-a-deployed-run"
  | "no-research-run"
  | "observed-result-unavailable"
  | "research-result-unavailable";

export type StrategyRunBehaviourUnit = "per-day" | "fraction-of-capital-per-day" | "currency" | "bps" | "fraction";

export type StrategyRunBehaviourReading =
  | "within-range"
  | "above-range"
  | "below-range"
  | "small-sample"
  | "not-judged"
  | "unavailable";

export interface StrategyRunBehaviourWindow {
  from: string;
  to: string;
  weekdays: number;
  initialCapital: number;
  fillCount: number | null;
  tradedNotional: number | null;
}

export interface StrategyRunBehaviourMeasure {
  code: string;
  label: string;
  unit: StrategyRunBehaviourUnit;
  research: number | null;
  observed: number | null;
  /** Observed divided by research. */
  ratio: number | null;
  /** Lowest observed value read as within range, in the measure's unit. */
  lowerBound: number | null;
  /** Highest observed value read as within range, in the measure's unit. */
  upperBound: number | null;
  reading: StrategyRunBehaviourReading;
  detail: string;
}

export interface StrategyRunResearchComparison {
  runId: string;
  runMode: string;
  researchRunId: string | null;
  status: StrategyRunResearchComparisonStatus;
  summary: string;
  observed: StrategyRunBehaviourWindow | null;
  research: StrategyRunBehaviourWindow | null;
  observedStrategyArtifactId: string | null;
  researchStrategyArtifactId: string | null;
  sameStrategyVersion: boolean | null;
  measures: StrategyRunBehaviourMeasure[];
  notes: string[];
  method: string;
}
