// Daily source comparisons shared by current study responses and retained Strategy Builder evidence.

export type StrategyBuilderProviderRunStatus = "Ran" | "IncompleteCoverage" | "Failed";

export interface StrategyBuilderProviderPriceDifference {
  alias: string;
  symbol: string;
  sharedDays: number;
  /** Shared days the closes differ by more than the tolerance. */
  disputedDays: number;
  onlyInFirst: number;
  onlyInSecond: number;
  largestDifferenceBasisPoints?: number | null;
  largestDifferenceDate?: string | null;
  firstClose?: number | null;
  secondClose?: number | null;
}

/** What the stored bars show on the day one source entered and the other did not. */
export type StrategyBuilderProviderDifferenceCause = "PriceDisputedThatDay" | "BarMissingThatDay" | "EarlierDifference";

export interface StrategyBuilderProviderEntryDifference {
  rule: string;
  entryDate: string;
  /** The source whose run made the trade. */
  takenBy: string;
  cause: StrategyBuilderProviderDifferenceCause;
  relativePnl?: number | null;
}

export interface StrategyBuilderEquityGap {
  date: string;
  firstEquity: number;
  secondEquity: number;
  difference: number;
}

/** Exact decimal strings from the replay. A missing close is null, never zero. */
export interface StrategyBuilderProviderCloseObservation {
  date: string;
  alias: string;
  symbol: string;
  firstClose: string | null;
  secondClose: string | null;
}

export interface StrategyBuilderProviderExitObservation {
  /** Earlier exit signal for a shared entry. The closing fills can come later. */
  date: string | null;
  rule: string;
  entryDate: string;
  firstExitDate: string | null;
  firstExitReason: string | null;
  secondExitDate: string | null;
  secondExitReason: string | null;
}

/** Server comparison. Monetary gaps are second minus first. Drawdowns are fractions. */
export interface StrategyBuilderProviderImpact {
  /** Earlier retained studies can have counts without these examples. */
  firstDisputedClose?: StrategyBuilderProviderCloseObservation | null;
  firstOneSidedClose?: StrategyBuilderProviderCloseObservation | null;
  firstOneSidedEntry?: { date: string; rule: string; takenBy: string } | null;
  firstDifferentExit?: StrategyBuilderProviderExitObservation | null;
  sharedDates: number;
  firstOnlyDates: number;
  secondOnlyDates: number;
  ambiguousDates: number;
  firstRepeatedSessions: boolean;
  secondRepeatedSessions: boolean;
  differentDates: number;
  firstDifference: StrategyBuilderEquityGap | null;
  widestDifference: StrategyBuilderEquityGap | null;
  lastShared: StrategyBuilderEquityGap | null;
  firstMaxDrawdown: number | null;
  secondMaxDrawdown: number | null;
  firstFillCount: number;
  secondFillCount: number;
  differentFillDates: number | null;
  firstFillDifference: string | null;
  commissionDifference: number;
  beforeCommissionDifference: number;
  incomplete: boolean;
  needsReview: boolean;
}

export type StrategyBuilderProviderAgreement = "Identical" | "SameTradesDifferentResult" | "DifferentTrades";

/** Two sources' runs set against each other. Differences are the second less the first. */
export interface StrategyBuilderProviderComparison {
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
  /** Null when either run has no rules-off baseline. */
  ruleContributionSignDiffers?: boolean | null;
  prices: StrategyBuilderProviderPriceDifference[];
  /** Trades one run entered and the other did not, earliest first; the server lists at most 200. */
  entryDifferences: StrategyBuilderProviderEntryDifference[];
}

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
