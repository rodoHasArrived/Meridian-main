/**
 * Choices side by side (`POST /api/portfolio/scenario/choices`). Mirrors `HoldingsChoicesDtos` in
 * `Meridian.Contracts.Workstation`. Lists follow the order of the conditions; null means a choice
 * could not be measured, never that it changes nothing.
 */
export interface HoldingsCondition {
  name: string;
  priceChangePercent: number;
  volatilityChangePoints: number;
  rateChangeBasisPoints: number;
  daysLater: number;
  symbolMoves: { symbol: string; priceChangePercent: number }[];
}

export interface HoldingsChoice {
  name: string;
  /** Positive buys, negative sells. */
  trades: { symbol: string; quantity: number }[];
}

export interface HoldingsChoicesRequest {
  conditions: HoldingsCondition[];
  choices: HoldingsChoice[];
  optionRatePercent: number;
  optionDividendYieldPercent: number;
  /** A kept scenario to start from; null starts from today's holdings. */
  recordId: string | null;
}

export interface HoldingsChoiceResult {
  name: string;
  trades: HoldingsChoice["trades"];
  cashChange: number | null;
  cashAfter: number | null;
  changes: number[] | null;
  ofPortfolio: number[] | null;
  worstCondition: number | null;
  unavailable: string | null;
}

export interface HoldingsChoices {
  status: "evaluated" | "partial" | "unavailable";
  summary: string;
  modelVersion: string;
  startedFrom: string;
  recordId: string | null;
  currency: string | null;
  portfolioValue: number | null;
  cash: number | null;
  pricesFrom: string | null;
  pricesTo: string | null;
  coveredGrossShare: number | null;
  assumptions: HoldingsChoicesRequest;
  doingNothing: HoldingsChoiceResult | null;
  choices: HoldingsChoiceResult[];
  leftOut: { symbol: string; reason: string }[];
  checks: string[];
  methodology: string[];
  limitations: string[];
  inputDigest: string | null;
}
