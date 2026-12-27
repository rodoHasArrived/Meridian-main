/**
 * Client functions for the audit-chain integrity and full ledger check routes.
 *
 * Thin wrapper over the shared workstation API client so errors, aborts, and
 * no-host fixture semantics stay aligned with the rest of the dashboard.
 */

import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { WORKSTATION_API_ENDPOINTS } from "@/lib/workstation-endpoints";
import type { AccountingAuditIntegrityReportDto, LedgerAuditCheckStatusDto } from "@/types";

/** Verifies every retained accounting and ledger audit chain without appending. */
export function getAuditIntegrityReport(
  options: ApiRequestOptions = {}
): Promise<AccountingAuditIntegrityReportDto> {
  return apiGetJson<AccountingAuditIntegrityReportDto>(WORKSTATION_API_ENDPOINTS.ledgerAuditIntegrity, options);
}

/** The latest full ledger check, and whether the next one is overdue. */
export function getLedgerAuditCheckStatus(options: ApiRequestOptions = {}): Promise<LedgerAuditCheckStatusDto> {
  return apiGetJson<LedgerAuditCheckStatusDto>(WORKSTATION_API_ENDPOINTS.ledgerAuditChecks, options);
}

/** Checks the whole ledger now and retains the result, which decides whether posting is blocked. */
export function runLedgerAuditCheck(options: ApiRequestOptions = {}): Promise<LedgerAuditCheckStatusDto> {
  return apiPostJson<LedgerAuditCheckStatusDto>(WORKSTATION_API_ENDPOINTS.ledgerAuditChecks, undefined, options);
}
