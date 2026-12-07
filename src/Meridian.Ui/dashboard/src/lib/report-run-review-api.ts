import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { governedReportingRunPath } from "@/lib/reporting-governance-routes";

export interface ReportReviewChange { key: string; previous: string | null; current: string | null; }
export interface ReportReviewLine {
  gridId: string; rowKey: string; column: string; state: string;
  previous: string | null; current: string | null; delta: string | null; percent: string | null;
  evidenceIds: string[];
  isMeasure?: boolean;
  materialityOutcome?: "NotAssessed" | "WithinTolerance" | "MaterialException";
}
export interface ReportRunReview {
  reviewId: string; runId: string; version: number; snapshotHash: string;
  periodId: string; currency: string | null; accountingBasis: string | null;
  baselineRunId: string | null; baselineVersion: number | null;
  parameters: ReportReviewChange[]; sourceChanges: ReportReviewChange[]; lines: ReportReviewLine[];
  materialityOutcome: "NotAssessed" | "WithinTolerance" | "MaterialException";
  materialChangeCount: number | null; unavailableReasons: string[];
  materialityPolicy?: { policyId: string; version: string; currency: string;
    metrics: { gridId: string; column: string; absoluteVariance: string | null; relativeVariancePercent: string | null }[] } | null;
}

/** Rejects a response that is not complete review evidence for the requested run. */
function requireReviewEvidence(result: ReportRunReview | null | undefined, runId: string): ReportRunReview {
  if (!result || result.runId !== runId || !/^[a-f0-9]{64}$/.test(result.reviewId)
      || !Number.isSafeInteger(result.version) || result.version <= 0
      || typeof result.snapshotHash !== "string"
      || !Array.isArray(result.parameters) || !Array.isArray(result.sourceChanges)
      || !Array.isArray(result.lines) || !Array.isArray(result.unavailableReasons)
      || !["NotAssessed", "WithinTolerance", "MaterialException"].includes(result.materialityOutcome)
      || !(result.materialChangeCount === null || Number.isSafeInteger(result.materialChangeCount))) {
    throw new Error("The server returned invalid report review evidence.");
  }
  return result;
}

/** The comparison as it stands now; approving binds to this exact review identity. */
export async function getReportRunReview(runId: string, options: ApiRequestOptions = {}): Promise<ReportRunReview> {
  const result = await apiGetJson<ReportRunReview>(`${governedReportingRunPath(runId)}/review`,
    { ...options, allowDevelopmentFallback: false });
  return requireReviewEvidence(result, runId);
}

/**
 * The comparison exactly as an approver saw it, read back from retained, hash-verified evidence.
 * The server refuses evidence that does not belong to the run or fails verification.
 */
export async function getRetainedReportRunReview(runId: string, reviewId: string, options: ApiRequestOptions = {}): Promise<ReportRunReview> {
  const result = await apiGetJson<ReportRunReview>(`${governedReportingRunPath(runId)}/review/${encodeURIComponent(reviewId)}`,
    { ...options, allowDevelopmentFallback: false });
  const review = requireReviewEvidence(result, runId);
  if (review.reviewId !== reviewId) throw new Error("The server returned review evidence for a different review identity.");
  return review;
}

/** Materiality outcome codes from the approval receipt, in operator wording. */
export function describeApprovedMateriality(outcome: string): string {
  return outcome === "WithinTolerance" ? "within tolerance"
    : outcome === "MaterialException" ? "material exception"
    : outcome === "NotAssessed" ? "materiality not assessed" : outcome;
}
