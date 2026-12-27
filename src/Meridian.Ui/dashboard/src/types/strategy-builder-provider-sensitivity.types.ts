import type { StrategyBuilderBacktestRequest, StrategyBuilderBacktestSummary, StrategyBuilderDataSource, StrategyBuilderValidation } from "./strategy-builder.types";
import type { StrategyBuilderProviderDayClose, StrategyBuilderProviderEquityPoint } from "./strategy-builder-research-surfaces.types";

export interface StrategyBuilderProviderSensitivityRequest {
  backtest: StrategyBuilderBacktestRequest;
  /** How far two sources' closes may differ before the day counts as disputed. Server default 10. */
  priceToleranceBasisPoints?: number;
  /** Sources to compare; omitted compares every stored source. */
  sources?: string[];
}

export type StrategyBuilderProviderRunStatus = "Ran" | "IncompleteCoverage" | "Failed";

/** The backtest as run on one source's bars alone. */
export interface StrategyBuilderProviderRun {
  source: string;
  status: StrategyBuilderProviderRunStatus;
  /** Bars the source holds for each instrument in the window. */
  coverage: StrategyBuilderDataSource[];
  /** Instruments it holds no bars for; a source with any is not run. */
  missingSymbols: string[];
  summary?: StrategyBuilderBacktestSummary | null;
  ruleContribution?: number | null;
  entries?: number | null;
  closedTrades?: number | null;
  error?: string | null;
  equity?: StrategyBuilderProviderEquityPoint[] | null;
  equityDays?: number | null;
}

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
  closes?: StrategyBuilderProviderDayClose[] | null;
}

export interface StrategyBuilderEquityGap {
  date: string;
  firstEquity: number;
  secondEquity: number;
  difference: number;
}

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

export interface StrategyBuilderProviderSensitivityResponse {
  /** Found by the unrestricted replay, including on a source-selection refusal. */
  storedSources?: string[] | null;
  datasetIdentity?: string | null;
  validation: StrategyBuilderValidation;
  priceToleranceBasisPoints: number;
  /** The run on every stored bar, whatever its source. */
  asStored?: StrategyBuilderBacktestSummary | null;
  /** One row per source; absent when the study could not run. */
  runs?: StrategyBuilderProviderRun[] | null;
  comparisons?: StrategyBuilderProviderComparison[] | null;
  warnings?: string[] | null;
  error?: string | null;
}
