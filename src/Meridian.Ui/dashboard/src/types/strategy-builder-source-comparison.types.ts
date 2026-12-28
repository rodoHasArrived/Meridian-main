import type { StrategyBuilderProviderAgreement, StrategyBuilderProviderImpact, StrategyBuilderProviderRunStatus } from "./strategy-builder-provider-sensitivity.types";

/** One source's run in a retained source comparison. Figures are null unless the run happened. */
export interface StrategyBuilderSourceRunEvidence {
  source: string;
  status: StrategyBuilderProviderRunStatus;
  netPnl?: number | null;
  totalReturn?: number | null;
  entries?: number | null;
  closedTrades?: number | null;
  /** Null when no rules-off baseline was run. */
  ruleContribution?: number | null;
}

/** Two sources' runs set against each other. Differences are the second less the first; day counts are summed over the instruments. */
export interface StrategyBuilderSourcePairEvidence {
  impact?: StrategyBuilderProviderImpact | null;
  first: string;
  second: string;
  agreement: StrategyBuilderProviderAgreement;
  sharedEntries: number;
  onlyInFirst: number;
  onlyInSecond: number;
  exitDifferences: number;
  netPnlDifference: number;
  totalReturnDifference: number;
  netPnlSignDiffers: boolean;
  /** Null when either run has no baseline. */
  ruleContributionSignDiffers?: boolean | null;
  sharedDays: number;
  disputedDays: number;
  daysOnlyInFirst: number;
  daysOnlyInSecond: number;
  /** Null when the two sources share no day. */
  largestDifferenceBasisPoints?: number | null;
}

/** What a retained source comparison found: counts and signs, without the per-trade and per-instrument lists. */
export interface StrategyBuilderSourceEvidence {
  datasetIdentity?: string | null;
  priceToleranceBasisPoints: number;
  /** One row per source. Fewer than two that ran means there was nothing to compare. */
  sources: StrategyBuilderSourceRunEvidence[];
  comparisons: StrategyBuilderSourcePairEvidence[];
  /** Every stored source, compared or not. A stored source missing from `sources` was left out. */
  storedSources?: string[] | null;
}
