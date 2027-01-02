import type { ResearchHistoricalResult, StrategyBuilderBacktestEvidence, StrategyBuilderEvidenceRecord } from "@/types";

export function biasFindings(items: StrategyBuilderBacktestEvidence["biasWarnings"]) {
  return (items ?? []).map(item => item.severity + " · " + item.title + " · " + item.detail);
}

export function resultFindings(value?: ResearchHistoricalResult | StrategyBuilderEvidenceRecord) {
  if (!value) return [];
  return [...new Set([
    ...value.warnings, ...value.backtest?.dataQualityWarnings ?? [],
    ...biasFindings(value.backtest?.biasWarnings),
    ...("resultId" in value ? [
      ...value.dataset.findings, ...value.differences ?? [], ...value.dataQuality?.warnings ?? []
    ] : [])
  ])];
}
