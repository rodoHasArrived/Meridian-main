/**
 * Holdings period replay (`POST /api/portfolio/period-replay`). Mirrors `HoldingsPeriodReplayDtos`
 * in `Meridian.Contracts.Workstation`. Changes are signed amounts in the book's currency; a loss is
 * negative. Everything is hypothetical: no order is created, and replaying stores nothing.
 */
import type { HoldingsLossPriceBasis } from "./holdings-loss-study";
import type { HoldingsScenarioDifference, HoldingsScenarioSinceRow, HoldingsScenarioSource } from "./holdings-scenario";

export interface HoldingsPeriodReplayRequest {
  /** Both dates, or `stretchSessions` in their place. */
  from: string | null;
  to: string | null;
  stretchSessions: number | null;
  searchSessions: number;
  priceBasis: HoldingsLossPriceBasis;
  barSource: string | null;
  volatilityChangePoints: number;
  optionRatePercent: number;
  optionDividendYieldPercent: number;
  standIns: { symbol: string; movesLike: string }[];
  /** Positive buys, negative sells. */
  trades: { symbol: string; quantity: number }[];
}

export interface HoldingsReplayMeasure {
  endChange: number;
  endOfPortfolio: number | null;
  worstChange: number;
  worstOfPortfolio: number | null;
  /** Null when the holdings never fell below today's value. */
  worstDate: string | null;
  /** A positive amount. */
  largestFall: number;
  fallFrom: string | null;
  fallTo: string | null;
  recoveredOn: string | null;
}

export interface HoldingsReplayHolding {
  symbol: string;
  quantity: number;
  marketValue: number | null;
  kind: "share" | "option" | null;
  underlying: string | null;
  standIn: string | null;
  source: string | null;
  priceBasis: string | null;
  storedSources: string[];
  periodReturn: number | null;
  returnAtWorst: number | null;
  change: number | null;
  changeAtWorst: number | null;
  expiresOn: string | null;
  proposedQuantity: number | null;
  proposedChange: number | null;
  sourceMoves: { source: string; priceBasis: string; return: number | null }[];
  excluded: string | null;
  /** `history` when stored closes do not cover the period; a stand-in may include it. */
  leftOut: "pricing" | "history" | null;
}

export interface HoldingsReplayStretch {
  from: string;
  to: string;
  change: number;
  ofPortfolio: number | null;
  proposedChange: number | null;
  mainSymbol: string | null;
  mainChange: number | null;
}

export interface HoldingsReplaySearch {
  stretchSessions: number;
  from: string;
  to: string;
  compared: number;
  worst: HoldingsReplayStretch[];
  worstAfterTrades: HoldingsReplayStretch | null;
}

export interface HoldingsPeriodReplay {
  status: "replayed" | "partial" | "unavailable";
  summary: string;
  modelVersion: string;
  asOf: string;
  currency: string | null;
  portfolioValue: number | null;
  assumptions: HoldingsPeriodReplayRequest;
  from: string | null;
  to: string | null;
  sessions: number;
  skippedSessions: number;
  coveredGrossShare: number | null;
  current: HoldingsReplayMeasure | null;
  proposed: HoldingsReplayMeasure | null;
  proposalUnavailable: string | null;
  path: { date: string; change: number; proposedChange: number | null }[];
  holdings: HoldingsReplayHolding[];
  search: HoldingsReplaySearch | null;
  checks: string[];
  methodology: string[];
  limitations: string[];
  inputDigest: string | null;
}

/**
 * Kept replays (`/api/portfolio/period-replay/records`). Mirrors `HoldingsReplayRecordDtos`. A record is
 * never rewritten, so `result` is what was shown when it was kept.
 */
export interface HoldingsReplayRecord {
  recordId: string;
  name: string;
  note: string | null;
  keptAt: string;
  keptBy: string;
  source: HoldingsScenarioSource;
  result: HoldingsPeriodReplay;
  contentDigest: string;
}

export interface HoldingsReplayRecordSummary {
  recordId: string;
  name: string;
  note: string | null;
  keptAt: string;
  keptBy: string;
  source: HoldingsScenarioSource;
  assumptions: HoldingsPeriodReplayRequest;
  from: string | null;
  to: string | null;
  currency: string | null;
  endChange: number | null;
  worstChange: number | null;
  leftOut: number;
}

export interface HoldingsReplayRecordList {
  records: HoldingsReplayRecordSummary[];
  unreadable: number;
  notShown: number;
}

/** The kept period on the kept holdings and on today's, over the kept closes. */
export interface HoldingsReplaySince {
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
  assumptions: HoldingsPeriodReplayRequest;
  from: string;
  to: string;
  then: HoldingsReplayMeasure | null;
  now: HoldingsReplayMeasure | null;
  difference: HoldingsScenarioDifference | null;
  rows: HoldingsScenarioSinceRow[];
  checks: string[];
  methodology: string[];
}
