/**
 * Holdings scenario (`POST /api/portfolio/scenario`). Mirrors `HoldingsScenarioDtos` in
 * `Meridian.Contracts.Workstation`. Changes are signed amounts in the book's currency; a loss is
 * negative. Everything is hypothetical and no order is created. Evaluating stores nothing.
 */

export interface HoldingsScenarioRequest {
  priceChangePercent: number;
  symbolMoves: { symbol: string; priceChangePercent: number }[];
  volatilityChangePoints: number;
  rateChangeBasisPoints: number;
  daysLater: number;
  optionRatePercent: number;
  optionDividendYieldPercent: number;
  lossLimitPercent: number | null;
  /** Positive buys, negative sells. */
  trades: { symbol: string; quantity: number }[];
}

export interface HoldingsScenarioMeasure {
  change: number;
  ofPortfolio: number | null;
  priceEffect: number;
  volatilityEffect: number;
  rateEffect: number;
  timeEffect: number;
  interaction: number;
  straightLineChange: number;
}

export interface HoldingsScenarioHolding {
  symbol: string;
  quantity: number;
  marketValue: number | null;
  kind: "share" | "option" | null;
  underlying: string | null;
  underlyingPrice: number | null;
  priceChangePercent: number | null;
  impliedVolatility: number | null;
  scenarioVolatility: number | null;
  expires: string | null;
  change: number | null;
  proposedQuantity: number | null;
  proposedChange: number | null;
  excluded: string | null;
}

export interface HoldingsScenarioBreach {
  status: "reached" | "already-reached" | "not-reached";
  priceChangePercent: number | null;
}

export interface HoldingsScenarioLossLimit {
  lossPercent: number;
  lossAmount: number;
  searchedFromPercent: number;
  searchedToPercent: number;
  falling: HoldingsScenarioBreach;
  rising: HoldingsScenarioBreach;
  proposedFalling: HoldingsScenarioBreach | null;
  proposedRising: HoldingsScenarioBreach | null;
}

export interface HoldingsScenarioGrid {
  priceChangePercents: number[];
  volatilityChangePoints: number[];
  /** Indexed by price change, then volatility change. */
  cells: { change: number; proposedChange: number | null }[][];
}

export interface HoldingsScenario {
  status: "evaluated" | "partial" | "unavailable";
  summary: string;
  modelVersion: string;
  asOf: string;
  currency: string | null;
  portfolioValue: number | null;
  assumptions: HoldingsScenarioRequest;
  pricesFrom: string | null;
  pricesTo: string | null;
  coveredGrossShare: number | null;
  current: HoldingsScenarioMeasure | null;
  proposed: HoldingsScenarioMeasure | null;
  proposalUnavailable: string | null;
  holdings: HoldingsScenarioHolding[];
  grid: HoldingsScenarioGrid | null;
  lossLimit: HoldingsScenarioLossLimit | null;
  lossLimitUnavailable: string | null;
  checks: string[];
  methodology: string[];
  limitations: string[];
  inputDigest: string | null;
}

/**
 * Kept scenarios (`/api/portfolio/scenario/records`). Mirrors `HoldingsScenarioRecordDtos`. A record
 * is never rewritten, so `result` is what was shown when it was kept.
 */
export type HoldingsScenarioSource = "broker" | "paper";

export interface HoldingsScenarioRecord {
  recordId: string;
  name: string;
  note: string | null;
  keptAt: string;
  keptBy: string;
  source: HoldingsScenarioSource;
  result: HoldingsScenario;
  contentDigest: string;
}

export interface HoldingsScenarioRecordSummary {
  recordId: string;
  name: string;
  note: string | null;
  keptAt: string;
  keptBy: string;
  source: HoldingsScenarioSource;
  assumptions: HoldingsScenarioRequest;
  currency: string | null;
  change: number | null;
  ofPortfolio: number | null;
  leftOut: number;
}

export interface HoldingsScenarioRecordList {
  records: HoldingsScenarioRecordSummary[];
  unreadable: number;
  notShown: number;
}

/** The four parts add up to `total`. */
export interface HoldingsScenarioDifference {
  total: number;
  fromHoldings: number;
  fromMarket: number;
  fromBoth: number;
  fromCoverage: number;
}

export interface HoldingsScenarioSinceRow {
  symbol: string;
  status: "held" | "opened" | "closed" | "coverage";
  quantityThen: number;
  quantityNow: number;
  changeThen: number | null;
  changeNow: number | null;
  difference: HoldingsScenarioDifference | null;
  reason: string | null;
}

export interface HoldingsScenarioSince {
  recordId: string;
  name: string;
  keptAt: string;
  asOf: string;
  summary: string;
  modelVersion: string;
  keptModelVersion: string;
  reproduced: boolean;
  reproductionNote: string | null;
  currencyThen: string | null;
  currency: string | null;
  assumptions: HoldingsScenarioRequest;
  then: HoldingsScenarioMeasure | null;
  now: HoldingsScenarioMeasure | null;
  difference: HoldingsScenarioDifference | null;
  lossPercent: number | null;
  fallThen: HoldingsScenarioBreach | null;
  fallNow: HoldingsScenarioBreach | null;
  rows: HoldingsScenarioSinceRow[];
  checks: string[];
  methodology: string[];
}
