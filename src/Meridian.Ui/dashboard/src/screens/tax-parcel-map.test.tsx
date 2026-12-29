import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { TaxParcelMap, taxParcelGeometry } from "@/screens/tax-parcel-map";
import type { LedgerDisposalTaxParcel, LedgerDisposalTaxResult } from "@/types/ledger-tax-results";

function parcel(overrides: Partial<LedgerDisposalTaxParcel> = {}): LedgerDisposalTaxParcel {
  return { lotId: "lot-1", acquiredDate: "2026-07-20", holdingPeriodStart: "2024-02-29", holdingPeriodDays: 886, holdingPeriodCarried: true,
    character: "ShortTerm", quantity: "2", proceeds: "300", costBasis: "400", economicGainOrLoss: "-100.000000000001", recognizedGainOrLoss: null, deferredLoss: null, ...overrides };
}
function disposal(parcels = [parcel()]): LedgerDisposalTaxResult {
  return { mutationBatchId: "batch", journalEntryId: "journal", saleDate: "2026-08-03", accountName: "Investments", symbol: "AAPL", reliefMethod: "Fifo", policyRevision: "policy-v1", recordedAt: "2026-08-03T12:00:00Z",
    state: "Provisional", stateReason: "Pending replacement evidence", canChange: true, reEvaluationRequired: false, replacementWindowEnd: "2026-09-02", character: "ShortTerm",
    economicGainOrLoss: "-100.000000000001", recognizedGainOrLoss: null, deferredLoss: null, parcels };
}

it("uses retained character and exact decimal labels when a point is activated by keyboard", async () => {
  const { container } = render(<TaxParcelMap disposal={disposal()} currency="EUR" />);
  const point = screen.getByRole("button", { name: /Inspect tax parcel 1: lot-1, Short term, 886 days/ });
  expect(point.querySelector("rect")).toBeInTheDocument();
  expect(point.querySelector("circle")).not.toBeInTheDocument();
  point.focus();
  await userEvent.keyboard(" ");
  const selected = screen.getByRole("region", { name: "Selected retained tax parcel" });
  expect(within(selected).getByText("-100.000000000001 EUR")).toBeVisible();
  expect(within(selected).getAllByText("Missing evidence")).toHaveLength(2);
  expect(within(selected).getByText(/Result: Provisional/)).toBeVisible();
  expect(within(selected).getByText("2026-09-02")).toBeVisible();
  expect((await axe(container)).violations).toEqual([]);
});

it("omits missing, malformed and nonfinite geometry rather than plotting unknown amounts at zero", async () => {
  const parcels = [parcel(), parcel({ lotId: "lot-2", holdingPeriodDays: -1 }), parcel({ lotId: "lot-3", economicGainOrLoss: "NaN" }), parcel({ lotId: "lot-4", economicGainOrLoss: "9".repeat(400) })];
  expect(taxParcelGeometry(parcels, "economicGainOrLoss").map((point) => point.index)).toEqual([0]);
  render(<TaxParcelMap disposal={disposal(parcels)} currency="USD" />);
  await userEvent.selectOptions(screen.getByRole("combobox", { name: "Tax parcel amount metric" }), "recognizedGainOrLoss");
  expect(screen.queryByRole("button", { name: /Inspect tax parcel/ })).not.toBeInTheDocument();
  expect(screen.getByText(/4 parcel\(s\) omitted/)).toBeVisible();
  expect(screen.getByText(/No parcels have a valid retained holding period/)).toBeVisible();
});

it("supports overlapping parcel selection and does not retain a selection after evidence changes", async () => {
  const original = disposal([parcel(), parcel({ lotId: "lot-2" })]);
  const { rerender } = render(<TaxParcelMap disposal={original} currency="USD" />);
  await userEvent.selectOptions(screen.getByRole("combobox", { name: "Inspect retained tax parcel" }), "1");
  expect(within(screen.getByRole("region", { name: "Selected retained tax parcel" })).getByText(/lot-2/)).toBeVisible();
  rerender(<TaxParcelMap disposal={disposal([parcel({ lotId: "new-lot" })])} currency="USD" />);
  expect(screen.queryByRole("region", { name: "Selected retained tax parcel" })).not.toBeInTheDocument();
});
