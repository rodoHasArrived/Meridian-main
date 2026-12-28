/** Whether one recorded backtest is, or can be, in strategy history. */
export type StrategyBuilderPublicationStatus = "Ready" | "Published" | "Blocked" | "NotFound";

/** What a run in strategy history rests on, shown before and after it is added. Dates are yyyy-MM-dd. */
export interface StrategyBuilderPublicationFacts {
  dataset: string;
  /** Null when the run read unsealed data, or the record did not keep the identity. */
  datasetIdentity?: string | null;
  from: string;
  to: string;
  symbols: string[];
  initialCapital: number;
  slippageBasisPoints: number;
  commissionPerShare: number;
  commissionMinimum: number;
  corporateActions: string;
  fillCount: number;
  /** Distinct variants counted for the definition; null when the count cannot be read. */
  trialCount?: number | null;
  providerAgreement: string;
  reproduction: "NotRunAgain" | "Reproduced" | "Diverged";
  reproductionCheckedAt?: string | null;
  /** What the record does not hold, so the run cannot show it. */
  notRetained: string[];
  /** Why the run can never be promoted. */
  promotionNote: string;
}

export interface StrategyBuilderPublication {
  status: StrategyBuilderPublicationStatus;
  evidenceId: string;
  facts?: StrategyBuilderPublicationFacts | null;
  runId?: string | null;
  error?: string | null;
  alreadyPublished?: boolean;
}

/** How far other saved definitions already used the same instruments over the same days. A notice only. */
export interface StrategyBuilderWindowUse {
  definitions: number;
  variants: number;
  /** Definitions with variants counted before instruments and dates were noted: whether they used this window is unknown. */
  definitionsWithoutWindow: number;
  variantsWithoutWindow: number;
  unreadableDefinitions: number;
}
