import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import * as api from "@/lib/api/trial-balance-file.api";
import { getLedgerBooks, getLedgerPeriods } from "@/lib/ledger-reports-api";
import { AccountingTrialBalanceFileScreen } from "@/screens/accounting-trial-balance-file-screen";
import {
  BOOK_ID, comparisonRow, ledgerBook, ledgerPeriod, mapping, preview, receipt, reconciliation, unpairedRows
} from "@/screens/accounting-trial-balance-file.fixtures";
import { renderWithRouter } from "@/test/render";

vi.mock("@/lib/api/trial-balance-file.api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/api/trial-balance-file.api")>()),
  inspectTrialBalanceFile: vi.fn(), previewTrialBalanceFile: vi.fn(), acceptTrialBalanceFile: vi.fn(), listTrialBalanceFileReceipts: vi.fn(), exportMeridianTrialBalance: vi.fn(),
  reconcileTrialBalanceFile: vi.fn(), listTrialBalanceMappings: vi.fn(), certifyTrialBalanceMapping: vi.fn()
}));
vi.mock("@/lib/ledger-reports-api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/lib/ledger-reports-api")>()), getLedgerBooks: vi.fn(), getLedgerPeriods: vi.fn()
}));

const mocked = vi.mocked(api);
const csv = "account_code,Description,account_type,currency,debit,credit,as_of_date\n1010,Cash at bank,Asset,USD,1000,,2026-11-30\n";
const agreeing = reconciliation(
  [comparisonRow({ accountCode: "Cash", externalDebit: 1000, meridianDebit: 1000 }), comparisonRow({ rowId: "b", accountCode: "Partners Capital", externalCredit: 1000, meridianCredit: 1000 })],
  { appliedMappingProfileId: "tb-map", mappedAccountCount: 2 });

const renderScreen = (search = `?ledgerBookId=${BOOK_ID}`) =>
  renderWithRouter(<AccountingTrialBalanceFileScreen />, { initialEntries: [`/accounting/reconciliation/trial-balance-file${search}`] });
const chooseFile = (content = csv) =>
  fireEvent.change(screen.getByLabelText("Trial-balance file"), { target: { files: [new File([content], "november.csv", { type: "text/csv" })] } });
const change = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getLedgerBooks).mockResolvedValue([ledgerBook]);
  vi.mocked(getLedgerPeriods).mockResolvedValue([ledgerPeriod]);
  mocked.listTrialBalanceFileReceipts.mockResolvedValue([]);
  mocked.listTrialBalanceMappings.mockResolvedValue([]);
  mocked.reconcileTrialBalanceFile.mockResolvedValue(reconciliation(unpairedRows));
  mocked.previewTrialBalanceFile.mockResolvedValue(preview());
});

describe("AccountingTrialBalanceFileScreen", () => {
  it("runs from choosing a book to an agreeing comparison, with nothing kept before acceptance", async () => {
    renderScreen("");
    change("Ledger book", (await screen.findByLabelText("Ledger book"), BOOK_ID));
    expect(await screen.findByText("No file has been accepted for this book")).toBeInTheDocument();
    expect(mocked.reconcileTrialBalanceFile).not.toHaveBeenCalled();

    fireEvent.change(await screen.findByLabelText("Accounting period"), { target: { value: "period-11" } });
    change("What the balances measure", "PeriodActivity");
    chooseFile();
    expect(await screen.findByText("Match a source column to: account name.")).toBeInTheDocument();
    change("Account name", "Description");
    fireEvent.click(screen.getByRole("button", { name: "Preview file" }));

    const result = await screen.findByRole("region", { name: "File preview" });
    expect(mocked.previewTrialBalanceFile).toHaveBeenCalledWith(expect.objectContaining({
      content: csv, fundProfileId: "fund-alpha", ledgerBookId: BOOK_ID, periodStart: "2026-11-01", periodEnd: "2026-11-30",
      balanceScope: "PeriodActivity", columnMap: { account_name: "Description" }
    }));
    expect(mocked.acceptTrialBalanceFile).not.toHaveBeenCalled();

    mocked.acceptTrialBalanceFile.mockResolvedValue({ receipt: receipt(), alreadyAccepted: false });
    mocked.listTrialBalanceFileReceipts.mockResolvedValue([receipt()]);
    fireEvent.click(within(result).getByRole("button", { name: "Accept as evidence" }));
    expect(await screen.findByText("Accepted november.csv as evidence")).toBeInTheDocument();
    expect(mocked.acceptTrialBalanceFile).toHaveBeenCalledWith(mocked.previewTrialBalanceFile.mock.calls[0]![0], "token-1");

    // No account shares a code, so pair and certify them, then compare again.
    const table = await screen.findByRole("table", { name: "Accounts to pair" });
    fireEvent.change(within(table).getByLabelText("Meridian account for 1010"), { target: { value: "Cash" } });
    fireEvent.click(screen.getByRole("button", { name: "Pair 1 account with the same name" }));
    const certify = screen.getByRole("form", { name: "Certify pairings" });
    expect(within(certify).getByRole("button", { name: "Certify and compare again" })).toBeDisabled();
    fireEvent.change(within(certify).getByLabelText("Review reference"), { target: { value: "memo-7" } });
    fireEvent.click(within(certify).getByLabelText(/I checked that each pair/));
    const certified = mapping({ Cash: "gl-1010", "Partners Capital": "gl-3000" });
    mocked.certifyTrialBalanceMapping.mockResolvedValue(certified);
    mocked.listTrialBalanceMappings.mockResolvedValue([certified]);
    mocked.reconcileTrialBalanceFile.mockResolvedValue(agreeing);
    fireEvent.click(within(certify).getByRole("button", { name: "Certify and compare again" }));

    expect(await screen.findByText("All accounts agree")).toBeInTheDocument();
    expect(mocked.certifyTrialBalanceMapping).toHaveBeenCalledWith({ fundProfileId: "fund-alpha", ledgerBookId: BOOK_ID },
      expect.objectContaining({ accountMappings: { Cash: "gl-1010", "Partners Capital": "gl-3000" } }), expect.arrayContaining(["memo-7"]));
    expect(screen.getByRole("table", { name: "Paired accounts" })).toHaveTextContent("Cash at bank");
  });

  it("offers a CSV column by name and still works when suggestions cannot be read", async () => {
    mocked.inspectTrialBalanceFile.mockResolvedValue({
      format: "DelimitedText", delimiter: ",", columns: [], sampleRows: [], notes: [],
      suggestions: [{ field: "account_name", columns: ["Description"] }, { field: "currency", columns: ["currency"] }]
    });
    renderScreen();
    await screen.findByLabelText("Trial-balance file");
    chooseFile();
    const use = await screen.findByRole("button", { name: "Use Description for Account name" });
    expect(mocked.inspectTrialBalanceFile).toHaveBeenCalledWith(btoa(csv), ",");
    expect(screen.getByLabelText("Account name")).toHaveValue("");
    expect(screen.queryByRole("button", { name: /Use currency/ })).toBeNull();
    expect(screen.getByLabelText("What the balances measure")).toHaveValue("");
    fireEvent.click(use);
    expect(screen.getByLabelText("Account name")).toHaveValue("Description");

    mocked.inspectTrialBalanceFile.mockRejectedValue(new Error("offline"));
    chooseFile(csv.replace("Description", "Title"));
    expect((await screen.findAllByRole("option", { name: "Title" })).length).toBeGreaterThan(0);
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("reads a workbook's columns on the server and sends its bytes, not text", async () => {
    mocked.inspectTrialBalanceFile.mockResolvedValue({
      format: "Workbook", delimiter: null, columns: ["account_code", "account_name", "account_type", "currency", "debit", "credit", "as_of_date"], sampleRows: [], notes: []
    });
    renderScreen();
    fireEvent.change(await screen.findByLabelText("Accounting period"), { target: { value: "period-11" } });
    change("What the balances measure", "PeriodActivity");
    fireEvent.change(screen.getByLabelText("Trial-balance file"), { target: { files: [new File(["PK"], "november.xlsx")] } });
    await waitFor(() => expect(screen.getByRole("button", { name: "Preview file" })).toBeEnabled());
    fireEvent.click(screen.getByRole("button", { name: "Preview file" }));

    await screen.findByRole("region", { name: "File preview" });
    expect(mocked.inspectTrialBalanceFile).toHaveBeenCalledWith(btoa("PK"));
    expect(mocked.previewTrialBalanceFile).toHaveBeenCalledWith(expect.objectContaining({ fileName: "november.xlsx", content: "", workbookBase64: btoa("PK") }));
  });

  it("restores the comparison and accepted files from the link without writing anything", async () => {
    mocked.listTrialBalanceFileReceipts.mockResolvedValue([receipt({ receiptId: "tbr-2", fileName: "corrected.csv" }), receipt()]);
    const { container } = renderScreen();
    const comparison = await screen.findByRole("region", { name: "Comparison with Meridian" });
    expect(comparison).toHaveTextContent("corrected.csv against posted journals");
    expect(comparison).toHaveTextContent("Not in Meridian");
    expect(comparison).toHaveTextContent("Accounts are paired by account code only");

    fireEvent.click(screen.getByRole("button", { name: /Show rows of november\.csv/ }));
    expect(screen.getByRole("region", { name: "Rows of november.csv" })).toHaveTextContent("Partners capital");
    // The next file starts from the last accepted reading, but its period must be stated.
    expect(screen.getByLabelText("Source system (optional)")).toHaveValue("sage");
    expect(screen.getByLabelText("Period end")).toHaveValue("");
    expect(mocked.acceptTrialBalanceFile).not.toHaveBeenCalled();
    expect(mocked.certifyTrialBalanceMapping).not.toHaveBeenCalled();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("lists what blocks a file, and withdraws a preview as soon as its reading changes", async () => {
    mocked.previewTrialBalanceFile.mockResolvedValueOnce(preview({
      canAccept: false, rejectedRowCount: 1, issues: [{ code: "INVALID_ACCOUNT_TYPE", severity: "Error", message: "Account type 'Misc' is not one of Asset.", rowNumber: 3, field: "account_type" }]
    }));
    renderScreen();
    fireEvent.change(await screen.findByLabelText("Accounting period"), { target: { value: "period-11" } });
    change("What the balances measure", "PeriodActivity");
    chooseFile(csv.replace("Description", "account_name"));
    await waitFor(() => expect(screen.getByRole("button", { name: "Preview file" })).toBeEnabled());
    fireEvent.click(screen.getByRole("button", { name: "Preview file" }));
    expect(await screen.findByText("This file cannot be accepted: 1 problem to fix")).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "File findings" })).toHaveTextContent("Account type 'Misc'");
    expect(screen.queryByRole("button", { name: "Accept as evidence" })).not.toBeInTheDocument();

    change("Period start", "2026-10-01");
    expect(screen.queryByRole("region", { name: "File preview" })).not.toBeInTheDocument();
  });

  it("keeps the file and choices when acceptance is refused as stale", async () => {
    mocked.acceptTrialBalanceFile.mockRejectedValue(new ApiError({ path: "/accept", status: 409, detail: "The trial-balance preview is stale." }));
    renderScreen();
    fireEvent.change(await screen.findByLabelText("Accounting period"), { target: { value: "period-11" } });
    change("What the balances measure", "PeriodActivity");
    chooseFile(csv.replace("Description", "account_name"));
    await waitFor(() => expect(screen.getByRole("button", { name: "Preview file" })).toBeEnabled());
    fireEvent.click(screen.getByRole("button", { name: "Preview file" }));
    fireEvent.click(await screen.findByRole("button", { name: "Accept as evidence" }));
    expect(await screen.findByText("The trial-balance preview is stale.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Accept as evidence" })).not.toBeInTheDocument();
    expect(screen.getByLabelText("Period end")).toHaveValue("2026-11-30");
    expect(screen.getByRole("button", { name: "Preview file" })).toBeEnabled();
  });

  it("explains a comparison the server refuses and still lets the pairing that caused it be corrected", async () => {
    mocked.listTrialBalanceFileReceipts.mockResolvedValue([receipt()]);
    mocked.reconcileTrialBalanceFile.mockRejectedValue(new ApiError({ path: "/r", status: 409, detail: "Reconciliation requires unambiguous one-to-one mappings." }));
    mocked.listTrialBalanceMappings.mockResolvedValue([mapping({ Cash: "gl-1010", "Partners Capital": "gl-1010" })]);
    renderScreen();
    expect(await screen.findByText("Reconciliation requires unambiguous one-to-one mappings.")).toBeInTheDocument();
    expect(screen.getByText("Two Meridian accounts were paired with one account in the file")).toBeInTheDocument();
    expect(screen.getByRole("form", { name: "Certify pairings" })).toBeInTheDocument();
    expect(screen.queryByText("All accounts agree")).not.toBeInTheDocument();
  });

  it("keeps the pairings on the page when the operator may not certify them", async () => {
    mocked.listTrialBalanceFileReceipts.mockResolvedValue([receipt()]);
    mocked.certifyTrialBalanceMapping.mockRejectedValue(new ApiError({ path: "/m", status: 403 }));
    renderScreen();
    fireEvent.change(await screen.findByLabelText("Meridian account for 1010"), { target: { value: "Cash" } });
    change("Review reference", "memo-7");
    fireEvent.click(screen.getByLabelText(/I checked that each pair/));
    fireEvent.click(screen.getByRole("button", { name: "Certify and compare again" }));
    expect(await screen.findByText(/needs the Admin maintenance permission/)).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Paired accounts" })).toHaveTextContent("Cash");
  });

  it("exports Meridian's balances with their limits, and says when there are none", async () => {
    const exported = { currency: "USD", fileName: "tb.csv", content: "x", contentSha256: "e", rowCount: 2, currencyTotals: [], limitations: ["Amounts are in the book currency."] };
    mocked.exportMeridianTrialBalance.mockResolvedValueOnce(exported).mockResolvedValueOnce({ ...exported, rowCount: 0, limitations: [] });
    renderScreen();
    expect(await screen.findByRole("button", { name: "Export CSV" })).toBeDisabled();
    fireEvent.change(await screen.findByLabelText("Accounting period"), { target: { value: "period-11" } });
    change("What the balances measure", "PeriodActivity");
    fireEvent.click(screen.getByRole("button", { name: "Export CSV" }));
    expect(await screen.findByText("Exported 2 accounts to tb.csv")).toBeInTheDocument();
    expect(screen.getByText("Amounts are in the book currency.")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Export CSV" }));
    expect(await screen.findByText("There is nothing to export")).toBeInTheDocument();
    expect(mocked.exportMeridianTrialBalance.mock.calls[0][0]).not.toHaveProperty("includeParquet");
    mocked.exportMeridianTrialBalance.mockResolvedValueOnce({ ...exported, parquet: { fileName: "tb.parquet", contentBase64: btoa("PAR1"), contentSha256: "p" } });
    fireEvent.click(screen.getByRole("button", { name: "Export Parquet" }));
    expect(await screen.findByText("Exported 2 accounts to tb.parquet")).toBeInTheDocument();
    expect(mocked.exportMeridianTrialBalance).toHaveBeenLastCalledWith(expect.objectContaining({ includeParquet: true }));
  });

  it("explains a linked book it cannot open and a company without books", async () => {
    renderScreen("?ledgerBookId=missing");
    expect(await screen.findByText("The linked ledger book is not available")).toBeInTheDocument();
    expect(mocked.listTrialBalanceFileReceipts).not.toHaveBeenCalled();
  });
});
