import type { PromotionEvaluationResult } from "@/types";

export const PROMOTION_CHECKS = [
  "DK1_TRUST_PACKET_REVIEWED", "RUN_LINEAGE_REVIEWED", "PORTFOLIO_LEDGER_CONTINUITY_REVIEWED", "RISK_CONTROLS_REVIEWED"
];
export const PROMOTION_EVIDENCE = "evidence://evidence-vault/ev-0123456789abcdef01234567";

/** An eligible backtest evaluated by the current server, with nothing left to disclose or resolve. */
export function eligiblePromotionEvaluation(overrides: Partial<PromotionEvaluationResult> = {}): PromotionEvaluationResult {
  return {
    runId: "run-2",
    strategyId: "strat-2",
    strategyName: "Index Momentum",
    sourceMode: "backtest",
    targetMode: "paper",
    isEligible: true,
    sharpeRatio: 1.25,
    maxDrawdownPercent: -0.04,
    totalReturn: 0.08,
    reason: "Promotion gates passed.",
    found: true,
    ready: true,
    blockingReasons: [],
    disclosures: [],
    checklistItems: PROMOTION_CHECKS,
    citableEvidenceReferences: [PROMOTION_EVIDENCE],
    approvalBlockers: [],
    ...overrides
  };
}
