import type { MarginStressAccountResult, MarginStressRun, MarginStressRunComparison, MarginStressRunSummary } from "@/types";

// These API-edge fixtures are independently written model expectations, not frontend calculations.
// 150,000 of assets, 50,000 constant debt: -20% gives equity 70,000 and 25% maintenance 30,000.
export const referenceAccount: MarginStressAccountResult = {
  providerId: "synthetic", accountId: "U1", currency: "USD", coverage: "Complete",
  baselineEquity: 100000, stressedEquity: 70000, equityChange: -30000, equityChangePercent: -30,
  baselineGrossLeverage: 1.5, stressedGrossLeverage: 1.714286,
  baselineModeledMaintenance: 37500, stressedModeledMaintenance: 30000,
  baselineModeledHeadroom: 62500, stressedModeledHeadroom: 40000, modeledBreach: false,
  marginLoan: 50000, horizonFinancingCostAtBaseRate: 2500, horizonFinancingCostAtStressedRate: 2500,
  incrementalFinancingCost: 0, stressedHeadroomAfterFinancing: 37500,
  reverseStressStatus: "BreachOnUniformFall", uniformPriceChangeToZeroHeadroomPercent: -55.555556,
  maximumFinancingRatePercentBeforeZeroHeadroom: 80, notModeledMarketValue: 0, notModeledPositionCount: 0,
  positions: [{ symbol: "XYZ", treatment: "Linear", baselineMarketValue: 150000, priceChangePercent: -20, stressedMarketValue: 120000, valueChange: -30000, stressedModeledMaintenance: 30000 }],
  warnings: []
};
export const reference: MarginStressRun = {
  runId: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", executedAtUtc: "2026-12-20T12:00:00Z", executedBy: "synthetic analyst",
  modelId: "meridian-linear-account-stress", modelVersion: "3", retained: true, note: "Frozen December evidence",
  baselines: [{ providerId: "synthetic", accountId: "U1", currency: "USD", asOf: "2026-12-19T21:00:00Z", evidencePath: "synthetic/old.json", marginRegime: "RegulationT", reportedEquity: 100000, reportedCash: -50000, providerMarginLoan: 50000, providerMaintenanceMargin: null, providerExcessLiquidity: null, positions: [{ symbol: "XYZ", quantity: 1000, marketValue: 150000, currency: "USD", treatment: "Linear" }], fingerprint: "synthetic-frozen-baseline" }],
  scenarios: [{
    scenario: { name: "Reference decline", equityPriceChangePercent: -20, symbolShocks: [{ symbol: "XYZ", priceChangePercent: -20 }], longMaintenanceRatePercent: 25, shortMaintenanceRatePercent: 150, baseFinancingRatePercent: 5, stressedFinancingRatePercent: 5, horizonDays: 365, dayCountBasis: 365 },
    accounts: [referenceAccount],
    currencyTotals: [{ currency: "USD", accountCount: 1, completeCoverageAccountCount: 1, baselineEquity: 100000, stressedEquity: 70000, equityChange: -30000, modeledBreachCount: 0, headroomUnavailableCount: 0 }]
  }], methodology: ["Linear positions and constant financing principal."], limitations: ["Options are not modeled."], authorityNote: "Synthetic hypothetical analysis; no transaction authority."
};
// -30% gives equity 55,000, maintenance 26,250 and headroom 28,750. Interest at 7.5% is 3,750.
export const candidate: MarginStressRun = {
  ...reference, runId: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", sourceRunId: reference.runId, note: "Revised decline",
  scenarios: [{
    scenario: { ...reference.scenarios[0].scenario, name: "Stronger decline", equityPriceChangePercent: -30, symbolShocks: [{ symbol: "XYZ", priceChangePercent: -30 }], stressedFinancingRatePercent: 7.5 },
    accounts: [{ ...referenceAccount, stressedEquity: 55000, equityChange: -45000, equityChangePercent: -45, stressedGrossLeverage: 1.909091, stressedModeledMaintenance: 26250, stressedModeledHeadroom: 28750, horizonFinancingCostAtStressedRate: 3750, incrementalFinancingCost: 1250, stressedHeadroomAfterFinancing: 25000, positions: [{ ...referenceAccount.positions[0], priceChangePercent: -30, stressedMarketValue: 105000, valueChange: -45000, stressedModeledMaintenance: 26250 }] }],
    currencyTotals: [{ ...reference.scenarios[0].currencyTotals[0], stressedEquity: 55000, equityChange: -45000 }]
  }]
};
export const comparison: MarginStressRunComparison = {
  referenceRunId: reference.runId, candidateRunId: candidate.runId, status: "Comparable", reasons: [],
  referenceScenario: reference.scenarios[0].scenario, candidateScenario: candidate.scenarios[0].scenario,
  accounts: [{ reference: referenceAccount, candidate: candidate.scenarios[0].accounts[0], stressedEquityChange: -15000, stressedHeadroomChange: -11250, headroomAfterFinancingChange: -12500, stressedFinancingCostChange: 1250 }],
  currencyTotals: [{ reference: reference.scenarios[0].currencyTotals[0], candidate: candidate.scenarios[0].currencyTotals[0], stressedEquityChange: -15000 }], authorityNote: reference.authorityNote
};
export const summary = (run: MarginStressRun): MarginStressRunSummary => ({
  runId: run.runId, executedAtUtc: run.executedAtUtc, executedBy: run.executedBy, modelVersion: run.modelVersion,
  note: run.note, scenarioNames: run.scenarios.map(({ scenario }) => scenario.name), accountCount: run.baselines.length,
  modeledBreachCount: 0, sourceRunId: run.sourceRunId
});
