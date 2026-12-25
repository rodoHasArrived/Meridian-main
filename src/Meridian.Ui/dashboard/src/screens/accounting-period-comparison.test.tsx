import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router-dom";
import { AccountingPeriodComparison } from "./accounting-period-comparison";
import type { PostedPeriodComparison } from "@/lib/posted-period-comparison-api";

function fixture(): PostedPeriodComparison {
  return {
    status: "Ready", reason: null, generatedAt: "2026-11-11T12:00:00Z", asOf: "2026-11-11",
    ledgerBookId: "book-a", fundProfileId: "fund-a", bookName: "Primary book", accountingBasis: "Primary", currency: "USD", accountingPolicyId: "policy-a", accountingPolicyVersion: "1",
    current: { periodId: "period-a", label: "November", periodStart: "2026-11-01", periodEnd: "2026-11-30", rangeStart: "2026-11-01", rangeEnd: "2026-11-11", isPartial: true, status: "Open" },
    baseline: { periodId: "period-b", label: "October", periodStart: "2026-10-01", periodEnd: "2026-10-31", rangeStart: "2026-10-01", rangeEnd: "2026-10-11", isPartial: true, status: "HardClosed" },
    lines: [{ accountKey: "cash", accountName: "Cash", accountType: "Asset", symbol: null, financialAccountId: null, currentDebit: "9007199254740993.12", currentCredit: "0", currentBalance: "9007199254740993.12", priorDebit: "0", priorCredit: "0", priorBalance: "0", change: "9007199254740993.12", percentChange: null, dimensions: null }],
    currentJournalIds: ["journal-a"], baselineJournalIds: [], populationHash: "retained-population-a", dimensions: null
  };
}
const options = [{ id: "period-a", label: "November", statusLabel: "Open" }, { id: "period-b", label: "October", statusLabel: "HardClosed" }];
function Route() { return <output aria-label="Current route">{useLocation().search}</output>; }

it("requests comparisons only when enabled and retains all decimal digits and actual ranges", async () => {
  const service = vi.fn().mockResolvedValue(fixture());
  render(<MemoryRouter initialEntries={["/accounting/ledger?entityId=entity-a"]}><AccountingPeriodComparison bookId="book-a" periodId="period-a" periodOptions={options} service={service} /><Route /></MemoryRouter>);
  expect(service).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole("button", { name: "Vs prior period" }));
  const table = await screen.findByRole("table", { name: "Posted period account comparison" });
  expect(table).toHaveTextContent("9,007,199,254,740,993.12");
  expect(table).toHaveTextContent("Not comparable · prior zero");
  expect(service).toHaveBeenCalledWith(expect.objectContaining({ dimensions: { entityId: "entity-a" } }), expect.objectContaining({ allowDevelopmentFallback: false }));
  expect(screen.getByRole("group", { name: "What is compared" })).toHaveTextContent("ScopePrimary bookCurrencyUSDBasisPrimary basis · posted account movements"
    + "CurrentNovember (2026-11-01 to 2026-11-11) · period to datePriorOctober (2026-10-01 to 2026-10-11) · equivalent elapsed intervalVarianceCurrent minus prior");
  fireEvent.change(screen.getByLabelText("Comparison baseline"), { target: { value: "period-b" } });
  expect(screen.getByLabelText("Current route")).toHaveTextContent("baselinePeriodId=period-b");
  expect(screen.getByLabelText("Current route")).toHaveTextContent("entityId=entity-a");
});

it("shows missing comparisons explicitly rather than substituting zero balances", async () => {
  const service = vi.fn().mockResolvedValue({ ...fixture(), status: "Unavailable", reason: "No completed prior fiscal period.", baseline: null, lines: [] });
  render(<MemoryRouter initialEntries={["/accounting/ledger?comparison=prior"]}><AccountingPeriodComparison bookId="book-a" periodId="period-a" periodOptions={options} service={service} /></MemoryRouter>);
  await screen.findByText("No completed prior fiscal period.");
  expect(screen.queryByRole("table", { name: "Posted period account comparison" })).not.toBeInTheDocument();
});

it("suppresses unsupported scope instead of requesting an unfiltered comparison", async () => {
  const service = vi.fn();
  render(<MemoryRouter initialEntries={["/accounting/ledger?comparison=prior&shareClassId=class-a"]}><AccountingPeriodComparison bookId="book-a" periodId="period-a" periodOptions={options} service={service} /></MemoryRouter>);
  expect(screen.getByText(/Share-class scope is not supported/)).toBeInTheDocument();
  expect(service).not.toHaveBeenCalled();
});

it("does not present the book's basis as the independently selected trial-balance basis", async () => {
  const service = vi.fn().mockResolvedValue(fixture());
  render(<MemoryRouter initialEntries={["/accounting/ledger?comparison=prior"]}><AccountingPeriodComparison bookId="book-a" periodId="period-a" expectedBasis="Tax" periodOptions={options} service={service} /></MemoryRouter>);
  await screen.findByText(/does not match the selected Tax basis/);
  expect(service).toHaveBeenCalledWith(expect.objectContaining({ accountingBasis: "Tax" }), expect.anything());
  expect(screen.queryByRole("table", { name: "Posted period account comparison" })).not.toBeInTheDocument();
});

it("does not issue an unfiltered request for an incomplete External GL dimension pair", () => {
  const service = vi.fn();
  render(<MemoryRouter initialEntries={["/accounting/ledger?comparison=prior&externalGlDimensionKey=department"]}><AccountingPeriodComparison bookId="book-a" periodId="period-a" periodOptions={options} service={service} /></MemoryRouter>);
  expect(screen.getByText(/dimension key and value must both be supplied/)).toBeInTheDocument();
  expect(service).not.toHaveBeenCalled();
});

it("hides previous-book comparison data immediately and ignores delayed responses", async () => {
  let finish!: (value: PostedPeriodComparison) => void;
  const service = vi.fn().mockImplementationOnce(() => new Promise((resolve) => { finish = resolve; })).mockResolvedValue({ ...fixture(), ledgerBookId: "book-b", status: "Unavailable", reason: "Current scope has no prior period.", baseline: null, lines: [] });
  const view = render(<MemoryRouter initialEntries={["/accounting/ledger?comparison=prior"]}><AccountingPeriodComparison bookId="book-a" periodId="period-a" periodOptions={options} service={service} /></MemoryRouter>);
  await waitFor(() => expect(service).toHaveBeenCalledTimes(1));
  view.rerender(<MemoryRouter initialEntries={["/accounting/ledger?comparison=prior"]}><AccountingPeriodComparison bookId="book-b" periodId="period-a" periodOptions={options} service={service} /></MemoryRouter>);
  await screen.findByText("Current scope has no prior period.");
  await act(async () => finish(fixture()));
  expect(screen.queryByText("9,007,199,254,740,993.12")).not.toBeInTheDocument();
  expect(screen.getByText("Current scope has no prior period.")).toBeInTheDocument();
});

function closingFixture(): PostedPeriodComparison {
  const base = fixture();
  return { ...base, measure: "ClosingBalances",
    baseline: { ...base.baseline!, rangeEnd: "2026-10-31", isPartial: false },
    lines: [{ ...base.lines[0], currentBalance: "165.00", priorBalance: "140.00", change: "25.00", percentChange: "17.857" }] };
}

it("asks for closing balances, labels them as balances and keeps its own URL state", async () => {
  const service = vi.fn().mockResolvedValue(closingFixture());
  render(<MemoryRouter initialEntries={["/accounting/ledger?comparison=prior"]}><AccountingPeriodComparison measure="ClosingBalances" bookId="book-a" periodId="period-a" periodOptions={options} service={service} /><Route /></MemoryRouter>);
  // The movement comparison's open state does not open the balance comparison.
  expect(service).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole("button", { name: "Closing balances vs prior close" }));
  expect(screen.getByLabelText("Current route")).toHaveTextContent("comparison=closing");
  const table = await screen.findByRole("table", { name: "Posted closing balance comparison" });
  expect(service).toHaveBeenCalledWith(expect.objectContaining({ measure: "ClosingBalances" }), expect.anything());
  expect(table).toHaveTextContent("Current closing balance · USD");
  expect(table).toHaveTextContent("Prior closing balance · USD");
  expect(table).not.toHaveTextContent("movement");
  const frame = screen.getByRole("group", { name: "What is compared" });
  expect(frame).toHaveTextContent("Primary basis · cumulative closing balances");
  expect(frame).toHaveTextContent("October (2026-10-01 to 2026-10-31) · completed period");
  expect(frame).not.toHaveTextContent("movements");
  expect(screen.getByText(/Balances at 2026-11-11 and 2026-10-31/)).toBeInTheDocument();
  expect(screen.getByText(/Cumulative closing balances/)).toBeInTheDocument();
});

it("never shows movements under a closing-balance heading", async () => {
  // A host that ignores the measure answers with movements; the panel refuses rather than relabels.
  const service = vi.fn().mockResolvedValue({ ...fixture(), measure: undefined });
  render(<MemoryRouter initialEntries={["/accounting/trial-balance?comparison=closing"]}><AccountingPeriodComparison measure="ClosingBalances" bookId="book-a" periodId="period-a" periodOptions={options} service={service} /></MemoryRouter>);
  await screen.findByText(/does not match the requested comparison measure/);
  expect(screen.queryByRole("table", { name: "Posted closing balance comparison" })).not.toBeInTheDocument();
});

it("leaves movement requests unchanged for hosts that predate the measure", async () => {
  const service = vi.fn().mockResolvedValue(fixture());
  render(<MemoryRouter initialEntries={["/accounting/ledger?comparison=prior"]}><AccountingPeriodComparison bookId="book-a" periodId="period-a" periodOptions={options} service={service} /></MemoryRouter>);
  await screen.findByRole("table", { name: "Posted period account comparison" });
  expect(service.mock.calls[0][0]).not.toHaveProperty("measure");
});

it("marks variances past the Accounting materiality threshold and leaves smaller ones plain", async () => {
  const line = fixture().lines[0]!;
  const service = vi.fn().mockResolvedValue({ ...fixture(), lines: [
    { ...line, accountKey: "fees", accountName: "Fees", currentBalance: "-50000.00", priorBalance: "-200000.00", change: "150000.00", percentChange: "75.00" },
    { ...line, accountKey: "cash", accountName: "Cash", currentBalance: "1000.00", priorBalance: "900.00", change: "100.00", percentChange: "11.11" }
  ] });
  render(<MemoryRouter initialEntries={["/accounting/trial-balance?comparison=prior"]}><AccountingPeriodComparison bookId="book-a" periodId="period-a" periodOptions={options} service={service} /></MemoryRouter>);
  const table = await screen.findByRole("table", { name: "Posted period account comparison" });
  const fees = within(table).getByRole("row", { name: /Fees/ });
  expect(fees.querySelector("[data-variance-material]")).not.toBeNull();
  expect(within(fees).getByText("Material")).toHaveAttribute("title", expect.stringMatching(/\$100,000/));
  expect(fees).toHaveTextContent("75.00%");
  expect(within(table).getByRole("row", { name: /Cash/ }).querySelector("[data-variance-material]")).toBeNull();
  expect(screen.getByText(/Variances over \$100,000 are marked Material/)).toBeInTheDocument();
});
