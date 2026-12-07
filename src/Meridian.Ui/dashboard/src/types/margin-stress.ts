// Hypothetical margin stress runs. Mirrors Meridian.Contracts.Workstation.MarginStressDtos.

export interface MarginStressSymbolShock {
  symbol: string;
  priceChangePercent: number;
}

export interface MarginStressScenario {
  name: string;
  equityPriceChangePercent: number;
  symbolShocks?: MarginStressSymbolShock[] | null;
  longMaintenanceRatePercent?: number | null;
  shortMaintenanceRatePercent?: number | null;
  baseFinancingRatePercent?: number | null;
  stressedFinancingRatePercent?: number | null;
  horizonDays: number;
  dayCountBasis: 360 | 365;
}

export interface MarginStressAccountSelector {
  providerId: string;
  accountId: string;
}

export interface MarginStressRunRequest {
  scenarios: MarginStressScenario[];
  accounts?: MarginStressAccountSelector[] | null;
  retain: boolean;
  note?: string | null;
}

export interface MarginStressBaselinePosition {
  symbol: string;
  quantity: number;
  marketValue: number | null;
  currency: string | null;
  treatment: string;
}

export interface MarginStressBaseline {
  providerId: string;
  accountId: string;
  currency: string;
  asOf: string;
  evidencePath: string;
  marginRegime: string;
  reportedEquity: number;
  reportedCash: number;
  providerMarginLoan: number | null;
  providerMaintenanceMargin: number | null;
  providerExcessLiquidity: number | null;
  positions: MarginStressBaselinePosition[];
  fingerprint: string;
}

export interface MarginStressPositionResult {
  symbol: string;
  treatment: string;
  baselineMarketValue: number | null;
  priceChangePercent: number | null;
  stressedMarketValue: number | null;
  valueChange: number | null;
  stressedModeledMaintenance: number | null;
}

export interface MarginStressAccountResult {
  providerId: string;
  accountId: string;
  currency: string;
  coverage: "Complete" | "Partial" | "NoPositions" | string;
  baselineEquity: number;
  stressedEquity: number;
  equityChange: number;
  equityChangePercent: number | null;
  baselineGrossLeverage: number | null;
  stressedGrossLeverage: number | null;
  baselineModeledMaintenance: number | null;
  stressedModeledMaintenance: number | null;
  baselineModeledHeadroom: number | null;
  stressedModeledHeadroom: number | null;
  modeledBreach: boolean | null;
  marginLoan: number | null;
  horizonFinancingCostAtBaseRate: number | null;
  horizonFinancingCostAtStressedRate: number | null;
  incrementalFinancingCost: number | null;
  stressedHeadroomAfterFinancing: number | null;
  reverseStressStatus: string;
  uniformPriceChangeToZeroHeadroomPercent: number | null;
  maximumFinancingRatePercentBeforeZeroHeadroom: number | null;
  notModeledMarketValue: number;
  notModeledPositionCount: number;
  positions: MarginStressPositionResult[];
  warnings: string[];
}

export interface MarginStressCurrencyTotal {
  currency: string;
  accountCount: number;
  completeCoverageAccountCount: number;
  baselineEquity: number;
  stressedEquity: number;
  equityChange: number;
  modeledBreachCount: number;
  headroomUnavailableCount: number;
}

export interface MarginStressScenarioResult {
  scenario: MarginStressScenario;
  accounts: MarginStressAccountResult[];
  currencyTotals: MarginStressCurrencyTotal[];
}

export interface MarginStressRun {
  runId: string;
  executedAtUtc: string;
  executedBy: string | null;
  modelId: string;
  modelVersion: string;
  retained: boolean;
  note: string | null;
  baselines: MarginStressBaseline[];
  scenarios: MarginStressScenarioResult[];
  methodology: string[];
  limitations: string[];
  authorityNote: string;
}

export interface MarginStressRunSummary {
  runId: string;
  executedAtUtc: string;
  executedBy: string | null;
  modelVersion: string;
  note: string | null;
  scenarioNames: string[];
  accountCount: number;
  modeledBreachCount: number;
}

export interface MarginStressBaselineDrift {
  providerId: string;
  accountId: string;
  status: "Unchanged" | "Changed" | "NotAvailable" | string;
  retainedFingerprint: string;
  currentFingerprint: string | null;
  retainedAsOf: string;
  currentAsOf: string | null;
}

export interface MarginStressRunVerification {
  runId: string;
  retainedModelVersion: string;
  currentModelVersion: string;
  reproductionStatus: "Reproduced" | "NotReproduced" | "ModelVersionChanged" | "RetainedBaselineAltered" | string;
  differences: string[];
  baselineDrift: MarginStressBaselineDrift[];
}
