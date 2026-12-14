import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";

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
