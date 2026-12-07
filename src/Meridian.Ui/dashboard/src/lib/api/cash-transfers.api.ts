/**
 * Client function for the cash transfer trace: transfers between a fund's own external accounts,
 * paired from what each institution reported. Read-only.
 */

import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { queryString } from "@/lib/endpoint-query-string";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { CashTransferCaseRequest, CashTransferCaseResult, CashTransferTrace } from "@/types/cash-transfer-trace";

export interface CashTransferTraceQuery {
  /** The date the in-transit position is stated at, yyyy-MM-dd. Defaults to today on the server. */
  asOf?: string;
  /** Most calendar days allowed between the two legs (1 to 30). */
  windowDays?: number;
}

export function cashTransferTraceEndpoint(query: CashTransferTraceQuery = {}): string {
  return `${UI_API_ROUTES.ReconciliationCashTransfers}${queryString({ asOf: query.asOf, windowDays: query.windowDays })}`;
}

export function getCashTransferTrace(query: CashTransferTraceQuery = {}, options: ApiRequestOptions = {}): Promise<CashTransferTrace> {
  return apiGetJson<CashTransferTrace>(cashTransferTraceEndpoint(query), options);
}

/**
 * Adds a reconciliation case for each named transfer that is not complete. Raising a case posts
 * and adjusts nothing; a transfer already raised is reported as such, not raised again.
 */
export function raiseCashTransferCases(request: CashTransferCaseRequest, options: ApiRequestOptions = {}): Promise<CashTransferCaseResult> {
  return apiPostJson<CashTransferCaseResult>(UI_API_ROUTES.ReconciliationCashTransferCases, request, options);
}
