/**
 * Holdings scenario (`POST /api/portfolio/scenario`). Mirrors `HoldingsScenarioDtos` in
 * `Meridian.Contracts.Workstation`. Changes are signed amounts in the book's currency; a loss is
 * negative. Everything is hypothetical: nothing is stored and no order is created.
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
