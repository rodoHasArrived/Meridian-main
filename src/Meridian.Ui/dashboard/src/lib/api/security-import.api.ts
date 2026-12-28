import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { getJson, postJson } from "./http-client";

const outcomes = ["Create", "Unchanged", "AmendProposal", "Ambiguous", "Invalid", "Refused", "Duplicate"] as const;
export type ImportOutcome = typeof outcomes[number];
export type SecurityImportFile = { fileContent: string; fileExtension: string };
type Row = {
  sourceRowNumber: number;
  primaryIdentifier: string | null;
  disposition: ImportOutcome;
  batchEligible?: boolean;
  matchedSecurityId?: string | null;
  candidateSecurityIds: string[];
  changedFields: string[];
  message?: string | null;
  issues: { severity?: string | number; code: string; message: string; suggestedAction?: string }[];
  pendingRevisionId?: string | null;
};
export type SecurityImportPlan = {
  sourceRowKind: "csvLine" | "jsonItem" | null;
  rows: Row[];
  parseErrors: string[];
  parseRefusals: { sourceRowNumber: number; message: string }[];
  fileError?: string | null;
};

export async function planSecurityImport(file: SecurityImportFile, stageDrafts = false): Promise<SecurityImportPlan> {
  const route = UI_API_ROUTES.SecurityMasterImportPlan + (stageDrafts ? "?stageDrafts=true" : "");
  const result = await postJson<SecurityImportPlan>(route, file);
  return normalizeImportPlan(result);
}

function normalizeImportPlan(result: SecurityImportPlan): SecurityImportPlan {
  const rows = result.rows.map(row => {
    const disposition = typeof row.disposition === "number" ? outcomes[row.disposition] : row.disposition;
    if (!disposition || !outcomes.includes(disposition) || !Number.isInteger(row.sourceRowNumber) || row.sourceRowNumber < 1)
      throw new Error("Incomplete import classification.");
    return { ...row, disposition };
  });
  if (!result.parseRefusals || !result.parseErrors) throw new Error("The import response is incomplete.");
  return { ...result, rows };
}

export type ImportBatchAction = "submit" | "approve" | "publish";
export type ImportReview = {
  batchId: string;
  maker: string;
  fileSha256: string;
  reviewSha256: string;
  unstagedRows: number[];
  accounting: { fundAccountId: string; ledgerBookId: string; fundProfileId: string; periodId: string };
  rows: {
    sourceRowNumber: number;
    revisionId: string;
    workflowId: string;
    state: string;
    actor: string;
    changedAt: string;
    error?: string | null;
    advisories: string[];
    security: {
      securityId: string;
      assetClass: string;
      commonTerms: { displayName?: string; currency?: string };
      assetSpecificTerms: Record<string, unknown>;
      identifiers: { value: string; isPrimary?: boolean }[];
    };
  }[];
};

const batches = UI_API_ROUTES.SecurityMasterImportBatches;
export const isBatchId = (id: string) => /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(id);

function verifiedReview(id: string, review: ImportReview) {
  if (!isBatchId(review.batchId) || review.batchId.toLowerCase() !== id.toLowerCase()
    || !/^[0-9a-f]{64}$/i.test(review.reviewSha256)
    || !/^[0-9a-f]{64}$/i.test(review.fileSha256) || !Array.isArray(review.rows) || review.rows.length > 500
    || !Array.isArray(review.unstagedRows) || !review.accounting?.fundProfileId || !review.maker
    || new Set(review.rows.map(row => row.sourceRowNumber)).size !== review.rows.length
    || review.rows.some(row => !row.revisionId || !row.state || !row.security?.securityId))
    throw new Error("Incomplete import review.");
  return review;
}

export async function stageImportBatch(file: SecurityImportFile, batchId: string, sourceWorkflowId: string, eligibleRows: number[]) {
  const result = await postJson<{ plan: SecurityImportPlan; review: ImportReview }>(batches,
    { ...file, batchId, sourceWorkflowId, eligibleRows });
  return { plan: normalizeImportPlan(result.plan), review: verifiedReview(batchId, result.review) };
}

export async function getImportBatch(id: string) {
  if (!isBatchId(id)) throw new Error("A batch ID is required.");
  return verifiedReview(id, await getJson<ImportReview>(batches + "/" + id,
    { allowDevelopmentFallback: false, requireCompleteResponse: true }));
}

export async function decideImportBatch(review: ImportReview, action: ImportBatchAction, rationale: string, reviewer?: string) {
  if (!isBatchId(review.batchId)) throw new Error("A batch ID is required.");
  const result = await postJson<ImportReview>(batches + "/" + review.batchId + "/" + action, {
    expectedReviewSha256: review.reviewSha256,
    rationale: rationale.trim(),
    reviewer: action === "submit" ? reviewer?.trim() : undefined
  });
  return verifiedReview(review.batchId, result);
}
