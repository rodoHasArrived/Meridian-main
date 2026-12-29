import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/journal-file-import-api";
import type { JournalFileImportPreview, JournalFileImportProfile, JournalFileImportProfileRecord, JournalFileImportReceiptRecord, LedgerFileLayout } from "@/lib/journal-file-import-api";
import { JournalFileImportPanel } from "./accounting-screen.journal-file-import";

vi.mock("@/lib/journal-file-import-api", () => ({
  previewJournalFileImport: vi.fn(), acceptJournalFileImport: vi.fn(), getGeneralLedgerImportProfile: vi.fn(),
  listJournalImportProfiles: vi.fn(), saveJournalImportProfile: vi.fn(), inspectJournalFile: vi.fn(), listJournalImportReceipts: vi.fn()
}));
const mocked = vi.mocked(api);

const profile: JournalFileImportProfile = {
  profileId: "synthetic-gl", revision: 1, sourceNamespace: "synthetic-gl", journalIdColumn: "je_id",
  accountingDateColumn: "posting_date", accountColumn: "gl_account", amountConvention: "DebitCreditColumns",
  dateFormats: ["yyyy-MM-dd"], accountMappings: [{ externalAccount: "1000", accountPath: "Assets:Cash" }],
  debitColumn: "debit", creditColumn: "credit", currencyColumn: "ccy"
};

const preview: JournalFileImportPreview = {
  previewFingerprint: "fp-1", fileSha256: "file", profileFingerprint: "profile", profileId: "synthetic-gl", profileRevision: 1,
  sourceNamespace: "synthetic-gl", schemaCompatible: true, dataRowCount: 4,
  journals: [
    { externalJournalId: "JE-100", sourceIdentity: "journal-import:synthetic-gl:JE-100", disposition: "New", accountingDate: "2026-03-31", currency: "USD", totalDebits: 1005, totalCredits: 1005, contentSha256: "a", proposedJournalEntryId: "id-1", issues: [] },
    { externalJournalId: "JE-200", sourceIdentity: "journal-import:synthetic-gl:JE-200", disposition: "Invalid", accountingDate: "2026-03-31", currency: "USD", totalDebits: 10000, totalCredits: 9500, contentSha256: "b", proposedJournalEntryId: "id-2", issues: [{ code: "journal-unbalanced", message: "Debits 10000 do not equal credits 9500." }] }
  ],
  fileIssues: [], unmappedAccounts: [], notCarriedColumns: ["desk"],
  currencyTotals: [{ currency: "USD", journalCount: 2, sourceDebits: 11005, sourceCredits: 10505, newDebits: 1005, duplicateDebits: 0, correctionDebits: 0, invalidDebits: 10000 }],
  rejectedRowsCsv: "je_id,meridian_issue_codes\r\nJE-200,journal-unbalanced\r\n"
};

const record = (patch: Partial<JournalFileImportProfile> = {}): JournalFileImportProfileRecord =>
  ({ profile: { ...profile, ...patch }, profileFingerprint: `fp-${patch.revision ?? 1}`, savedBy: "maker", savedAtUtc: "2026-04-01T09:00:00Z" });
const layout: LedgerFileLayout = {
  format: "DelimitedText", delimiter: ",", columns: ["je_id", "posting_date", "gl_account", "debit", "credit", "ccy", "desk"],
  sampleRows: [["JE-100", "2026-03-31", "1200", "1005", "", "USD", "A"]], notes: []
};
const accountOptions = [{ value: "Assets:Cash", label: "Assets:Cash - Cash" }, { value: "Assets:Investments", label: "Assets:Investments - Investments" }];
const storageKey = "meridian.journal-file-import.profile.fund-a";

const renderPanel = (entityId: string | null = "entity-a") =>
  render(<JournalFileImportPanel fundProfileId="fund-a" ledgerBookId="book-1" entityId={entityId} actor="maker" accountOptions={accountOptions} />);
const change = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });
const chooseFile = async (name = "journals.csv", content = "je_id\r\nJE-100\r\n") => {
  fireEvent.change(screen.getByLabelText("Journal file (CSV or Excel)"), { target: { files: [new File([content], name)] } });
  await waitFor(() => expect(mocked.inspectJournalFile).toHaveBeenCalled());
};
const click = (name: string | RegExp) => fireEvent.click(screen.getByRole("button", { name }));

async function previewFile() {
  const view = renderPanel();
  await screen.findByText(/Revision 1, 1 account mapped, saved by maker/);
  await chooseFile();
  await waitFor(() => expect(screen.getByRole("button", { name: "Preview import" })).toBeEnabled());
  click("Preview import");
  await screen.findByRole("heading", { name: "Preview" });
  return view;
}

describe("JournalFileImportPanel", () => {
  beforeEach(() => {
    vi.resetAllMocks();
    window.localStorage.clear();
    mocked.previewJournalFileImport.mockResolvedValue(preview);
    mocked.listJournalImportProfiles.mockResolvedValue({ profiles: [record()], unreadable: 0 });
    mocked.listJournalImportReceipts.mockResolvedValue({ receipts: [], truncated: false, unreadable: 0 });
    mocked.inspectJournalFile.mockResolvedValue(layout);
  });

  it("previews with the saved profile, creates nothing, and explains rejected journals", async () => {
    await previewFile();

    const request = mocked.previewJournalFileImport.mock.calls[0]![0];
    expect(request).toMatchObject({ fundProfileId: "fund-a", ledgerBookId: "book-1", entityId: "entity-a", accountingBasis: "Primary", fileName: "journals.csv", actor: "maker", profile });
    expect(atob(request.contentBase64)).toBe("je_id\r\nJE-100\r\n");
    expect(mocked.acceptJournalFileImport).not.toHaveBeenCalled();
    expect(mocked.saveJournalImportProfile).not.toHaveBeenCalled();
    expect(screen.getByText("Debits 10000 do not equal credits 9500.")).toBeInTheDocument();
    expect(screen.getByText("Columns not imported: desk")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: /Download rejected rows/ })).toHaveAttribute("href", expect.stringContaining("JE-200"));
    expect(screen.getByText(/1 new, 1 rejected of 2 journals/)).toBeInTheDocument();
  });

  it("accepts only the reviewed preview, says approval is still needed, and lists the import afterwards", async () => {
    mocked.acceptJournalFileImport.mockResolvedValue({
      receiptId: "r", previewFingerprint: "fp-1", createdDrafts: [{ externalJournalId: "JE-100", journalEntryId: "id-1", version: 1 }],
      skippedDuplicates: [], unappliedCorrections: [], rejectedJournals: ["JE-200"], notSelected: [], retained: true
    });
    await previewFile();
    const past = {
      receiptId: "r", state: "Completed", fileName: "journals.csv", fileSha256: "file", profile, actor: "maker", startedAtUtc: "2026-04-01T09:00:00Z",
      plannedJournals: ["JE-100"], createdDrafts: [{ externalJournalId: "JE-100", journalEntryId: "id-1", version: 1 }], skippedDuplicates: [],
      unappliedCorrections: [], rejectedJournals: ["JE-200"], notSelected: [], currencyTotals: []
    } satisfies JournalFileImportReceiptRecord;
    mocked.listJournalImportReceipts.mockResolvedValue({
      receipts: [past, { ...past, receiptId: "r0", fileName: "february.csv", state: "Interrupted", plannedJournals: ["A", "B"] }], truncated: false, unreadable: 0
    });

    click("Create 1 draft");

    expect(await screen.findByText(/Created 1 draft;.*Submit the drafts for approval/)).toBeInTheDocument();
    expect(mocked.acceptJournalFileImport.mock.calls[0]![1]).toBe("fp-1");
    expect(screen.getByRole("button", { name: "Create 1 draft" })).toBeDisabled();
    const table = await screen.findByRole("table", { name: "Past imports" });
    expect(table).toHaveTextContent("1 of 1 created");
    expect(within(table).getByRole("row", { name: /february\.csv/ })).toHaveTextContent("Stopped early");
  });

  it("builds a profile from the file's own columns instead of JSON", async () => {
    mocked.listJournalImportProfiles.mockResolvedValue({ profiles: [], unreadable: 0 });
    mocked.inspectJournalFile.mockResolvedValue({ ...layout, delimiter: ";" });
    const { container } = renderPanel();
    await screen.findByText("No saved profile");
    await chooseFile();
    click("New profile");
    const form = await screen.findByRole("form", { name: "New import profile" });
    expect(await within(form).findByRole("table", { name: "First rows of the file" })).toHaveTextContent("JE-100");
    expect(screen.getByLabelText("Column separator")).toHaveValue(";");

    change("Profile id", "acme-monthly");
    change("Ledger name", "acme-gl");
    click("Save profile");
    expect(await screen.findByText("State how the file writes debits and credits.")).toBeInTheDocument();
    expect(mocked.saveJournalImportProfile).not.toHaveBeenCalled();
    change("Debits and credits", "DebitCreditColumns");
    for (const [label, column] of [["Journal number", "je_id"], ["Accounting date", "posting_date"], ["Account", "gl_account"], ["Debit", "debit"], ["Credit", "credit"], ["Currency (optional)", "ccy"]]) change(label!, column!);
    change("Add an account", "1200");
    click("Add");
    change("Meridian account for 1200", "Assets:Investments");
    expect((await axe(container)).violations).toEqual([]);

    mocked.saveJournalImportProfile.mockImplementation(async (_fund, saved) => ({ ...record(), profile: { ...saved, revision: 1 } }));
    click("Save profile");

    await waitFor(() => expect(screen.getByLabelText("Import profile")).toHaveValue("acme-monthly"));
    expect(mocked.saveJournalImportProfile).toHaveBeenCalledWith("fund-a", expect.objectContaining({
      profileId: "acme-monthly", sourceNamespace: "acme-gl", delimiter: ";", journalIdColumn: "je_id", currencyColumn: "ccy", fixedCurrency: null,
      accountMappings: [{ externalAccount: "1200", accountPath: "Assets:Investments" }]
    }), 0, "maker");
    expect(screen.getByRole("button", { name: "Preview import" })).toBeEnabled();
  });

  it("matches the accounts a preview could not, as the next revision, and withdraws that preview", async () => {
    mocked.previewJournalFileImport.mockResolvedValue({ ...preview, unmappedAccounts: ["1200"] });
    await previewFile();
    click("Match 1 account");
    expect(screen.getByLabelText("Meridian account for 1000")).toHaveValue("Assets:Cash");
    expect(screen.getByLabelText("Ledger name")).toBeDisabled();
    change("Meridian account for 1200", "Assets:Investments");
    mocked.saveJournalImportProfile.mockResolvedValue(record({ revision: 2, accountMappings: [...profile.accountMappings, { externalAccount: "1200", accountPath: "Assets:Investments" }] }));
    click("Save new revision");

    expect(await screen.findByText(/Revision 2, 2 accounts mapped/)).toBeInTheDocument();
    expect(mocked.saveJournalImportProfile.mock.calls[0]![2]).toBe(1);
    expect(screen.queryByRole("heading", { name: "Preview" })).not.toBeInTheDocument();
  });

  it("warns about journals already imported under another ledger name", async () => {
    mocked.previewJournalFileImport.mockResolvedValue({
      ...preview, sourceNotes: ["Read worksheet 'Journal export' of an .xlsx workbook."],
      possibleDuplicates: [{ externalJournalId: "JE-100", retainedJournalEntryId: "old", retainedSourceNamespace: "acme-old" }]
    });
    await previewFile();

    expect(screen.getByText("These journals may already be in Meridian")).toBeInTheDocument();
    expect(screen.getByText(/already imported from acme-old/)).toBeInTheDocument();
    expect(screen.getByText(/Journal export/)).toBeInTheDocument();
  });

  it("offers a profile kept only in this browser, and forgets it only once the server has it", async () => {
    window.localStorage.setItem(storageKey, JSON.stringify(profile));
    mocked.listJournalImportProfiles.mockResolvedValue({ profiles: [], unreadable: 0 });
    renderPanel();
    fireEvent.click(await screen.findByRole("button", { name: "Review and save it" }));
    mocked.saveJournalImportProfile.mockRejectedValueOnce(new Error("offline"));
    click("Save profile");
    expect(await screen.findByRole("alert")).toBeInTheDocument();
    expect(window.localStorage.getItem(storageKey)).not.toBeNull();

    // Saving some other profile for the same ledger must not discard the browser's account map.
    click("Cancel");
    click("New profile");
    fireEvent.change(screen.getByLabelText("Profile file (JSON)"), { target: { files: [new File([JSON.stringify({ ...profile, accountMappings: [] })], "p.json")] } });
    await waitFor(() => expect(screen.getByLabelText("Ledger name")).toHaveValue("synthetic-gl"));
    mocked.saveJournalImportProfile.mockResolvedValue(record());
    click("Save profile");
    fireEvent.click(await screen.findByRole("button", { name: "Review and save it" }));
    expect(window.localStorage.getItem(storageKey)).not.toBeNull();
    click("Save profile");
    await waitFor(() => expect(window.localStorage.getItem(storageKey)).toBeNull());
  });

  it("offers columns by name, changes nothing until one is used, and leaves the sign convention to the operator", async () => {
    mocked.listJournalImportProfiles.mockResolvedValue({ profiles: [], unreadable: 0 });
    mocked.inspectJournalFile.mockResolvedValue({
      ...layout, columns: ["je_id", "Date", "posting_date", "debit", "ccy"], sampleRows: [],
      suggestions: [{ field: "journalIdColumn", columns: ["je_id"] }, { field: "accountingDateColumn", columns: ["Date", "posting_date"] },
        { field: "debitColumn", columns: ["debit"] }, { field: "currencyColumn", columns: ["ccy"] }]
    });
    renderPanel();
    await screen.findByText("No saved profile");
    await chooseFile();
    click("New profile");
    const use = await screen.findByRole("button", { name: "Use je_id for Journal number" });
    expect(screen.getByLabelText("Journal number")).toHaveValue("");
    expect(screen.getByLabelText("Debits and credits")).toHaveValue("");
    expect(screen.queryByRole("button", { name: "Use debit for Debit" })).toBeNull();
    expect(screen.getByText("Could be Date or posting_date.")).toBeInTheDocument();

    fireEvent.click(use);
    expect(screen.getByLabelText("Journal number")).toHaveValue("je_id");
    expect(screen.queryByRole("button", { name: "Use je_id for Journal number" })).toBeNull();
    expect(screen.getByLabelText("Accounting date")).toHaveValue("");
    change("Debits and credits", "DebitCreditColumns");
    expect(screen.getByRole("button", { name: "Use debit for Debit" })).toBeInTheDocument();
    change("Or one currency for the whole file", "USD");
    expect(screen.queryByRole("button", { name: /Use ccy/ })).toBeNull();
  });

  it("fills a new profile from a file downloaded on another installation", async () => {
    mocked.listJournalImportProfiles.mockResolvedValue({ profiles: [], unreadable: 0 });
    renderPanel();
    await screen.findByText("No saved profile");
    click("New profile");
    fireEvent.change(screen.getByLabelText("Profile file (JSON)"), { target: { files: [new File(["{}"], "other.json")] } });
    expect(await screen.findByText("That file is not a journal import profile.")).toBeInTheDocument();
    const moved = { ...profile, accountMappings: [{ externalAccount: "1000", accountPath: "Assets:Elsewhere" }] };
    fireEvent.change(screen.getByLabelText("Profile file (JSON)"), { target: { files: [new File([JSON.stringify(moved)], "acme.json")] } });
    await waitFor(() => expect(screen.getByLabelText("Ledger name")).toHaveValue("synthetic-gl"));
    expect(screen.getByLabelText("Journal number")).toHaveValue("je_id");
    expect(screen.getByLabelText("Meridian account for 1000")).toHaveDisplayValue("Assets:Elsewhere (not in this chart)");
  });

  it("requires a legal entity, a file and a saved profile before previewing", async () => {
    renderPanel(null);
    await screen.findByText(/Revision 1/);
    await chooseFile();
    expect(screen.getByRole("button", { name: "Preview import" })).toBeDisabled();
    change("Legal entity", "entity-a");
    expect(screen.getByRole("button", { name: "Preview import" })).toBeEnabled();
    click("Change profile");
    expect(screen.getByRole("button", { name: "Preview import" })).toBeDisabled();
  });

  it("tells the operator to re-import the whole file when a row has no journal number", async () => {
    mocked.previewJournalFileImport.mockResolvedValue({ ...preview, fileIssues: [{ code: "journal-id-invalid", message: "No journal number.", rowNumber: 4 }] });
    await previewFile();
    expect(screen.getByText(/import the whole file again, not only those rows/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Download the whole file with its problems marked" })).toBeInTheDocument();
  });

  it("can save comma decimals for a workbook, which has no separator to change", async () => {
    mocked.inspectJournalFile.mockResolvedValue({ ...layout, format: "Workbook", delimiter: null });
    mocked.saveJournalImportProfile.mockResolvedValue(record({ revision: 2 }));
    renderPanel();
    await screen.findByText(/Revision 1/);
    await chooseFile("journals.xlsx");
    click("Change profile");
    change("Decimal separator", "CommaDecimal");
    expect(screen.queryByLabelText("Column separator")).not.toBeInTheDocument();
    click("Save new revision");
    await waitFor(() => expect(mocked.saveJournalImportProfile.mock.calls[0]![1]).toMatchObject({ decimalStyle: "CommaDecimal", delimiter: ";" }));
  });

  it("says why a file cannot be read", async () => {
    mocked.inspectJournalFile.mockResolvedValue({ ...layout, columns: [], sampleRows: [], problem: "The file is neither UTF-8 text nor an Excel workbook (.xlsx)." });
    renderPanel();
    await chooseFile("scan.pdf");
    expect(await screen.findByRole("alert")).toHaveTextContent("neither UTF-8 text nor an Excel workbook");
  });
});
