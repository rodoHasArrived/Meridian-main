import type {
  EquityCurveSummary, PortfolioSummary, RunAttributionSummary, RunCashFlowSummary,
  RunFillSummary, StrategyRunMode, StrategyRunSummary
} from "@/types";

export interface RunPortfolioDrillInSummary {
  schemaVersion: "v1";
  runId: string;
  asOf: string;
  currency: string;
  currencySource: "cash-flow-projection" | null;
  mode: StrategyRunMode;
  summary: StrategyRunSummary;
  portfolio: PortfolioSummary | null;
  attribution: RunAttributionSummary | null;
  drawdownProfile: EquityCurveSummary | null;
  cashFlow: RunCashFlowSummary | null;
  trades: RunFillSummary | null;
  failedSections: string[];
}
