import { apiGetJson, apiPostJson, apiPutJson, type ApiRequestOptions } from "@/lib/api";
import { queryString } from "@/lib/endpoint-query-string";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

/** journal-file-profile.v1: column names, explicit conventions and an account map. Never code. */
export interface JournalFileImportProfile {
  profileId: string;
  revision: number;
  sourceNamespace: string;
  journalIdColumn: string;
  accountingDateColumn: string;
  accountColumn: string;
  amountConvention: "DebitCreditColumns" | "SignedAmountDebitPositive" | "SignedAmountCreditPositive";
  dateFormats: string[];
  accountMappings: { externalAccount: string; accountPath: string }[];
  debitColumn?: string | null;
  creditColumn?: string | null;
  amountColumn?: string | null;
  currencyColumn?: string | null;
  fixedCurrency?: string | null;
  journalMemoColumn?: string | null;
  lineMemoColumn?: string | null;
  delimiter?: string;
  decimalStyle?: "PointDecimal" | "CommaDecimal";
  schemaVersionColumn?: string | null;
  requiredSchemaVersion?: string | null;
  displayName?: string | null;
}

export type JournalFileDisposition = "New" | "Duplicate" | "Correction" | "Invalid";

export interface JournalFileImportIssue {
  code: string;
  message: string;
  rowNumber?: number | null;
  externalJournalId?: string | null;
  column?: string | null;
}

export interface JournalFileImportJournal {
  externalJournalId: string;
  sourceIdentity: string;
  disposition: JournalFileDisposition;
  accountingDate?: string | null;
  currency?: string | null;
  totalDebits: number | null;
  totalCredits: number | null;
  contentSha256: string;
  proposedJournalEntryId: string;
  issues: JournalFileImportIssue[];
  retainedJournalEntryId?: string | null;
  retainedStatus?: string | null;
}

export interface JournalFileImportCurrencyTotal {
  currency: string;
  journalCount: number;
  sourceDebits: number;
  sourceCredits: number;
  newDebits: number;
  duplicateDebits: number;
  correctionDebits: number;
  invalidDebits: number;
}

export interface JournalFileImportPreview {
  previewFingerprint: string;
  fileSha256: string;
  profileFingerprint: string;
  profileId: string;
  profileRevision: number;
  sourceNamespace: string;
  schemaCompatible: boolean;
  dataRowCount: number;
  journals: JournalFileImportJournal[];
  fileIssues: JournalFileImportIssue[];
  currencyTotals: JournalFileImportCurrencyTotal[];
  unmappedAccounts: string[];
  notCarriedColumns: string[];
  rejectedRowsCsv: string;
  unresolvedCurrencyJournalCount?: number;
  /** True when this exact profile revision is saved on the server. */
  profileRetained?: boolean;
  /** How the file was read, such as which worksheet. */
  sourceNotes?: string[];
  possibleDuplicates?: JournalFileImportPossibleDuplicate[];
}

/** A journal marked New that is identical to one already imported from a differently named ledger. */
export interface JournalFileImportPossibleDuplicate {
  externalJournalId: string;
  retainedJournalEntryId: string;
  retainedSourceNamespace: string;
}

export interface JournalFileImportProfileRecord {
  profile: JournalFileImportProfile;
  profileFingerprint: string;
  savedBy: string;
  savedAtUtc: string;
}

export interface JournalFileImportProfileList {
  profiles: JournalFileImportProfileRecord[];
  unreadable: number;
}

/** A file's columns and first rows. The server reads the file for this and keeps nothing. */
export interface LedgerFileLayout {
  format: "DelimitedText" | "Workbook";
  delimiter: string | null;
  columns: string[];
  sampleRows: string[][];
  notes: string[];
  problem?: string | null;
  suggestions?: LedgerColumnSuggestion[];
}

/** Columns whose headings match a known name for a field. The operator confirms each one. */
export interface LedgerColumnSuggestion {
  field: string;
  columns: string[];
}

export interface JournalFileImportReceiptRecord {
  receiptId: string;
  state: "Started" | "Completed" | "Interrupted";
  fileName: string;
  fileSha256: string;
  profile: JournalFileImportProfile;
  actor: string;
  startedAtUtc: string;
  finishedAtUtc?: string | null;
  plannedJournals: string[];
  createdDrafts: { externalJournalId: string; journalEntryId: string; version: number }[];
  skippedDuplicates: string[];
  unappliedCorrections: string[];
  rejectedJournals: string[];
  notSelected: string[];
  currencyTotals: JournalFileImportCurrencyTotal[];
}

export interface JournalFileImportReceiptList {
  receipts: JournalFileImportReceiptRecord[];
  truncated: boolean;
  unreadable: number;
}

export interface JournalFileImportPreviewRequest {
  fundProfileId: string;
  ledgerBookId: string;
  entityId: string;
  accountingBasis: "Primary" | "Gaap" | "Cash" | "Tax" | "Statutory";
  profile: JournalFileImportProfile;
  fileName: string;
  contentBase64: string;
  actor: string;
}

export interface JournalFileImportReceipt {
  receiptId: string;
  previewFingerprint: string;
  createdDrafts: { externalJournalId: string; journalEntryId: string; version: number }[];
  skippedDuplicates: string[];
  unappliedCorrections: string[];
  rejectedJournals: string[];
  notSelected: string[];
  /** False when the drafts exist but the receipt could not be kept. */
  retained?: boolean;
}

const base = "/api/ledger/journal-file-import";

export function getGeneralLedgerImportProfile(sourceNamespace: string, options: ApiRequestOptions = {}) {
  return apiGetJson<JournalFileImportProfile>(
    `${base}/profiles/general-ledger-v1?${new URLSearchParams({ sourceNamespace })}`, { ...options, allowDevelopmentFallback: false });
}

export function previewJournalFileImport(request: JournalFileImportPreviewRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<JournalFileImportPreview>(`${base}/preview`, request, options);
}

export async function acceptJournalFileImport(request: JournalFileImportPreviewRequest, expectedPreviewFingerprint: string,
  options: ApiRequestOptions = {}) {
  const receipt = await apiPostJson<JournalFileImportReceipt>(`${base}/accept`,
    { preview: request, expectedPreviewFingerprint }, options);
  if (receipt.previewFingerprint !== expectedPreviewFingerprint)
    throw new Error("The import receipt does not match the reviewed preview. Inspect the journal workbench before retrying.");
  return receipt;
}

const live = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });

export function listJournalImportProfiles(fundProfileId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<JournalFileImportProfileList>(`${UI_API_ROUTES.LedgerJournalFileImportProfiles}${queryString({ fundProfileId })}`, live(options));
}

/** Saves the next revision. The server refuses it when someone else saved one after `expectedRevision`. */
export function saveJournalImportProfile(fundProfileId: string, profile: JournalFileImportProfile, expectedRevision: number, actor: string,
  options: ApiRequestOptions = {}) {
  return apiPutJson<JournalFileImportProfileRecord>(
    UI_API_ROUTES.LedgerJournalFileImportProfile.replace("{profileId}", encodeURIComponent(profile.profileId)),
    { fundProfileId, profile, expectedRevision, actor }, live(options));
}

export function inspectJournalFile(contentBase64: string, delimiter: string | null = null, options: ApiRequestOptions = {}) {
  return apiPostJson<LedgerFileLayout>(UI_API_ROUTES.LedgerJournalFileImportInspect, { contentBase64, delimiter }, live(options));
}

export function listJournalImportReceipts(fundProfileId: string, ledgerBookId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<JournalFileImportReceiptList>(
    `${UI_API_ROUTES.LedgerJournalFileImportReceipts}${queryString({ fundProfileId, ledgerBookId })}`, live(options));
}
