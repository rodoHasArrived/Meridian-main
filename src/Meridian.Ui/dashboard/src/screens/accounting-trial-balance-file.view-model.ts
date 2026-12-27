// Decisions behind Accounting → Trial balance file: what a file still needs before it can be read,
// how a comparison is presented, and how account pairings are edited. No balance is calculated here
// except the debit-minus-credit presentation of amounts the server already returned.
import { isApiError } from "@/lib/api-errors";
import type {
  TrialBalanceBalanceScope,
  TrialBalanceClassification,
  TrialBalanceFileReceipt,
  TrialBalanceFileRequest,
  TrialBalanceFileRow,
  TrialBalanceScope,
  TrialBalanceSignConvention
} from "@/lib/api/trial-balance-file.api";
import { subtractExactDecimals } from "@/lib/exact-financial-value";
import { readFileBase64 } from "@/lib/file-base64";
import { formatCurrencyAmount, pluralizeCount } from "@/lib/format";
import type { AccountingSystemReconciliationRow, AccountingSystemReconciliationSummary, ExternalGlMappingProfile } from "@/types";

export const MAX_TRIAL_BALANCE_BYTES = 5 * 1024 * 1024;

export const BALANCE_SCOPE_LABELS: Record<TrialBalanceBalanceScope, string> = {
  CumulativeBalances: "Balances at the period end",
  PeriodActivity: "Activity during the period only"
};

export const SIGN_CONVENTION_LABELS: Record<TrialBalanceSignConvention, string> = {
  DebitCreditColumns: "Separate debit and credit columns",
  SignedBalanceDebitPositive: "One balance column, debits positive",
  SignedBalanceCreditPositive: "One balance column, credits positive"
};

// ---------------------------------------------------------------------------------------------
// The file and how to read it

export interface TrialBalanceForm {
  periodStart: string;
  periodEnd: string;
  balanceScope: TrialBalanceBalanceScope | "";
  signConvention: TrialBalanceSignConvention;
  fiscalYearStart: string;
  retainedEarningsAccountCode: string;
  sourceSystem: string;
  columns: Record<string, string>;
}

export const EMPTY_TRIAL_BALANCE_FORM: TrialBalanceForm = {
  periodStart: "", periodEnd: "", balanceScope: "", signConvention: "DebitCreditColumns",
  fiscalYearStart: "", retainedEarningsAccountCode: "", sourceSystem: "", columns: {}
};

export interface TrialBalanceField {
  field: string;
  label: string;
  required: boolean;
}

export function trialBalanceFields(sign: TrialBalanceSignConvention): TrialBalanceField[] {
  const amounts = sign === "DebitCreditColumns"
    ? [{ field: "debit", label: "Debit", required: true }, { field: "credit", label: "Credit", required: true }]
    : [{ field: "balance", label: "Balance", required: true }];
  return [
    { field: "account_code", label: "Account code", required: true },
    { field: "account_name", label: "Account name", required: true },
    { field: "account_type", label: "Account type", required: true },
    { field: "currency", label: "Currency", required: true },
    ...amounts,
    { field: "as_of_date", label: "As-of date", required: true },
    { field: "external_account_id", label: "External account id", required: false },
    { field: "source_record_id", label: "Source record id", required: false }
  ];
}

const sameText = (left: string, right: string) => left.trim().toLowerCase() === right.trim().toLowerCase();

/** The source column a field reads: the stated one, or a header that already has the contract's own name. */
export function resolvedColumn(field: string, columns: Record<string, string>, headers: readonly string[]): string {
  const stated = columns[field]?.trim();
  return stated || headers.find((header) => sameText(header, field)) || "";
}

/** Only fields of the chosen convention are sent, so a leftover choice cannot bind an unused column. */
export function columnMapFor(form: TrialBalanceForm): Record<string, string> {
  return Object.fromEntries(trialBalanceFields(form.signConvention)
    .map(({ field }) => [field, form.columns[field]?.trim() ?? ""] as const)
    .filter(([, source]) => source));
}

/** The first thing the file still needs before the server can read it, or null when it is ready to preview. */
export function previewBlocker(form: TrialBalanceForm, headers: readonly string[] | null): string | null {
  if (headers === null) return "Choose a trial-balance file.";
  if (!form.periodStart || !form.periodEnd) return "Enter the period start and end.";
  if (!form.balanceScope) return "State what the balances measure.";
  if (form.balanceScope === "CumulativeBalances" && !form.fiscalYearStart) return "Enter the fiscal-year start.";
  const missing = trialBalanceFields(form.signConvention)
    .filter(({ field, required }) => required && !resolvedColumn(field, form.columns, headers));
  return missing.length > 0 ? `Match a source column to: ${missing.map(({ label }) => label.toLowerCase()).join(", ")}.` : null;
}

export function exportBlocker(form: TrialBalanceForm): string | null {
  if (!form.periodStart || !form.periodEnd) return "Enter the period start and end.";
  if (!form.balanceScope) return "State what the balances measure.";
  return form.balanceScope === "CumulativeBalances" && !form.fiscalYearStart ? "Enter the fiscal-year start." : null;
}

/** Fiscal-year facts belong to cumulative balances only; the server refuses them for period activity. */
export function fiscalYearInputs(form: TrialBalanceForm) {
  const cumulative = form.balanceScope === "CumulativeBalances";
  return {
    fiscalYearStart: cumulative ? form.fiscalYearStart || null : null,
    retainedEarningsAccountCode: cumulative ? form.retainedEarningsAccountCode.trim() || null : null
  };
}

export function buildTrialBalanceRequest(
  form: TrialBalanceForm, scope: TrialBalanceScope, file: { name: string; content: string; workbookBase64?: string }
): TrialBalanceFileRequest {
  return {
    fileName: file.name, content: file.content, ...(file.workbookBase64 ? { workbookBase64: file.workbookBase64 } : {}), fundProfileId: scope.fundProfileId, ledgerBookId: scope.ledgerBookId,
    periodStart: form.periodStart, periodEnd: form.periodEnd, balanceScope: form.balanceScope || "PeriodActivity",
    signConvention: form.signConvention, ...fiscalYearInputs(form), columnMap: columnMapFor(form),
    sourceSystem: form.sourceSystem.trim() || null
  };
}

/** The usual fiscal year is at most twelve months. A longer one is allowed, but is worth a second look. */
export function fiscalYearWarning(form: TrialBalanceForm): string | null {
  if (form.balanceScope !== "CumulativeBalances" || !form.fiscalYearStart || !form.periodEnd) return null;
  const [year, ...rest] = form.fiscalYearStart.split("-");
  const nextYear = [String(Number(year) + 1).padStart(4, "0"), ...rest].join("-");
  return form.periodEnd >= nextYear
    ? "The fiscal-year start is a year or more before the period end. Check it: revenue and expenses before that date count as retained earnings."
    : null;
}

/** Next month's file is usually read the same way, so start from the last accepted reading. Dates of the period are not reused. */
export function formFromReceipt(receipt: TrialBalanceFileReceipt | undefined): TrialBalanceForm {
  if (!receipt) return EMPTY_TRIAL_BALANCE_FORM;
  return {
    ...EMPTY_TRIAL_BALANCE_FORM,
    balanceScope: receipt.balanceScope,
    signConvention: receipt.signConvention,
    fiscalYearStart: receipt.fiscalYearStart ?? "",
    retainedEarningsAccountCode: receipt.retainedEarningsAccountCode ?? "",
    sourceSystem: receipt.sourceSystem ?? "",
    columns: { ...(receipt.columnMap ?? {}) }
  };
}

/**
 * Reads the file as text, or an Excel workbook as bytes for the server, or explains why it cannot be.
 * A wrong encoding would silently change account names.
 */
export async function readTrialBalanceFile(file: File): Promise<{ content: string; workbookBase64?: string } | { error: string }> {
  if (file.size > MAX_TRIAL_BALANCE_BYTES) return { error: "The file is larger than the 5 MiB limit." };
  if (/\.xls$/i.test(file.name)) return { error: "This is an older Excel file. Save it as .xlsx or CSV, then choose it again." };
  if (/\.xlsx$/i.test(file.name)) return { content: "", workbookBase64: await readFileBase64(file) };
  const content = await file.text();
  if (!content.trim()) return { error: "The file is empty." };
  if (content.includes("\uFFFD")) return { error: "The file is not UTF-8 text. Save it as CSV UTF-8, then choose it again." };
  return { content };
}

export const CLASSIFICATION_TEXT: Record<TrialBalanceClassification, { title: string; detail: string }> = {
  New: { title: "New trial balance", detail: "No file has been accepted for this book and period end." },
  Unchanged: { title: "Already accepted", detail: "This file, read this way, is already the one being compared. There is nothing to accept." },
  Revision: { title: "Replaces an accepted file", detail: "A different file was accepted for this period end. Accepting this one replaces it in the comparison; the earlier receipt and its rows are kept." }
};

// ---------------------------------------------------------------------------------------------
// Comparison

export interface ComparisonRowView {
  id: string;
  code: string;
  name: string;
  result: { label: string; severity: "ready" | "action" };
  external: string;
  meridian: string;
  difference: string;
  detail: string;
  agrees: boolean;
  source: AccountingSystemReconciliationRow;
}

const RESULT_LABELS: Record<string, string> = {
  Matched: "Agrees", Variance: "Different", MissingExternal: "Not in the file", MissingMeridian: "Not in Meridian"
};

const net = (debit: string | number | null | undefined, credit: string | number | null | undefined) =>
  subtractExactDecimals(debit == null ? null : String(debit), credit == null ? null : String(credit));

/** Debit minus credit, so a credit balance is negative. */
export function buildComparisonRow(row: AccountingSystemReconciliationRow, index: number): ComparisonRowView {
  const external = net(row.externalDebitExact ?? row.externalDebit, row.externalCreditExact ?? row.externalCredit);
  const meridian = net(row.meridianDebitExact ?? row.meridianDebit, row.meridianCreditExact ?? row.meridianCredit);
  const externalCurrency = row.externalCurrency ?? row.currency;
  const meridianCurrency = row.meridianCurrency ?? row.currency;
  const comparable = !row.externalCurrency || !row.meridianCurrency || sameText(row.externalCurrency, row.meridianCurrency);
  const money = (value: string | null, currency: string) => formatCurrencyAmount(value, currency, { showCode: true });
  const agrees = row.status === "Matched";
  return {
    id: `${index}:${row.rowId}`,
    code: row.accountCode,
    name: row.accountName,
    result: { label: comparable ? RESULT_LABELS[row.status] ?? row.status : "Different currency", severity: agrees ? "ready" : "action" },
    external: row.status === "MissingExternal" ? "Not in the file" : money(external, externalCurrency),
    meridian: row.status === "MissingMeridian" ? "Not in Meridian" : money(meridian, meridianCurrency),
    difference: comparable ? money(row.varianceExact ?? String(row.variance), row.currency) : "Not comparable",
    detail: row.detail,
    agrees,
    source: row
  };
}

export function buildComparisonView(reconciliation: AccountingSystemReconciliationSummary) {
  const rows = reconciliation.rows.map(buildComparisonRow);
  const differences = rows.filter((row) => !row.agrees);
  const nothingPosted = rows.length > 0 && rows.every((row) => row.source.status === "MissingMeridian");
  return {
    rows,
    differences,
    agrees: rows.length > 0 && differences.length === 0,
    summary: `${pluralizeCount(reconciliation.matchedCount, "account")} ${reconciliation.matchedCount === 1 ? "agrees" : "agree"}, ${pluralizeCount(differences.length, "account")} ${differences.length === 1 ? "does" : "do"} not.`,
    pairing: reconciliation.appliedMappingProfileId
      ? `${pluralizeCount(reconciliation.mappedAccountCount ?? 0, "account")} paired by the certified pairings; the rest by account code.`
      : "Accounts are paired by account code only. No certified pairing applies to this file.",
    nothingPosted
  };
}

// ---------------------------------------------------------------------------------------------
// Account pairings: external account id → Meridian ledger account

export type AccountPairs = Record<string, string>;

/** The profile the server applies: certified before draft, then the most recently saved. */
export function currentMapping(profiles: readonly ExternalGlMappingProfile[]): ExternalGlMappingProfile | null {
  return [...profiles].sort((left, right) =>
    Number(right.certificationState === "Certified") - Number(left.certificationState === "Certified")
    || Date.parse(right.updatedAtUtc) - Date.parse(left.updatedAtUtc))[0] ?? null;
}

export function pairsFromMapping(profile: ExternalGlMappingProfile | null): AccountPairs {
  return Object.fromEntries(Object.entries(profile?.accountMappings ?? {}).map(([meridian, external]) => [external, meridian]));
}

export function pairsEqual(left: AccountPairs, right: AccountPairs): boolean {
  const keys = Object.keys(left);
  return keys.length === Object.keys(right).length && keys.every((key) => left[key] === right[key]);
}

export function buildPairingView(
  fileRows: readonly TrialBalanceFileRow[],
  reconciliation: AccountingSystemReconciliationSummary | null,
  saved: AccountPairs,
  pairs: AccountPairs
) {
  const externalOnly = new Set(reconciliation?.rows.filter((row) => row.status === "MissingMeridian").map((row) => row.accountCode.toLowerCase()) ?? []);
  const meridianOnly = reconciliation?.rows.filter((row) => row.status === "MissingExternal").map((row) => row.accountCode) ?? [];
  const taken = new Set(Object.values(pairs).map((account) => account.toLowerCase()));
  const candidates = [...new Set([...meridianOnly, ...Object.values(saved)])]
    .filter((account) => !taken.has(account.toLowerCase()))
    .sort((left, right) => left.localeCompare(right));
  const byId = new Map(fileRows.map((row) => [row.externalAccountId, row]));
  return {
    paired: Object.entries(pairs).map(([externalId, meridian]) => ({ externalId, meridian, row: byId.get(externalId) ?? null }))
      .sort((left, right) => left.meridian.localeCompare(right.meridian)),
    unpaired: fileRows.filter((row) => !(row.externalAccountId in pairs)
      && (reconciliation === null || row.externalAccountId in saved || externalOnly.has(row.accountCode.toLowerCase()))),
    candidates
  };
}

/** Pairs only identical names, and only where one account on each side has that name. The operator still certifies them. */
export function suggestPairs(unpaired: readonly TrialBalanceFileRow[], candidates: readonly string[]): AccountPairs {
  const suggestions: AccountPairs = {};
  for (const account of candidates) {
    const matches = unpaired.filter((row) => sameText(row.accountName, account));
    if (matches.length === 1 && candidates.filter((other) => sameText(other, account)).length === 1) {
      suggestions[matches[0]!.externalAccountId] = account;
    }
  }
  return suggestions;
}

export function mappingToCertify(
  scope: TrialBalanceScope, existing: ExternalGlMappingProfile | null, pairs: AccountPairs, reference: string
): { profile: ExternalGlMappingProfile; evidence: string[] } {
  const profileId = existing?.profileId ?? `trial-balance-file-${scope.ledgerBookId}`;
  return {
    profile: {
      profileId,
      providerId: "trial-balance-file",
      displayName: existing?.displayName ?? "Trial balance file accounts",
      updatedAtUtc: new Date().toISOString(),
      dimensionMappings: existing?.dimensionMappings ?? [],
      accountMappings: Object.fromEntries(Object.entries(pairs).map(([external, meridian]) => [meridian, external])),
      certificationState: "Certified"
    },
    // The service certifies only against evidence that names the profile being reviewed.
    evidence: [reference.trim(), `approval:external-gl-mapping:${profileId}`]
  };
}

// ---------------------------------------------------------------------------------------------
// Failures

export type TrialBalanceAction = "books" | "receipts" | "preview" | "accept" | "compare" | "mappings" | "certify" | "export";

const ACTION_TEXT: Record<TrialBalanceAction, string> = {
  books: "load the ledger books", receipts: "load the accepted files", preview: "read the file", accept: "accept the file",
  compare: "compare the file with Meridian", mappings: "load the account pairings", certify: "certify the pairings",
  export: "export Meridian's trial balance"
};

export interface TrialBalanceError {
  title: string;
  detail: string;
  retryable: boolean;
}

export function describeTrialBalanceError(error: unknown, action: TrialBalanceAction): TrialBalanceError {
  const title = `Could not ${ACTION_TEXT[action]}`;
  if (isApiError(error)) {
    if (error.status === 401 || error.status === 403) {
      return {
        title: "Permission required",
        detail: action === "certify"
          ? "Certifying account pairings needs the Admin maintenance permission. Your pairings are still on this page; ask an administrator to certify them."
          : action === "books"
            ? "You do not have permission to read ledger books in this company."
            : `You cannot ${ACTION_TEXT[action]}. It needs the Admin maintenance or Manage fund structure permission and access to this book's fund.`,
        retryable: false
      };
    }
    if (error.status === 429) {
      return { title, detail: "Too many changes were sent in a short time. What you entered is still here; wait a minute, then try again.", retryable: false };
    }
    const issues = error.validationIssues.flatMap((issue) => issue.messages).join(" ");
    return { title, detail: issues || error.detail || error.message, retryable: error.status >= 500 };
  }
  // A lost response does not say whether the file was kept. Previewing again shows it as already accepted if it was.
  if (action === "accept") {
    return { title, detail: "Meridian did not respond, so the file may or may not have been accepted. Preview it again to see which.", retryable: false };
  }
  return { title, detail: "Meridian did not respond. What you entered is still on this page; try again.", retryable: true };
}
