// The promotion review's cross-engine reproduction badge, split out of workstation-1.ts.

/** `Reproduces`, `Differs` or `NotChecked`. Evidence only: no gate reads it. */
export type CrossEngineReproductionStatus = "Reproduces" | "Differs" | "NotChecked";

/** One difference the reconciliation found, in the reconciler's own words. */
export interface CrossEngineNamedDifference {
  category: string;
  subject: string;
  left?: string | null;
  right?: string | null;
  /** The declared assumption difference that explains it; null when none does. */
  attributedTo?: string | null;
}

/** The latest retained cross-engine reconciliation of the run, or `NotChecked`. */
export interface PromotionCrossEngineReproduction {
  status: CrossEngineReproductionStatus | string;
  /** The badge in words, e.g. "Reproduces in NautilusTrader backtest engine within tolerance." */
  statement: string;
  engine?: string | null;
  engineIdentity?: string | null;
  recordId?: string | null;
  recordedAt?: string | null;
  differenceCount?: number;
  differences?: CrossEngineNamedDifference[] | null;
  scenarioId?: string | null;
  syntheticScenario?: boolean | null;
}
