import { fireEvent, render, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { LiabilityCsvImport, RunFinancingCheck } from "./liability-csv-import";
import type { AlmFinancingCheck, AlmLiabilityCsvImportResult } from "@/types/asset-liability.types";

const check: AlmFinancingCheck = {
  methodologyVersion: "alm-financing-check-v1", checkedAt: "2026-01-01T00:00:00Z", matchesOmitted: 0,
  sources: [
    { kind: "AccountCashForecast", checked: true, recordsCompared: 2, detail: "Outstanding expected payments." },
    { kind: "IntercompanyLoan", checked: false, recordsCompared: 0, detail: "This account is not linked to a legal entity." }
  ],
  matches: [{ flowId: "loan-1", paymentDate: "2027-01-31", currency: "USD", amount: "1250.50", strength: "Likely", recordKind: "AccountCashForecast", recordId: "f1", recordName: "LoanInterest", recordDate: "2027-01-31", recordAmount: "1250.50", reason: "Same currency, date and amount." }]
};
const imported: AlmLiabilityCsvImportResult = {
  profile: { profileId: "p", name: "Loans", version: "v1", source: "Bank", assumptions: [], flows: [{ flowId: "loan-1", paymentDate: "2027-01-31", currency: "USD", amount: "1250.50", basis: "Contractual", category: "Loan interest" }] },
  rows: 1, errors: [], warnings: [], financingCheck: check
};

function fill() {
  fireEvent.change(screen.getByLabelText("Liability CSV file"), { target: { files: [new File(["paymentDate,amount,basis\n2027-01-31,1250.50,Contractual"], "l.csv", { type: "text/csv" })] } });
  for (const [label, value] of [["Profile ID", "p"], ["Profile name", "Loans"], ["Source of the figures", "Bank"], ["Currency for the whole file", "usd"]])
    fireEvent.change(screen.getByLabelText(label), { target: { value } });
  fireEvent.click(screen.getByRole("button", { name: "Import liabilities" }));
}

describe("LiabilityCsvImport", () => {
  it("hands over the profile and warns about a payment Meridian already records", async () => {
    const read = vi.fn(async () => imported); const onImported = vi.fn();
    render(<LiabilityCsvImport bookId="book" accountId="account" onImported={onImported} read={read} />);
    fill();

    const table = await screen.findByRole("table", { name: "Possible duplicate financing" });
    expect(within(table).getByText("Likely")).toBeTruthy();
    expect(within(table).getByText(/Account cash forecast · LoanInterest/)).toBeTruthy();
    expect(screen.getByText(/Intercompany loan: This account is not linked/)).toBeTruthy();
    expect(screen.getByText("1 · 1250.50")).toBeTruthy();
    expect(onImported).toHaveBeenCalledWith(imported.profile);
    expect(read).toHaveBeenCalledWith("book", "account", expect.objectContaining({ defaultCurrency: "USD", csv: expect.stringContaining("1250.50") }), expect.anything());
  });

  it("lists row errors and leaves the current profile alone when the file is refused", async () => {
    const onImported = vi.fn();
    render(<LiabilityCsvImport bookId="book" accountId="account" onImported={onImported}
      read={vi.fn(async () => ({ profile: null, rows: 1, errors: [{ row: 2, message: "Amount '35,00' is not a plain number." }], warnings: [], financingCheck: null }))} />);
    fill();

    expect(await screen.findByText("Row 2: Amount '35,00' is not a plain number.")).toBeTruthy();
    expect(onImported).not.toHaveBeenCalled();
  });
});

describe("RunFinancingCheck", () => {
  it("says so when the check fails instead of implying there are no duplicates", async () => {
    render(<RunFinancingCheck bookId="book" accountId="account" runId="r1" check={vi.fn().mockRejectedValue(new Error("Offline."))} />);
    expect(await screen.findByText("Liabilities were not checked for duplicates")).toBeTruthy();
    expect(screen.queryByText(/No duplicates found/)).toBeNull();
  });

  it("names what was compared when nothing matches", async () => {
    render(<RunFinancingCheck bookId="book" accountId="account" runId="r1" check={vi.fn(async () => ({ ...check, matches: [] }))} />);
    expect(await screen.findByText(/No duplicates found among the records compared: Account cash forecast \(2\)/)).toBeTruthy();
    expect(screen.getByText("Not every record could be checked for duplicates")).toBeTruthy();
  });
});
