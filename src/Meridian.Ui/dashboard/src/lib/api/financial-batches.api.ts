import { getJson, postFormData, postJson } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { StatementFetchSchedule, StatementImportSourceKind } from "@/types";

export interface BatchSource {
  fundAccountId: string;
  externalAccountId: string;
  sourceInstitution: string;
  sourceKind: StatementImportSourceKind;
  periodStart: string;
  periodEnd: string;
  toleranceProfileId?: string | null;
}

export interface BatchControl {
  currency: string;
  symbol?: string | null;
  opening: string;
  closing: string;
  evidence: string;
  grossIncrease?: string | null;
  grossDecrease?: string | null;
  count?: number | null;
}

interface BatchTotal {
  currency: string;
  symbol?: string | null;
  increase: string;
  decrease: string;
  count: number;
  reportedOpening?: string | null;
  reportedClosing?: string | null;
  residual?: string | null;
  issue?: string | null;
}

export interface BatchRecord {
  externalTransactionId?: string | null;
  tradeDate: string;
  activityType: string;
  symbol: string;
  quantity: string;
  cashAmount: string;
  currency: string;
  description?: string | null;
}

export interface BatchFinding {
  code: string;
  message: string;
  candidateId?: string | null;
  segmentId?: string | null;
  sourceRow?: number | null;
  incoming?: BatchRecord | null;
  prior?: BatchRecord | null;
}

export interface BatchDecision { candidateId: string; decision: string; rationale: string }
export interface BatchRow {
  segmentId: string;
  number: number;
  outcome: string;
  economicId?: string | null;
  revisionId?: string | null;
  priorRevision?: string | null;
  reverses?: string | null;
  record: BatchRecord;
}
export interface BatchRows { total: number; offset: number; rows: BatchRow[] }

export interface FinancialBatch {
  batchId: string;
  isReadOnly?: boolean;
  version: number;
  status: "Created" | "Staged" | "NeedsAttention" | "Complete" | "Publishing" | "Interrupted" | "Accepted" | "Superseded" | "Cancelled";
  subject: Omit<BatchSource, "fundAccountId" | "periodStart" | "periodEnd" | "sourceInstitution"> & {
    institution: string; start: string; end: string;
    scope: { fundProfileId: string; fundAccountId: string; ledgerBookId: string; entityId: string; periodId: string };
  };
  supersedes?: string | null;
  segments: {
    id: string; name: string; start: string; end: string; records: number; pages: number; connectorId: string;
    sourceDigest: string; canonicalDigest: string; mappingRevision: string; mappingProfileId?: string | null;
    stagedAt: string; replacedBy?: string | null; provider?: { scheduleId: string; retrievedAt: string } | null;
  }[];
  history: { version: number; status: string; actor: string; at: string; action: string; evidence?: string | null }[];
  reviews: (BatchDecision & { actor: string; at: string })[];
  assessment?: {
    populationId: string; selectionDigest: string; included: number; duplicates: number; corrections: number; excluded: number;
    findings: BatchFinding[]; totals: BatchTotal[]; controls: BatchControl[];
  } | null;
  receipt?: {
    runId: string; operationsWorkflowId: string; acceptedAt: string; reportingWorkflowId?: string | null;
    closeHandoff?: { fundAccountId: string; entityId: string; workflowVersion: number } | null;
  } | null;
}

export type BatchChange =
  | { action: "Create"; batchId: string; supersedes?: string }
  | { action: "Validate"; controls: BatchControl[]; decisions: BatchDecision[] }
  | { action: "Cancel" | "Publish" }
  | { action: "Schedule"; scheduleId: string; checkpointVersion: number; replace?: string };

export interface BatchUpload {
  file: File; connectorId: string; mappingProfileId: string; selector: string;
  start: string; end: string; replace?: string;
}

function current(batch: FinancialBatch) {
  return { batchId: batch.batchId, version: batch.version };
}

const endpoint = UI_API_ROUTES.ReconciliationFinancialBatches;

export const financialBatchApi = {
  list: (source: BatchSource, signal: AbortSignal) =>
    postJson<FinancialBatch[]>(endpoint, { action: "List", source }, { signal, allowDevelopmentFallback: false }),
  schedules: (signal: AbortSignal) =>
    getJson<StatementFetchSchedule[]>(UI_API_ROUTES.ReconciliationStatementFetchSchedules, { signal, allowDevelopmentFallback: false }),
  rows: (source: BatchSource, batch: FinancialBatch, offset: number, signal: AbortSignal) =>
    postJson<BatchRows>(endpoint, { action: "Rows", source, ...current(batch), offset }, { signal, allowDevelopmentFallback: false }),
  change: (source: BatchSource, batch: FinancialBatch | undefined, command: BatchChange) =>
    postJson<FinancialBatch>(endpoint, { source, ...(batch && command.action !== "Create" ? current(batch) : {}), ...command },
      { allowDevelopmentFallback: false }),
  stage(source: BatchSource, batch: FinancialBatch, upload: BatchUpload) {
    const form = new FormData();
    form.set("file", upload.file);
    form.set("fundAccountId", source.fundAccountId);
    form.set("externalAccountId", source.externalAccountId);
    if (upload.connectorId) form.set("connectorId", upload.connectorId);
    if (upload.mappingProfileId) form.set("mappingProfileId", upload.mappingProfileId);
    if (upload.selector.trim()) form.set("statementSelector", upload.selector.trim());
    form.set("batch", JSON.stringify({ action: "Stage", source, ...current(batch), segmentStart: upload.start,
      segmentEnd: upload.end, replace: upload.replace }));
    return postFormData<FinancialBatch>(UI_API_ROUTES.ReconciliationFinancialSegments, form, { allowDevelopmentFallback: false });
  },
  release: (scheduleId: string, version: number, reason: string) =>
    postJson<NonNullable<StatementFetchSchedule["progress"]>>(UI_API_ROUTES.ReconciliationStatementFetchRelease,
      { scheduleId, version, reason }, { allowDevelopmentFallback: false })
};
