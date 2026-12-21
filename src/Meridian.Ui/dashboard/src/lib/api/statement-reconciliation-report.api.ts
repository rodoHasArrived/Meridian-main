import { apiGetJson } from "@/lib/api/http-client";
import { ApiResponseFormatError } from "@/lib/api-errors";
import { isOpaqueIdentifier } from "@/lib/identifiers";
import { fromISO } from "@/lib/local-date";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { StatementImportCommitResult, StatementReconciliationAccountingScope } from "@/types/statement-import.types";

const statuses = ["InputRetained", "Importing", "AwaitingReconciliation", "RenderingReconciliationReport", "Completed", "Failed"] as const;

interface RetainedArtifact {
  artifactId: string;
  artifactKind: string;
  fileName: string;
  byteLength: number;
  contentHashSha256: string;
  retainedAtUtc: string;
}

/** Read-only subset of StatementReconciliationReportWorkflowDto. Download and resume routes confer no authority. */
export interface StatementReport {
  workflowId: string;
  status: typeof statuses[number];
  version: number;
  tenantId: string;
  companyId: string;
  sourceInstitution: string;
  externalAccountId: string;
  fundAccountId: string;
  periodStart: string;
  periodEnd: string;
  statementRunId?: string | null;
  accountingScope?: StatementReconciliationAccountingScope | null;
  operationsWorkflowId?: string | null;
  breakCount: number;
  caseCount: number;
  updatedAtUtc: string;
  completedAtUtc?: string | null;
  recoveryAction?: string | null;
  statusRoute: string;
  artifactGeneration: number;
  retainedArtifacts: RetainedArtifact[];
  artifactHistory: { generation: number; manifestContentHashSha256: string; archivedAtUtc: string }[];
}

// Mirror the host's IsSafeWorkflowId, including its legacy prefix. Never fetch a URL from a receipt.
export function statementReportPath(workflowId: string | null | undefined) {
  if (typeof workflowId !== "string" || !/^statement-(?:reconciliation-)?report-[a-fA-F\d]{32}$/.test(workflowId)) return null;
  return UI_API_ROUTES.ReconciliationStatementReconciliationReportById.replace("{workflowId}", encodeURIComponent(workflowId));
}

const text = (value: unknown): value is string => typeof value === "string" && value.length > 0 && value === value.trim();
const guid = (value: unknown) => text(value) && isOpaqueIdentifier(value) && value !== "00000000-0000-0000-0000-000000000000";
const count = (value: number) => Number.isSafeInteger(value) && value >= 0;
const instant = (value: unknown) => text(value) && /T.+(?:Z|[+-]\d\d:\d\d)$/.test(value) && Number.isFinite(Date.parse(value));
const digest = (value: string) => text(value) && /^[a-f\d]{64}$/i.test(value);

function validScope(scope: StatementReconciliationAccountingScope | null | undefined) {
  return scope != null && text(scope.fundProfileId) && guid(scope.ledgerBookId) && guid(scope.accountingPeriodId) && Boolean(fromISO(scope.asOfDate));
}

export function receiptReportId(receipt: StatementImportCommitResult) {
  const id = receipt.statementReconciliationReportWorkflowId;
  const path = statementReportPath(id);
  if (!path || (receipt.statementReconciliationReportStatusRoute != null && receipt.statementReconciliationReportStatusRoute !== path)
    || receipt.status === "Quarantined" || !text(receipt.runId) || !guid(receipt.operationsWorkflowId) || !validScope(receipt.accountingScope)) return null;
  return id;
}

function validArtifacts(report: StatementReport) {
  const { artifactGeneration: generation, artifactHistory: history, retainedArtifacts: current } = report;
  if (!count(generation) || !Array.isArray(current) || !Array.isArray(history)
    || !history.every(item => count(item?.generation) && item.generation > 0 && item.generation <= history.length
      && digest(item.manifestContentHashSha256) && instant(item.archivedAtUtc))
    || new Set(history.map(item => item.generation)).size !== history.length) return false;
  // A fresh GET can project a reopen before the latest generation has been archived.
  if (report.status !== "Completed") {
    const justReopened = report.status === "AwaitingReconciliation" && history.length === generation - 1;
    return current.length === 0 && report.completedAtUtc == null && (history.length === generation || justReopened);
  }
  return instant(report.completedAtUtc) && history.length === generation - 1 && report.breakCount === 0 && report.caseCount === 0
    && current.some(item => item?.artifactKind === "StatementReconciliationReport")
    && current.every(item => text(item?.artifactId) && text(item.artifactKind) && text(item.fileName) && !/[\\/]/.test(item.fileName)
      && count(item.byteLength) && item.byteLength > 0 && digest(item.contentHashSha256) && instant(item.retainedAtUtc))
    && new Set(current.map(item => item.artifactId)).size === current.length;
}

export async function getStatementReport(workflowId: string, signal: AbortSignal): Promise<StatementReport> {
  const path = statementReportPath(workflowId);
  if (!path) throw new ApiResponseFormatError("", "Invalid workflow identifier");
  const report = await apiGetJson<StatementReport>(path, { signal, allowDevelopmentFallback: false, requireCompleteResponse: true });
  if (report?.workflowId !== workflowId || report.statusRoute !== path || !statuses.includes(report.status)
    || !text(report.tenantId) || !text(report.companyId) || !guid(report.fundAccountId)
    || !text(report.externalAccountId) || !text(report.sourceInstitution)
    || !fromISO(report.periodStart) || !fromISO(report.periodEnd) || report.periodStart > report.periodEnd
    || !count(report.version) || report.version < 1 || !instant(report.updatedAtUtc)
    || !count(report.breakCount) || !count(report.caseCount) || !validArtifacts(report)
    || (report.recoveryAction != null && typeof report.recoveryAction !== "string")
    || (report.statementRunId != null && !text(report.statementRunId))
    || (report.operationsWorkflowId != null && !guid(report.operationsWorkflowId))
    || (report.accountingScope != null && !validScope(report.accountingScope))
    || (["Completed", "AwaitingReconciliation", "RenderingReconciliationReport"].includes(report.status) && !report.statementRunId)) {
    throw new ApiResponseFormatError(path, "Incomplete or inconsistent statement report");
  }
  return report;
}
