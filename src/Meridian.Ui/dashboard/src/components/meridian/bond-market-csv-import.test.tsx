import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { BondMarketCsvImport } from "./bond-market-csv-import";
import type { BondMarketCsvImportResult } from "@/types/bond-workflow.types";

const preview: BondMarketCsvImportResult = {
  accepted: true, committed: false, rows: 3, newCount: 1, correctionCount: 1, alreadyRetainedCount: 1, appendedCount: 0, fileSha256: "ab".repeat(32),
  errors: [], warnings: [{ row: null, message: "1 row(s) repeat observations already retained with the same facts." }], previewRowsOmitted: 0,
  previewRows: [
    { row: 2, status: "New", kind: "Quote", seriesKey: "ACME-EVAL", economicDate: "2026-11-30", unit: "PercentOfPar", value: "99.875", rating: null, securityId: "s", currency: "USD", observationKey: "k1", revision: 1 },
    { row: 3, status: "Correction", kind: "Fixing", seriesKey: "SOFR", economicDate: "2026-11-27", unit: "Percent", value: "4.33", rating: null, securityId: null, currency: "USD", observationKey: "k2", revision: 2 },
    { row: 4, status: "AlreadyRetained", kind: "CreditRating", seriesKey: "ACME-RATING", economicDate: "2026-11-30", unit: "Rating", value: null, rating: "BBB+", securityId: "s", currency: null, observationKey: "k3", revision: 1 }
  ]
};

function choose(name = "acme.csv") {
  fireEvent.change(screen.getByLabelText("Market input CSV file"), { target: { files: [new File(["kind,seriesKey\nFixing,SOFR"], name, { type: "text/csv" })] } });
  fireEvent.change(screen.getByLabelText("Source identifier"), { target: { value: "Acme-Pricing" } });
  fireEvent.change(screen.getByLabelText("Source name"), { target: { value: "Acme Pricing" } });
}

describe("BondMarketCsvImport", () => {
  it("checks the file first and stores it only on the second step", async () => {
    const send = vi.fn(async (request: { commit: boolean }) => (request.commit ? { ...preview, committed: true, appendedCount: 2 } : preview));
    const onStored = vi.fn();
    render(<BondMarketCsvImport onStored={onStored} send={send} />);
    expect((screen.getByRole("button", { name: "Store observations" }) as HTMLButtonElement).disabled).toBe(true);
    choose();
    fireEvent.click(screen.getByRole("button", { name: "Check file" }));

    const table = await screen.findByRole("table", { name: "Rows read from the file" });
    expect(within(table).getByText("Correction")).toBeTruthy();
    expect(within(table).getByText("Already stored")).toBeTruthy();
    expect(within(table).getByText("BBB+")).toBeTruthy();
    expect(screen.getByText(/3 rows read: 1 new, 1 corrections, 1 already stored\. Nothing is stored yet\./)).toBeTruthy();
    expect(send).toHaveBeenCalledWith(expect.objectContaining({ commit: false, providerId: "acme-pricing", evidenceReference: "acme.csv", csv: expect.stringContaining("SOFR") }), expect.anything());
    expect(onStored).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole("button", { name: "Store 2 observations" }));
    expect(await screen.findByText("2 observations stored from 3 rows")).toBeTruthy();
    expect(send).toHaveBeenLastCalledWith(expect.objectContaining({ commit: true, expectedFileSha256: "ab".repeat(32) }), expect.anything());
    expect(onStored).toHaveBeenCalledTimes(1);
    expect((screen.getByRole("button", { name: "Store observations" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("lists row errors, offers nothing to store, and forgets a checked file when its source is edited", async () => {
    const refused: BondMarketCsvImportResult = { ...preview, accepted: false, newCount: 0, correctionCount: 0, alreadyRetainedCount: 0, warnings: [], previewRows: [],
      errors: [{ row: 3, message: "Value is blank. A missing value is not zero." }, { row: null, message: "2 more problem(s) are not listed." }] };
    const send = vi.fn(async () => refused);
    render(<BondMarketCsvImport send={send} />);
    choose();
    fireEvent.click(screen.getByRole("button", { name: "Check file" }));

    expect(await screen.findByText("Row 3: Value is blank. A missing value is not zero.")).toBeTruthy();
    expect(screen.getByText("2 more problem(s) are not listed.")).toBeTruthy();
    expect(screen.queryByRole("table", { name: "Rows read from the file" })).toBeNull();
    expect((screen.getByRole("button", { name: "Store observations" }) as HTMLButtonElement).disabled).toBe(true);

    send.mockResolvedValueOnce(preview);
    fireEvent.click(screen.getByRole("button", { name: "Check file" }));
    await screen.findByRole("button", { name: "Store 2 observations" });
    fireEvent.change(screen.getByLabelText("Source name"), { target: { value: "Another source" } });
    await waitFor(() => expect(screen.queryByRole("button", { name: "Store 2 observations" })).toBeNull());
    expect(send).toHaveBeenCalledTimes(2);
  });

  it("locks the source fields while a store is in flight and reports a store that fails", async () => {
    let release: (value: BondMarketCsvImportResult) => void = () => undefined;
    const send = vi.fn(async (request: { commit: boolean }) => (request.commit ? new Promise<BondMarketCsvImportResult>((resolve) => { release = resolve; }) : preview));
    render(<BondMarketCsvImport send={send} />);
    choose();
    fireEvent.click(screen.getByRole("button", { name: "Check file" }));
    fireEvent.click(await screen.findByRole("button", { name: "Store 2 observations" }));

    await waitFor(() => expect((screen.getByLabelText("Source name") as HTMLInputElement).disabled).toBe(true));
    release({ ...preview, accepted: false, errors: [{ row: null, message: "This is not the file that was checked. Check it again before storing it." }], previewRows: [] });
    expect(await screen.findByText("This is not the file that was checked. Check it again before storing it.")).toBeTruthy();
    expect((screen.getByLabelText("Source name") as HTMLInputElement).disabled).toBe(false);
    expect((screen.getByRole("button", { name: "Store observations" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("asks for a file and a source before anything is sent", () => {
    const send = vi.fn();
    render(<BondMarketCsvImport send={send} />);
    fireEvent.click(screen.getByRole("button", { name: "Check file" }));
    expect(screen.getByText("Choose a CSV file.")).toBeTruthy();
    expect(send).not.toHaveBeenCalled();
  });
});
