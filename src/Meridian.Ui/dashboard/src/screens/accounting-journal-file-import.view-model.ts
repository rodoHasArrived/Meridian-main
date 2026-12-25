// Decisions behind Accounting → Import journals from a file: how a file's columns become a saved
// import profile, which accounts still need a Meridian account, and what may be saved. The server
// repeats every check; nothing here interprets an amount.
import type { JournalFileImportPossibleDuplicate, JournalFileImportProfile, JournalFileImportProfileRecord, JournalFileImportReceiptRecord } from "@/lib/journal-file-import-api";

export type AmountConvention = JournalFileImportProfile["amountConvention"];

export const AMOUNT_CONVENTION_LABELS: Record<AmountConvention, string> = {
  DebitCreditColumns: "Separate debit and credit columns",
  SignedAmountDebitPositive: "One amount column, debits positive",
  SignedAmountCreditPositive: "One amount column, credits positive"
};

export const DELIMITER_LABELS: Record<string, string> = { ",": "Comma", ";": "Semicolon", "\t": "Tab", "|": "Pipe" };

type ColumnField = "journalIdColumn" | "accountingDateColumn" | "accountColumn" | "debitColumn" | "creditColumn" | "amountColumn"
  | "currencyColumn" | "journalMemoColumn" | "lineMemoColumn" | "schemaVersionColumn";

export interface JournalProfileForm {
  profileId: string;
  displayName: string;
  sourceNamespace: string;
  amountConvention: AmountConvention | "";
  dateFormats: string;
  delimiter: string;
  decimalStyle: "PointDecimal" | "CommaDecimal";
  fixedCurrency: string;
  requiredSchemaVersion: string;
  columns: Partial<Record<ColumnField, string>>;
  /** External account → Meridian account path. An empty path is an account still to be mapped. */
  accounts: Record<string, string>;
}

export const EMPTY_JOURNAL_PROFILE_FORM: JournalProfileForm = {
  profileId: "", displayName: "", sourceNamespace: "", amountConvention: "", dateFormats: "yyyy-MM-dd", delimiter: ",", decimalStyle: "PointDecimal",
  fixedCurrency: "", requiredSchemaVersion: "", columns: {}, accounts: {}
};

export interface JournalProfileField { field: ColumnField; label: string; required: boolean }

export function journalProfileFields(convention: AmountConvention | ""): JournalProfileField[] {
  const amounts: JournalProfileField[] = convention === "DebitCreditColumns"
    ? [{ field: "debitColumn", label: "Debit", required: true }, { field: "creditColumn", label: "Credit", required: true }]
    : convention ? [{ field: "amountColumn", label: "Amount", required: true }] : [];
  return [
    { field: "journalIdColumn", label: "Journal number", required: true },
    { field: "accountingDateColumn", label: "Accounting date", required: true },
    { field: "accountColumn", label: "Account", required: true },
    ...amounts,
    { field: "currencyColumn", label: "Currency", required: false },
    { field: "journalMemoColumn", label: "Journal memo", required: false },
    { field: "lineMemoColumn", label: "Line memo", required: false },
    { field: "schemaVersionColumn", label: "File format version", required: false }
  ];
}

export function profileToForm(profile: JournalFileImportProfile): JournalProfileForm {
  const columns: JournalProfileForm["columns"] = {};
  for (const { field } of [...journalProfileFields("DebitCreditColumns"), { field: "amountColumn" as const }]) {
    const value = profile[field];
    if (value) columns[field] = value;
  }
  return {
    profileId: profile.profileId, displayName: profile.displayName ?? "", sourceNamespace: profile.sourceNamespace,
    amountConvention: profile.amountConvention, dateFormats: profile.dateFormats.join("; "), delimiter: profile.delimiter ?? ",",
    decimalStyle: profile.decimalStyle ?? "PointDecimal", fixedCurrency: profile.fixedCurrency ?? "",
    requiredSchemaVersion: profile.requiredSchemaVersion ?? "", columns,
    accounts: Object.fromEntries(profile.accountMappings.map(({ externalAccount, accountPath }) => [externalAccount, accountPath]))
  };
}

const text = (value: string | undefined) => value?.trim() || null;

/** The profile to save, or the first thing still missing. Only columns of the chosen convention are sent. */
export function formToProfile(form: JournalProfileForm, revision: number): { profile: JournalFileImportProfile } | { error: string } {
  if (!/^[a-z0-9][a-z0-9._-]{0,63}$/.test(form.profileId.trim())) return { error: "Enter a profile id of lowercase letters, digits, dots or hyphens." };
  if (!/^[a-z0-9][a-z0-9._-]{0,63}$/.test(form.sourceNamespace.trim())) return { error: "Enter a ledger name of lowercase letters, digits, dots or hyphens." };
  if (!form.amountConvention) return { error: "State how the file writes debits and credits." };
  const fields = journalProfileFields(form.amountConvention);
  const missing = fields.filter(({ field, required }) => required && !text(form.columns[field]));
  if (missing.length > 0) return { error: `Match a column to: ${missing.map(({ label }) => label.toLowerCase()).join(", ")}.` };
  if (Boolean(text(form.columns.currencyColumn)) === Boolean(text(form.fixedCurrency)))
    return { error: "Choose a currency column, or enter one currency for the whole file. Not both." };
  // The version box shows only while its column is chosen, so a leftover version is not an error.
  if (text(form.columns.schemaVersionColumn) && !text(form.requiredSchemaVersion)) return { error: "Enter the version the file must state." };
  const dateFormats = form.dateFormats.split(";").map((format) => format.trim()).filter(Boolean);
  if (dateFormats.length === 0) return { error: "Enter the date format, for example yyyy-MM-dd." };
  const column = (field: ColumnField) => fields.some((candidate) => candidate.field === field) ? text(form.columns[field]) : null;
  return {
    profile: {
      profileId: form.profileId.trim(), revision, sourceNamespace: form.sourceNamespace.trim(), displayName: text(form.displayName),
      journalIdColumn: column("journalIdColumn")!, accountingDateColumn: column("accountingDateColumn")!, accountColumn: column("accountColumn")!,
      amountConvention: form.amountConvention, dateFormats, debitColumn: column("debitColumn"), creditColumn: column("creditColumn"),
      amountColumn: column("amountColumn"), currencyColumn: column("currencyColumn"), fixedCurrency: text(form.fixedCurrency)?.toUpperCase() ?? null,
      journalMemoColumn: column("journalMemoColumn"), lineMemoColumn: column("lineMemoColumn"), delimiter: form.delimiter, decimalStyle: form.decimalStyle,
      schemaVersionColumn: column("schemaVersionColumn"), requiredSchemaVersion: text(form.columns.schemaVersionColumn) ? text(form.requiredSchemaVersion) : null,
      accountMappings: Object.entries(form.accounts).filter(([, path]) => path.trim())
        .map(([externalAccount, accountPath]) => ({ externalAccount, accountPath: accountPath.trim() }))
    }
  };
}

/** Adds accounts the last preview could not map, as rows still to be filled in. Existing choices stay. */
export function withUnmappedAccounts(form: JournalProfileForm, unmapped: readonly string[]): JournalProfileForm {
  return { ...form, accounts: { ...Object.fromEntries(unmapped.map((account) => [account, ""])), ...form.accounts } };
}

const isProfile = (value: unknown): value is JournalFileImportProfile =>
  typeof value === "object" && value !== null && typeof (value as JournalFileImportProfile).profileId === "string"
  && typeof (value as JournalFileImportProfile).sourceNamespace === "string" && Array.isArray((value as JournalFileImportProfile).dateFormats)
  && Array.isArray((value as JournalFileImportProfile).accountMappings)
  && (value as JournalFileImportProfile).accountMappings.every((mapping) => typeof mapping?.externalAccount === "string" && typeof mapping?.accountPath === "string");

/** Reads a profile exported from another installation, or kept by an earlier version of this page. */
export function parseProfileText(value: string): JournalFileImportProfile | null {
  try {
    const parsed: unknown = JSON.parse(value);
    return isProfile(parsed) ? parsed : null;
  } catch {
    return null;
  }
}

/** Two profiles can share a display name, so the id and ledger name are always shown. */
export function profileLabel(profile: JournalFileImportProfile): string {
  return `${profile.displayName ? `${profile.displayName}: ` : ""}${profile.profileId} (${profile.sourceNamespace})`;
}

export function describeProfileRecord({ profile, savedBy }: JournalFileImportProfileRecord): string {
  const accounts = profile.accountMappings.length;
  return `Ledger ${profile.sourceNamespace}. Revision ${profile.revision}, ${accounts} ${accounts === 1 ? "account" : "accounts"} mapped, saved by ${savedBy}`;
}

/** Only a receipt that finished proves every planned draft exists. */
export function describeReceipt(receipt: JournalFileImportReceiptRecord): { label: string; severity: "ready" | "action"; detail: string } {
  const planned = receipt.plannedJournals.length;
  if (receipt.state === "Completed") return { label: "Completed", severity: "ready", detail: `${receipt.createdDrafts.length} of ${planned} created` };
  if (receipt.state === "Interrupted") return { label: "Stopped early", severity: "action", detail: `${receipt.createdDrafts.length} of ${planned} created. Import the file again to create the rest.` };
  return { label: "No outcome recorded", severity: "action", detail: `${planned} planned. Unless it is still running, import the file again; drafts that exist are recognised.` };
}

export function describePossibleDuplicates(duplicates: readonly JournalFileImportPossibleDuplicate[]): string | null {
  if (duplicates.length === 0) return null;
  const sources = [...new Set(duplicates.map((duplicate) => duplicate.retainedSourceNamespace))].join(", ");
  const shown = duplicates.slice(0, 5).map((duplicate) => duplicate.externalJournalId).join(", ");
  return `${shown}${duplicates.length > 5 ? ` and ${duplicates.length - 5} more` : ""} ${duplicates.length === 1 ? "is" : "are"} identical to journals already imported from ${sources}. Importing them again would record them twice. If this is the same ledger, use that profile instead.`;
}
