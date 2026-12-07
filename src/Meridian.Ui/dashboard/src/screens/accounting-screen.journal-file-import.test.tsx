import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { acceptJournalFileImport, previewJournalFileImport, type JournalFileImportPreview } from "@/lib/journal-file-import-api";
import { JournalFileImportPanel } from "./accounting-screen.journal-file-import";

vi.mock("@/lib/journal-file-import-api", () => ({
  previewJournalFileImport: vi.fn(),
  acceptJournalFileImport: vi.fn(),
  getGeneralLedgerImportProfile: vi.fn()
}));

const profile = {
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

async function previewFile() {
  render(<JournalFileImportPanel fundProfileId="fund-a" ledgerBookId="book-1" entityId="entity-a" actor="maker" />);
  fireEvent.change(screen.getByLabelText("Import profile (JSON)"), { target: { value: JSON.stringify(profile) } });
  fireEvent.change(screen.getByLabelText("Journal file (CSV)"), {
    target: { files: [new File(["je_id\r\nJE-100\r\n"], "journals.csv", { type: "text/csv" })] }
  });
  fireEvent.click(screen.getByRole("button", { name: "Preview import" }));
  await screen.findByRole("heading", { name: "Preview" });
}

describe("JournalFileImportPanel", () => {
  beforeEach(() => {
    vi.mocked(previewJournalFileImport).mockReset().mockResolvedValue(preview);
    vi.mocked(acceptJournalFileImport).mockReset();
  });

  it("previews without creating drafts and explains rejected journals", async () => {
    await previewFile();

    const request = vi.mocked(previewJournalFileImport).mock.calls[0][0];
    expect(request).toMatchObject({ fundProfileId: "fund-a", ledgerBookId: "book-1", entityId: "entity-a", accountingBasis: "Primary", fileName: "journals.csv", actor: "maker" });
    expect(request.profile.sourceNamespace).toBe("synthetic-gl");
    expect(atob(request.contentBase64)).toBe("je_id\r\nJE-100\r\n");
    expect(acceptJournalFileImport).not.toHaveBeenCalled();
    expect(screen.getByText("Debits 10000 do not equal credits 9500.")).toBeTruthy();
    expect(screen.getByText("Columns not imported: desk")).toBeTruthy();
    expect(screen.getByRole("link", { name: /Download rejected rows/ }).getAttribute("href")).toContain("JE-200");
    expect(screen.getByRole("status").textContent).toContain("1 new, 1 rejected of 2 journals");
  });

  it("accepts only with the reviewed preview fingerprint and reports that approval is still required", async () => {
    vi.mocked(acceptJournalFileImport).mockResolvedValue({
      receiptId: "r", previewFingerprint: "fp-1", createdDrafts: [{ externalJournalId: "JE-100", journalEntryId: "id-1", version: 1 }],
      skippedDuplicates: [], unappliedCorrections: [], rejectedJournals: ["JE-200"], notSelected: []
    });
    await previewFile();

    fireEvent.click(screen.getByRole("button", { name: "Create 1 draft" }));

    await waitFor(() => expect(screen.getByRole("status").textContent).toContain("Created 1 draft"));
    expect(vi.mocked(acceptJournalFileImport).mock.calls[0][1]).toBe("fp-1");
    expect(screen.getByRole("status").textContent).toContain("Submit the drafts for approval");
    expect((screen.getByRole("button", { name: "Create 1 draft" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("refuses an unparseable profile before anything is sent", async () => {
    render(<JournalFileImportPanel fundProfileId="fund-a" ledgerBookId="book-1" entityId="entity-a" />);
    fireEvent.change(screen.getByLabelText("Import profile (JSON)"), { target: { value: "{not json" } });
    fireEvent.change(screen.getByLabelText("Journal file (CSV)"), { target: { files: [new File(["x"], "j.csv")] } });
    fireEvent.click(screen.getByRole("button", { name: "Preview import" }));

    expect(await screen.findByRole("alert")).toBeTruthy();
    expect(previewJournalFileImport).not.toHaveBeenCalled();
  });

  it("requires a legal entity before previewing", () => {
    render(<JournalFileImportPanel fundProfileId="fund-a" ledgerBookId="book-1" />);
    fireEvent.change(screen.getByLabelText("Import profile (JSON)"), { target: { value: JSON.stringify(profile) } });
    fireEvent.change(screen.getByLabelText("Journal file (CSV)"), { target: { files: [new File(["x"], "j.csv")] } });

    expect((screen.getByRole("button", { name: "Preview import" }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText("Legal entity"), { target: { value: "entity-a" } });
    expect((screen.getByRole("button", { name: "Preview import" }) as HTMLButtonElement).disabled).toBe(false);
  });
});
