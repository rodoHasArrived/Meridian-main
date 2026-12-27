/**
 * Client functions for the per-run statement reconciliation routes.
 *
 * Thin wrappers over the shared workstation API client so errors, aborts, and
 * no-host fixture semantics stay aligned with the rest of the dashboard.
 */

import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import {
  bankStatementReportEndpoint,
  reconciliationStatementRunBreaksEndpoint,
  reconciliationStatementRunManualMatchEndpoint,
  reconciliationStatementRunReconcileEndpoint,
  reconciliationStatementRunValidationEndpoint
} from "@/lib/workstation-endpoints";
import type {
  StatementRunBreak,
  StatementManualMatchWorkspace,
  StatementRunReconcileAcknowledgement,
  StatementRunReconcileRequest,
  StatementRunValidation
} from "@/types/statement-run-detail.types";

export function getStatementRunValidation(
  runId: string,
  options: ApiRequestOptions = {}
): Promise<StatementRunValidation> {
  return apiGetJson<StatementRunValidation>(reconciliationStatementRunValidationEndpoint(runId), options);
}

export function getStatementRunBreaks(
  runId: string,
  options: ApiRequestOptions = {}
): Promise<StatementRunBreak[]> {
  return apiGetJson<StatementRunBreak[]>(reconciliationStatementRunBreaksEndpoint(runId), options);
}

export function reconcileStatementRun(
  runId: string,
  request: StatementRunReconcileRequest = {},
  options: ApiRequestOptions = {}
): Promise<StatementRunReconcileAcknowledgement> {
  return apiPostJson<StatementRunReconcileAcknowledgement>(
    reconciliationStatementRunReconcileEndpoint(runId),
    request,
    { ...options, allowDevelopmentFallback: false }
  );
}

interface BankReport {
  workflowId: string;
  statementRunId: string;
  recoveryAction?: string | null;
  status: string;
}

export async function resumeBankComparison(workflowId: string, selectedRunId: string): Promise<BankReport> {
  const options = { allowDevelopmentFallback: false };
  const verify = (report: BankReport) => {
    if (report?.workflowId !== workflowId || !report.statementRunId?.trim()) {
      throw new Error("The server returned a different statement workflow. Refresh the statement list.");
    }
    return report;
  };
  const latest = verify(await apiGetJson<BankReport>(bankStatementReportEndpoint(workflowId), options));
  // Selecting a historical run must never advance a different comparison.
  if (latest.statementRunId !== selectedRunId) return latest;
  return verify(await apiPostJson<BankReport>(bankStatementReportEndpoint(workflowId, true), {}, options));
}

export function getStatementManualMatch(runId: string, signal: AbortSignal) {
  return apiGetJson<StatementManualMatchWorkspace>(reconciliationStatementRunManualMatchEndpoint(runId),
    { signal, allowDevelopmentFallback: false });
}

export function recordStatementManualMatch(runId: string, selection: { breakId: string; version: number }[], reason: string) {
  return apiPostJson<StatementManualMatchWorkspace>(reconciliationStatementRunManualMatchEndpoint(runId),
    { selection, reason }, { allowDevelopmentFallback: false });
}
