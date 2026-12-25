// The promotion review's cross-engine reproduction badge: whether the run's behaviour was
// reproduced in another engine. Evidence only; nothing here gates an approval.
import type { PromotionEvaluationResult } from "@/types";

export interface CrossEngineReproductionBadge {
  label: string;
  tone: "success" | "warning" | "outline";
  statement: string;
  /** Up to `MAX_LISTED_DIFFERENCES` differences, as the reconciler named them. */
  differences: string[];
  /** Differences the record holds beyond those listed. */
  moreDifferences: number;
  recordedAt: string | null;
}

export const MAX_LISTED_DIFFERENCES = 5;

/** Null until a run has been evaluated. A server that predates the badge reads as not checked. */
export function describeCrossEngineReproduction(evaluation: PromotionEvaluationResult | null | undefined): CrossEngineReproductionBadge | null {
  if (!evaluation) return null;
  const reading = evaluation.crossEngineReproduction;
  if (!reading || reading.status === "NotChecked") {
    return {
      label: "Not checked",
      tone: "outline",
      statement: reading?.statement ?? "Not checked: no cross-engine reconciliation is retained for this run.",
      differences: [],
      moreDifferences: 0,
      recordedAt: null
    };
  }

  const engine = reading.engine ?? "another engine";
  const retained = reading.differences ?? [];
  const differences = retained.slice(0, MAX_LISTED_DIFFERENCES).map((difference) =>
    `${difference.category}: ${difference.subject}`
    + (difference.left != null || difference.right != null ? ` (${difference.left ?? "none"} against ${difference.right ?? "none"})` : "")
    + (difference.attributedTo ? `, explained by ${difference.attributedTo}` : ""));
  return {
    label: reading.status === "Reproduces" ? `Reproduces in ${engine}` : `Differs from ${engine}`,
    tone: reading.status === "Reproduces" ? "success" : "warning",
    statement: reading.statement,
    differences,
    moreDifferences: Math.max(0, (reading.differenceCount ?? retained.length) - differences.length),
    recordedAt: reading.recordedAt ?? null
  };
}
