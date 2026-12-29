// Client for the meridian.trial-balance v1 file exchange (/api/accounting-system/trial-balance-files)
// and the reconciliation it feeds. Accepting a file retains external evidence; nothing here posts,
// adjusts or restates a journal. Reads never fall back to development fixtures.
import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { queryString } from "@/lib/endpoint-query-string";
import type { LedgerFileLayout } from "@/lib/journal-file-import-api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { AccountingSystemReconciliationSummary, ExternalGlMappingProfile } from "@/types";

export const TRIAL_BALANCE_FILE_PROVIDER_ID = "trial-balance-file";

export type TrialBalanceBalanceScope = "CumulativeBalances" | "PeriodActivity";
export type TrialBalanceSignConvention = "DebitCreditColumns" | "SignedBalanceDebitPositive" | "SignedBalanceCreditPositive";
export type TrialBalanceClassification = "New" | "Unchanged" | "Revision";

export interface TrialBalanceFileRequest {
  fileName: string;
  content: string;
  /** An Excel workbook's bytes, sent instead of `content`. */
  workbookBase64?: string;
  fundProfileId: string;
  ledgerBookId: string;
  periodStart: string;
  periodEnd: string;
  balanceScope: TrialBalanceBalanceScope;
  signConvention: TrialBalanceSignConvention;
  fiscalYearStart: string | null;
  retainedEarningsAccountCode: string | null;
  columnMap: Record<string, string>;
  sourceSystem: string | null;
}

export interface TrialBalanceFileIssue {
  code: string;
  severity: "Error" | "Warning";
  message: string;
  rowNumber?: number | null;
  field?: string | null;
}

export interface TrialBalanceFileRow {
  rowNumber: number;
  externalAccountId: string;
  accountCode: string;
  accountName: string;
  accountType: string;
  currency: string;
  debit: number;
  credit: number;
  sourceRecordId?: string | null;
}

export interface TrialBalanceFileCurrencyTotal {
  currency: string;
  rowCount: number;
  debit: number;
  credit: number;
  difference: number;
  balanced: boolean;
}

export interface TrialBalanceFilePreview {
  fundProfileId: string;
  ledgerBookId: string | null;
  periodStart: string;
  periodEnd: string;
  balanceScope: TrialBalanceBalanceScope;
  signConvention: TrialBalanceSignConvention;
  contentSha256: string;
  previewToken: string;
  canAccept: boolean;
  classification: TrialBalanceClassification;
  sourceRowCount: number;
  rejectedRowCount: number;
  rows: TrialBalanceFileRow[];
  currencyTotals: TrialBalanceFileCurrencyTotal[];
  issues: TrialBalanceFileIssue[];
}

export interface TrialBalanceFileReceipt {
  receiptId: string;
  importId: string;
  fundProfileId: string;
  ledgerBookId: string | null;
  periodStart: string;
  periodEnd: string;
  balanceScope: TrialBalanceBalanceScope;
  signConvention: TrialBalanceSignConvention;
  fileName: string;
  sourceSystem: string | null;
  contentSha256: string;
  actor: string;
  acceptedAtUtc: string;
  classification: TrialBalanceClassification;
  supersedesContentSha256: string | null;
  rows: TrialBalanceFileRow[];
  currencyTotals: TrialBalanceFileCurrencyTotal[];
  warnings: TrialBalanceFileIssue[];
  /** The reading choices below are absent on receipts retained before the server kept them. */
  fiscalYearStart?: string | null;
  retainedEarningsAccountCode?: string | null;
  columnMap?: Record<string, string> | null;
}

export interface TrialBalanceFileAcceptResult {
  receipt: TrialBalanceFileReceipt;
  alreadyAccepted: boolean;
}

export interface TrialBalanceFileExportRequest {
  fundProfileId: string;
  ledgerBookId: string;
  periodStart: string;
  periodEnd: string;
  balanceScope: TrialBalanceBalanceScope;
  fiscalYearStart: string | null;
  retainedEarningsAccountCode: string | null;
  includeParquet?: boolean;
}

export interface TrialBalanceFileExport {
  currency: string;
  fileName: string;
  content: string;
  contentSha256: string;
  rowCount: number;
  currencyTotals: TrialBalanceFileCurrencyTotal[];
  limitations: string[];
  /** The same rows as Parquet, when the request asked for it. */
  parquet?: { fileName: string; contentBase64: string; contentSha256: string } | null;
}

export interface TrialBalanceScope {
  fundProfileId: string;
  ledgerBookId: string;
}

const live = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });
const scoped = (scope: TrialBalanceScope) => ({ fundProfileId: scope.fundProfileId, ledgerBookId: scope.ledgerBookId });

/** Reads a file's column names on the server and suggests what they hold. Nothing is kept. */
export function inspectTrialBalanceFile(contentBase64: string, delimiter: string | null = null, options: ApiRequestOptions = {}) {
  return apiPostJson<LedgerFileLayout>(UI_API_ROUTES.AccountingSystemTrialBalanceFileInspect, { contentBase64, delimiter }, live(options));
}

export function previewTrialBalanceFile(request: TrialBalanceFileRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<TrialBalanceFilePreview>(UI_API_ROUTES.AccountingSystemTrialBalanceFilePreview, request, live(options));
}

/** Accepts exactly the previewed file and reading; the server refuses anything else as stale. */
export function acceptTrialBalanceFile(file: TrialBalanceFileRequest, previewToken: string, options: ApiRequestOptions = {}) {
  return apiPostJson<TrialBalanceFileAcceptResult>(
    UI_API_ROUTES.AccountingSystemTrialBalanceFileAccept,
    // The server records the signed-in operator; this value is only used when a host has no session.
    { file, previewToken, actor: "workstation-operator" },
    live(options)
  );
}

export function listTrialBalanceFileReceipts(scope: TrialBalanceScope, options: ApiRequestOptions = {}) {
  return apiGetJson<TrialBalanceFileReceipt[]>(
    `${UI_API_ROUTES.AccountingSystemTrialBalanceFileReceipts}${queryString(scoped(scope))}`, live(options));
}

export function exportMeridianTrialBalance(request: TrialBalanceFileExportRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<TrialBalanceFileExport>(UI_API_ROUTES.AccountingSystemTrialBalanceFileExport, request, live(options));
}

/** Compares the scope's current accepted file with posted Meridian balances. Recomputed on every read. */
export function reconcileTrialBalanceFile(scope: TrialBalanceScope, options: ApiRequestOptions = {}) {
  return apiGetJson<AccountingSystemReconciliationSummary>(
    `${UI_API_ROUTES.AccountingSystemReconciliationLatest}${queryString({ providerId: TRIAL_BALANCE_FILE_PROVIDER_ID, ...scoped(scope) })}`,
    live(options));
}

export function listTrialBalanceMappings(scope: TrialBalanceScope, options: ApiRequestOptions = {}) {
  return apiGetJson<ExternalGlMappingProfile[]>(
    `${UI_API_ROUTES.AccountingSystemMappingProfiles}${queryString({ providerId: TRIAL_BALANCE_FILE_PROVIDER_ID, ...scoped(scope) })}`,
    live(options));
}

/** Certifies account pairings for one ledger book. The server keeps them as a draft without valid review evidence. */
export function certifyTrialBalanceMapping(
  scope: TrialBalanceScope,
  profile: ExternalGlMappingProfile,
  evidenceLinks: string[],
  options: ApiRequestOptions = {}
) {
  return apiPostJson<ExternalGlMappingProfile>(UI_API_ROUTES.AccountingSystemMappingProfiles, {
    profile, actor: "workstation-operator", providerId: TRIAL_BALANCE_FILE_PROVIDER_ID, ...scoped(scope), evidenceLinks
  }, live(options));
}
