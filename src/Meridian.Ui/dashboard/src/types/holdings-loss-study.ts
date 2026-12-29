/**
 * Holdings loss study (`POST /api/portfolio/loss-study`). Mirrors `HoldingsLossStudyDtos` in
 * `Meridian.Contracts.Workstation`. Losses are positive amounts in the book's currency. The study
 * reads; it stores nothing and creates no order.
 */

export type HoldingsLossPriceBasis = "adjusted" | "as-traded" | "as-stored";

export interface HoldingsLossTrade {
  symbol: string;
  /** Positive buys, negative sells. */
  quantity: number;
}

export interface HoldingsLossStudyRequest {
  sessions: number;
  confidence: number;
  priceBasis: HoldingsLossPriceBasis;
  barSource: string | null;
  trades: HoldingsLossTrade[];
}

export interface HoldingsLossMeasure {
  valueAtRisk: number;
  expectedShortfall: number;
  expectedShortfallOfPortfolio: number | null;
  worstLoss: number;
  worstDate: string;
  annualVolatility: number;
}

export interface HoldingsLossHolding {
  symbol: string;
  quantity: number;
  marketValue: number | null;
  valuedAt: "mark" | "stored-close" | null;
  valuedOn: string | null;
  source: string | null;
  /** Declared basis, such as `SplitAdjusted`; `Unknown` when the source declared none. */
  priceBasis: string | null;
  storedSources: string[];
  excluded: string | null;
  shortfallContribution: number | null;
  volatilityContribution: number | null;
  proposedMarketValue: number | null;
  proposedShortfallContribution: number | null;
}

export interface HoldingsLossDay {
  date: string;
  change: number;
  proposedChange: number | null;
  moves: { symbol: string; change: number; return: number }[];
  otherChange: number;
}

export interface HoldingsLossSourceComparison {
  sources: { source: string; priceBases: string[]; measure: HoldingsLossMeasure }[];
  symbols: string[];
  leftOut: string[];
  sessions: number;
  widestDate: string | null;
  widestDifference: number | null;
  widestSymbol: string | null;
  widestReturns: number[];
  unavailable: string | null;
}

export interface HoldingsLossStudy {
  distribution?: HoldingsLossDistribution | null;
  status: "studied" | "partial" | "unavailable";
  summary: string;
  asOf: string;
  currency: string | null;
  portfolioValue: number | null;
  requestedSessions: number;
  confidence: number;
  priceBasis: HoldingsLossPriceBasis;
  coveredGrossShare: number | null;
  from: string | null;
  to: string | null;
  sessions: number;
  skippedSessions: number;
  tailSessions: number;
  reading: "measured" | "small-sample" | null;
  current: HoldingsLossMeasure | null;
  proposed: HoldingsLossMeasure | null;
  proposalUnavailable: string | null;
  holdings: HoldingsLossHolding[];
  worstDays: HoldingsLossDay[];
  series: { date: string; change: number; proposedChange: number | null }[];
  sourceComparison: HoldingsLossSourceComparison | null;
  checks: string[];
  limitations: string[];
  inputDigest: string | null;
}

export interface HoldingsLossStatistic {
  value: number | null;
  unavailable: string | null;
}

export interface HoldingsLossShape {
  meanLoss: HoldingsLossStatistic;
  standardDeviation: HoldingsLossStatistic;
  skewness: HoldingsLossStatistic;
  excessKurtosis: HoldingsLossStatistic;
}

export interface HoldingsLossDistribution {
  method: string;
  convention: string;
  sessions: number;
  from: string;
  to: string;
  currency: string | null;
  coveredGrossShare: number | null;
  skippedSessions: number;
  current: HoldingsLossShape;
  proposed: HoldingsLossShape | null;
  change: HoldingsLossShape | null;
  comparisonUnavailable: string | null;
}
