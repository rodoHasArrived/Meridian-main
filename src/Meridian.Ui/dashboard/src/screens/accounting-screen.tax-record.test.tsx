import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { apiGetJson } from "@/lib/api";
import * as ledger from "@/lib/ledger-reports-api";
import type { LedgerYearTaxPosting, LedgerYearTaxRecord } from "@/types/ledger-year-tax-record";
import { targetBook } from "./accounting-screen.prepare-next-period.test-fixtures";
import { TaxRecordPanel } from "./accounting-screen.tax-record";

vi.mock("@/lib/api", async importOriginal => ({ ...await importOriginal<typeof import("@/lib/api")>(), apiGetJson: vi.fn() }));
vi.mock("@/lib/ledger-reports-api", () => ({ getLedgerBooks: vi.fn(), getLedgerPeriods: vi.fn() }));

const posting: LedgerYearTaxPosting = {
  journalEntryId: "10000000-0000-0000-0000-0000000000a1", periodId: "10000000-0000-0000-0000-0000000000a2", effectiveDate: "2026-07-10",
  description: "ABC dividend", amount: "100.25", selfAttested: false, documents: [{ evidenceId: "doc-1", kind: "Statement", label: "July statement" }]
};

const year = new Date().getUTCFullYear();
const record: LedgerYearTaxRecord = {
  ledgerBookId: targetBook.ledgerBookId, bookName: "Operating book", functionalCurrency: "USD", year, from: `${year}-01-01`, through: `${year}-12-29`,
  evaluatedAt: `${year}-12-29T12:00:00Z`, purpose: "Supports preparation by a tax professional. This is not tax advice.",
  gains: [
    { character: "ShortTerm", proceeds: "350", costBasis: "300", economicGainOrLoss: "50", deferredLoss: "0", recognizedGainOrLoss: "50" },
    { character: "LongTerm", proceeds: "0", costBasis: "0", economicGainOrLoss: "0", deferredLoss: "0", recognizedGainOrLoss: "0" }
  ],
  tieOut: { recordRecognized: "50", ledgerRealized: "50", difference: "0", differences: [] },
  sales: [{
    posting: { ...posting, description: "Sell XYZ", amount: null, documents: [] }, inTotals: false,
    result: {
      mutationBatchId: "batch-1", journalEntryId: posting.journalEntryId, saleDate: "2026-07-10", accountName: "Investments", symbol: "XYZ",
      reliefMethod: "Fifo", policyRevision: null, recordedAt: null, state: "MissingEvidence", stateReason: "Lot evidence is missing.", canChange: true,
      reEvaluationRequired: false, replacementWindowEnd: null, character: null, economicGainOrLoss: null, recognizedGainOrLoss: null, deferredLoss: null, parcels: []
    }
  }],
  income: [{ type: "Dividends", accountName: "Dividend Income", amount: "100.25", postings: [{ ...posting, selfAttested: true }] }],
  expenses: [], openLots: null, gaps: [{ code: "period-open", message: "Accounting periods that are not closed.", count: 2 }],
  limits: ["Covers one ledger book and one calendar year."]
};

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(ledger.getLedgerBooks).mockResolvedValue([targetBook]);
  vi.mocked(apiGetJson).mockResolvedValue(record);
});

async function openPanel() {
  const user = userEvent.setup();
  render(<MemoryRouter><TaxRecordPanel /></MemoryRouter>);
  await user.click(screen.getByRole("button", { name: "Review tax record" }));
  return user;
}

it("shows gains, the ledger check, open items and the purpose statement", async () => {
  await openPanel();
  expect(await screen.findByText(record.purpose)).toBeInTheDocument();
  const gains = screen.getByRole("table", { name: "Realized gains by holding period" });
  expect(within(gains).getByRole("row", { name: /Short term.*350\.00.*300\.00.*50\.00/ })).toBeInTheDocument();
  expect(screen.getByText("Agrees with the ledger")).toBeInTheDocument();
  expect(within(screen.getByRole("region", { name: "Open items" })).getByText(/periods that are not closed/)).toHaveTextContent("(2)");
  expect(apiGetJson).toHaveBeenCalledWith(`/api/ledger/books/${targetBook.ledgerBookId}/tax-record/${year}`, expect.objectContaining({ allowDevelopmentFallback: false }));
});

it("keeps a sale with unknown lots visible and never shows missing amounts as zero", async () => {
  const user = await openPanel();
  await user.click(await screen.findByText("Closed lots (1 sale)"));
  const row = within(screen.getByRole("table", { name: "Closed lots" })).getByRole("row", { name: /XYZ/ });
  expect(row).toHaveTextContent("Not in totals");
  expect(row).toHaveTextContent("Missing evidence");
  expect(row).toHaveTextContent("No source document");
  expect(screen.getByText("Open lots (unavailable)")).toBeInTheDocument();
});

it("shows the document and self-attested label behind an income figure", async () => {
  const user = await openPanel();
  await user.click(await screen.findByText("Dividends"));
  const row = within(screen.getByRole("table", { name: "Dividend Income postings" })).getByRole("row", { name: /ABC dividend/ });
  expect(row).toHaveTextContent("July statement");
  expect(row).toHaveTextContent("Self-attested, not independently reviewed");
  expect(within(row).getByRole("link", { name: "ABC dividend" })).toHaveAttribute("href", expect.stringContaining(posting.journalEntryId));
});

it("lists each journal that differs from the ledger", async () => {
  vi.mocked(apiGetJson).mockResolvedValue({ ...record, tieOut: {
    recordRecognized: "50", ledgerRealized: "75", difference: "-25",
    differences: [{ posting: { ...posting, description: "Manual gain" }, recordRecognized: "0", ledgerRealized: "25", reason: "A realized result was posted without a lot sale." }]
  } });
  await openPanel();
  expect(await screen.findByText("Differs from the ledger by -25.00 USD")).toBeInTheDocument();
  expect(within(screen.getByRole("table", { name: "Differences from the ledger" })).getByText(/without a lot sale/)).toBeInTheDocument();
});

it("refuses a record for another year", async () => {
  vi.mocked(apiGetJson).mockResolvedValue({ ...record, year: year - 1 });
  await openPanel();
  expect(await screen.findByRole("alert")).toHaveTextContent("Tax record unavailable");
  expect(screen.queryByText(record.purpose)).not.toBeInTheDocument();
});
