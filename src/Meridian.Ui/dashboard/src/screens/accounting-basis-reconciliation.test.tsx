import { fireEvent, render, screen, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { AccountingBasisReconciliation, basisReconciliationCandidates } from "./accounting-basis-reconciliation";
import { measurementFixture, settledFixture } from "@/test/ledger-basis-reconciliation-fixtures";
import type { LedgerBook } from "@/types";

function book(id: string, basis: LedgerBook["accountingBasis"], overrides: Partial<LedgerBook> = {}): LedgerBook {
  return { ledgerBookId: id, fundProfileId: "fund-a", fundStructureNodeId: "node-a", fundStructureNodeKind: "Entity",
    displayName: `Fund ${basis}`, baseCurrency: "USD", createdAt: "2026-05-01T00:00:00Z", updatedAt: "2026-05-01T00:00:00Z",
    accountingBasis: basis, accountingPolicyId: "synthetic-policy", accountingPolicyVersion: "v1", ...overrides };
}
const primary = book("book-a", "Primary");
const gaap = book("book-b", "Gaap");
const otherEntity = book("book-c", "Tax", { fundStructureNodeId: "node-b" });

it("offers only other books of the same entity", () => {
  expect(basisReconciliationCandidates(primary, [primary, gaap, otherEntity]).map((candidate) => candidate.ledgerBookId)).toEqual(["book-b"]);
  expect(basisReconciliationCandidates(null, [primary, gaap])).toEqual([]);
});

it("shows both books' basis and the server bridge without computing figures itself", async () => {
  const result = measurementFixture();
  result.lines[1].symbol = "ABC";
  result.lines[1].financialAccountId = "account-A";
  const service = vi.fn().mockResolvedValue(result);
  render(<MemoryRouter><AccountingBasisReconciliation book={primary} books={[primary, gaap, otherEntity]} service={service} /></MemoryRouter>);
  fireEvent.click(screen.getByRole("button", { name: "Compare with another book" }));
  expect(service).not.toHaveBeenCalled();
  fireEvent.change(screen.getByLabelText("Comparison book"), { target: { value: "book-b" } });

  const bridge = await screen.findByRole("table", { name: "Cross-basis statement bridge" });
  expect(service).toHaveBeenCalledWith({ bookId: "book-a", comparisonBookId: "book-b" }, expect.objectContaining({ allowDevelopmentFallback: false }));
  expect(bridge).toHaveTextContent("Primary to GAAP bridge · USD");
  expect(screen.getByText(/regardless of the trial balance period/)).toBeVisible();
  expect(screen.getByRole("table", { name: "Cross-basis account reconciliation" })).toHaveTextContent("Assets:Investments · ABC · account-A");
  const assets = within(bridge).getByRole("row", { name: /Assets/ });
  expect(assets).toHaveTextContent("10.00");
  expect(screen.getByText(/Postings made under: synthetic-policy v1 \(2 journals\)/)).toBeInTheDocument();
  expect(screen.getByText(/Current policy synthetic-policy v2/)).toBeInTheDocument();
  expect(screen.getByText("Every difference attributed")).toBeInTheDocument();
  expect(screen.getByRole("table", { name: "Cross-basis account reconciliation" })).toHaveTextContent("Not posted");
});

async function compare(result: ReturnType<typeof measurementFixture>) {
  render(<MemoryRouter><AccountingBasisReconciliation book={primary} books={[primary, gaap]} service={vi.fn().mockResolvedValue(result)} /></MemoryRouter>);
  fireEvent.click(screen.getByRole("button", { name: "Compare with another book" }));
  fireEvent.change(screen.getByLabelText("Comparison book"), { target: { value: "book-b" } });
  return screen.findByRole("table", { name: "Cross-basis statement bridge" });
}

it("names an event a book's own policy requires but it has not posted, instead of reporting success", async () => {
  await compare(settledFixture("AwaitingPosting"));
  expect(screen.getByText("Postings missing from a book")).toBeInTheDocument();
  expect(screen.getByRole("listitem")).toHaveTextContent("synthetic.fair-value-mark on 2026-06-30: missing from Fund primary. Posted in the other book by journal-3.");
  expect(screen.queryByText("Every difference attributed")).not.toBeInTheDocument();
});

it("asks for confirmation of an event left out of a book's policy, without calling it a missing posting", async () => {
  await compare(settledFixture("NotRecognized"));
  expect(screen.getByText("Every difference attributed")).toBeInTheDocument();
  expect(screen.queryByText("Postings missing from a book")).not.toBeInTheDocument();
  expect(screen.getByRole("table", { name: "Cross-basis account reconciliation" })).toHaveTextContent("Not in declared policy 10.00");
  expect(screen.getByText("Confirm events left out of a book's policy")).toBeInTheDocument();
  expect(screen.getByText(/^synthetic\.fair-value-mark: posted in one book/)).toBeInTheDocument();
});

it("keeps an unexplained residual visible", async () => {
  const result = measurementFixture();
  result.status = "UnexplainedResidual";
  result.reason = "Some differences come from postings without an economic-event identity.";
  result.accountsWithUnexplainedResidual = 1;
  render(<MemoryRouter><AccountingBasisReconciliation book={primary} books={[primary, gaap]} service={vi.fn().mockResolvedValue(result)} /></MemoryRouter>);
  fireEvent.click(screen.getByRole("button", { name: "Compare with another book" }));
  fireEvent.change(screen.getByLabelText("Comparison book"), { target: { value: "book-b" } });
  expect(await screen.findByText("Unexplained residual")).toBeInTheDocument();
  expect(screen.getByText(/1 account\(s\) carry a residual; it is shown, not forced to zero/)).toBeInTheDocument();
});

it("shows no figures for books that cannot be compared", async () => {
  const result = { ...measurementFixture(), status: "Incompatible" as const, reason: "The books keep different functional currencies (USD and EUR).", lines: [], bridge: [], contentHash: null };
  render(<MemoryRouter><AccountingBasisReconciliation book={primary} books={[primary, gaap]} service={vi.fn().mockResolvedValue(result)} /></MemoryRouter>);
  fireEvent.click(screen.getByRole("button", { name: "Compare with another book" }));
  fireEvent.change(screen.getByLabelText("Comparison book"), { target: { value: "book-b" } });
  expect(await screen.findByText("Books not comparable")).toBeInTheDocument();
  expect(screen.queryByRole("table", { name: "Cross-basis statement bridge" })).not.toBeInTheDocument();
});

it("says plainly when the entity keeps only one book", () => {
  const service = vi.fn();
  render(<MemoryRouter><AccountingBasisReconciliation book={primary} books={[primary, otherEntity]} service={service} /></MemoryRouter>);
  fireEvent.click(screen.getByRole("button", { name: "Compare with another book" }));
  expect(screen.getByText(/No other ledger book is kept for this entity/)).toBeInTheDocument();
  expect(service).not.toHaveBeenCalled();
});

it("reports a refused response instead of showing substitute figures", async () => {
  render(<MemoryRouter><AccountingBasisReconciliation book={primary} books={[primary, gaap]} service={vi.fn().mockRejectedValue(new Error("The Assets bridge does not reconcile exactly."))} /></MemoryRouter>);
  fireEvent.click(screen.getByRole("button", { name: "Compare with another book" }));
  fireEvent.change(screen.getByLabelText("Comparison book"), { target: { value: "book-b" } });
  expect(await screen.findByRole("alert")).toHaveTextContent("The Assets bridge does not reconcile exactly.");
  expect(screen.queryByRole("table", { name: "Cross-basis statement bridge" })).not.toBeInTheDocument();
});
