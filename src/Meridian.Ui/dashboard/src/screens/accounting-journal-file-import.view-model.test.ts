import { describe, expect, it } from "vitest";
import {
  EMPTY_JOURNAL_PROFILE_FORM, describePossibleDuplicates, describeReceipt, formToProfile, parseProfileText, profileToForm, withUnmappedAccounts,
  type JournalProfileForm
} from "@/screens/accounting-journal-file-import.view-model";
import type { JournalFileImportReceiptRecord } from "@/lib/journal-file-import-api";

const form = (patch: Partial<JournalProfileForm> = {}): JournalProfileForm => ({
  ...EMPTY_JOURNAL_PROFILE_FORM, profileId: "acme-monthly", sourceNamespace: "acme-gl", amountConvention: "DebitCreditColumns",
  columns: { journalIdColumn: "je", accountingDateColumn: "date", accountColumn: "acct", debitColumn: "dr", creditColumn: "cr", currencyColumn: "ccy" },
  accounts: { "1000": "Assets:Cash" }, ...patch
});
const error = (patch: Partial<JournalProfileForm>) => {
  const result = formToProfile(form(patch), 1);
  return "error" in result ? result.error : null;
};

describe("journal import profile", () => {
  it("asks for every decision that changes what an amount means", () => {
    expect(error({ amountConvention: "" })).toBe("State how the file writes debits and credits.");
    expect(error({ amountConvention: "SignedAmountCreditPositive" })).toBe("Match a column to: amount.");
    expect(error({ fixedCurrency: "USD" })).toContain("Not both");
    expect(error({ columns: { ...form().columns, currencyColumn: "" } })).toContain("currency");
    expect(error({ dateFormats: " ; " })).toContain("date format");
    expect(error({ columns: { ...form().columns, schemaVersionColumn: "v" } })).toContain("version");
    expect(error({ profileId: "Acme Monthly" })).toContain("profile id");
    expect(error({})).toBeNull();
  });

  it("drops columns left over from another sign convention, and accounts not matched yet", () => {
    const result = formToProfile(form({
      amountConvention: "SignedAmountDebitPositive", columns: { ...form().columns, amountColumn: "net" }, accounts: { "1000": "Assets:Cash", "9999": "" }
    }), 3);
    expect(result).toMatchObject({ profile: {
      revision: 3, amountColumn: "net", debitColumn: null, creditColumn: null, accountMappings: [{ externalAccount: "1000", accountPath: "Assets:Cash" }]
    } });
  });

  it("returns the same profile after being opened and saved unchanged", () => {
    const first = formToProfile(form({ delimiter: ";", decimalStyle: "CommaDecimal", dateFormats: "MMM d, yyyy; yyyy-MM-dd" }), 2);
    if ("error" in first) throw new Error(first.error);
    expect(first.profile.dateFormats).toEqual(["MMM d, yyyy", "yyyy-MM-dd"]);
    expect(formToProfile(profileToForm(first.profile), 2)).toEqual(first);
    expect(parseProfileText(JSON.stringify(first.profile))).toEqual(first.profile);
  });

  it("forgets the required version when its column is cleared", () => {
    const result = formToProfile(form({ requiredSchemaVersion: "general-ledger.v1" }), 1);
    expect(result).toMatchObject({ profile: { schemaVersionColumn: null, requiredSchemaVersion: null } });
  });

  it("refuses text that is not a profile", () => {
    for (const text of ["", "{not json", "[]", '{"profileId":"x"}', '{"profileId":"x","sourceNamespace":"y","dateFormats":[],"accountMappings":[null]}']) expect(parseProfileText(text)).toBeNull();
  });

  it("adds unmatched accounts without touching existing matches", () => {
    expect(withUnmappedAccounts(form(), ["1000", "1200"]).accounts).toEqual({ "1000": "Assets:Cash", "1200": "" });
  });
});

describe("what an import left behind", () => {
  const receipt = (patch: Partial<JournalFileImportReceiptRecord>) => ({ plannedJournals: ["A", "B"], createdDrafts: [], ...patch }) as JournalFileImportReceiptRecord;

  it("calls only a finished import completed", () => {
    const created = [{ externalJournalId: "A", journalEntryId: "1", version: 1 }];
    expect(describeReceipt(receipt({ state: "Completed", createdDrafts: [...created, ...created] }))).toMatchObject({ label: "Completed", detail: "2 of 2 created" });
    expect(describeReceipt(receipt({ state: "Interrupted", createdDrafts: created }))).toMatchObject({ severity: "action", detail: expect.stringContaining("1 of 2 created") });
    expect(describeReceipt(receipt({ state: "Started" }))).toMatchObject({ label: "No outcome recorded", severity: "action" });
  });

  it("names the ledger that identical journals came from", () => {
    expect(describePossibleDuplicates([])).toBeNull();
    expect(describePossibleDuplicates([{ externalJournalId: "JE-1", retainedJournalEntryId: "1", retainedSourceNamespace: "acme-gl" }])).toContain("JE-1 is identical to journals already imported from acme-gl");
  });
});
