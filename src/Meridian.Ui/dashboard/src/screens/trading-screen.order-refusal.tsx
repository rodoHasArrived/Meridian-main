import { RiskChecksEvidence } from "@/screens/execution-journey.risk-checks.view";
import { refusalView, type RiskChecksView } from "@/screens/execution-journey.risk-checks";
import { isApiError } from "@/lib/api-errors";
import type { OrderRiskDecision } from "@/types";

/**
 * The rule-by-rule refusal a submission returned, from its result or from the error a refused
 * submission raises. Null when the refusal did not come from the risk checks or cannot be read; the
 * ticket's plain reason still stands.
 */
export function readRiskRefusal(source: unknown): RiskChecksView | null {
  let decision: OrderRiskDecision | null | undefined;
  try {
    decision = isApiError(source)
      ? (source.responseBody ? JSON.parse(source.responseBody) as { riskDecision?: OrderRiskDecision } | null : null)?.riskDecision
      : (source as { riskDecision?: OrderRiskDecision } | null)?.riskDecision;
  } catch {
    return null;
  }
  if (!decision || typeof decision.decision !== "string" || !Array.isArray(decision.violations) || decision.violations.length === 0) return null;
  const evaluations = Array.isArray(decision.evaluations) ? decision.evaluations : [];
  return refusalView(decision.decision, decision.violations.map((violation) => ({
    ...violation,
    measure: evaluations.find((rule) => rule.ruleName === violation.ruleName && rule.observedValue === violation.observedValue
      && rule.limitValue === violation.limitValue)?.measure
  })));
}

/** Shown under the ticket's reason: which rules refused the order, what they measured and against what. */
export function OrderRefusalDetail({ refusal }: { refusal: RiskChecksView | null }) {
  return refusal ? <RiskChecksEvidence checks={refusal} orderId="this order" /> : null;
}
