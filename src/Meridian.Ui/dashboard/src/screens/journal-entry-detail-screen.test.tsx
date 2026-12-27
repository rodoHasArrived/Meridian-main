import { Link } from "react-router-dom";
import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import * as api from "@/lib/api";
import * as ledgerReportsApi from "@/lib/ledger-reports-api";
import { getLedgerJournalEntryTaxResults } from "@/lib/ledger-tax-results-api";
import { JournalEntryDetailScreen } from "@/screens/journal-entry-detail-screen";
import { renderWithRouter, waitForAsyncEffects } from "@/test/render";
import type { LedgerJournalLine, ManualJournalEntryDraft, ManualJournalEntryWorkbench } from "@/types";
import { postedComparisonOnlyFixture, POSTED_EXPLANATION_SCOPE as explanationScope } from "@/test/posted-explanation-fixtures";
import { postedExplanationReturnPath, POSTED_EXPLANATION_RETURN_PARAM } from "@/lib/posted-explanation-navigation";

vi.mock("@/lib/ledger-tax-results-api", () => ({ getLedgerJournalEntryTaxResults: vi.fn() }));

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api")>("@/lib/api");
  return {
    ...actual,
    getManualJournalEntryWorkbench: vi.fn(),
    getRunLedgerJournal: vi.fn()
  };
});

vi.mock("@/lib/ledger-reports-api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/ledger-reports-api")>("@/lib/ledger-reports-api");
  return {
    ...actual,
    getLedgerPeriodJournalEntries: vi.fn(),
    getLedgerBooks: vi.fn()
  };
});

const manualDraft: ManualJournalEntryDraft = {
  journalEntryId: "manual-je-1",
  status: "Approved",
  fundProfileId: "fund-alpha",
  ledgerBookId: "book-alpha",
  accountingBasis: "Primary",
  accountingDate: "2026-06-30",
  currency: "USD",
  memo: "Manual close adjustment",
  preparedBy: "browser-user",
  createdAtUtc: "2026-06-30T00:00:00Z",
  updatedAtUtc: "2026-06-30T00:00:00Z",
  version: 1,
  lines: [
    { lineId: "line-1", side: "Debit", amount: 500, currency: "USD", accountPath: "Cash", description: "Sweep in" },
    { lineId: "line-2", side: "Credit", amount: 500, currency: "USD", accountPath: "Suspense", description: "Sweep out" }
  ],
  evidenceLinks: [],
  validationIssues: [],
  evidenceAttachments: [
    {
      attachmentId: "att-1",
      displayName: "Bank statement.pdf",
      evidenceKind: "Statement",
      uri: "https://evidence.example/att-1",
      sourceSystem: "vault",
      addedAtUtc: "2026-06-30T01:00:00Z",
      addedBy: "controller"
    }
  ],
  totalDebits: 500,
  totalCredits: 500,
  imbalance: 0,
  entryType: "General",
  lifecycleTransitions: [
    {
      transitionId: "t1",
      fromStatus: "Draft",
      toStatus: "Approved",
      action: "Approve",
      actor: "controller",
      recordedAtUtc: "2026-06-30T02:00:00Z",
      evidenceLinks: []
    }
  ]
};

const workbench: ManualJournalEntryWorkbench = {
  fundProfileId: "fund-alpha",
  ledgerBookId: "book-alpha",
  loadedAtUtc: "2026-06-30T00:00:00Z",
  ledgerBooks: [],
  chartOfAccounts: [],
  drafts: [manualDraft],
  auditTrail: []
};

const journalLine: LedgerJournalLine = {
  journalEntryId: "je-posted-1",
  timestamp: "2026-06-30T00:00:00Z",
  description: "Cash sweep",
  totalDebits: 500,
  totalCredits: 500,
  lineCount: 2
};

async function renderScreen(initialEntry: string) {
  const result = renderWithRouter(<JournalEntryDetailScreen />, { initialEntries: [initialEntry] });
  await waitForAsyncEffects();
  return result;
}

describe("JournalEntryDetailScreen", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([]);
    vi.mocked(getLedgerJournalEntryTaxResults).mockImplementation(async (scope) => ({
      ...scope, functionalCurrency: "EUR", evaluatedAt: "2026-06-30T00:00:00Z", evidenceState: "Available", message: "No retained disposal for this posting.", disposals: []
    }));
  });

  it("prompts for a journal entry when no id is provided", async () => {
    await renderScreen("/accounting/journal-entries/detail");

    expect(screen.getByText(/Open this page from a trial balance, ledger, or reconciliation row/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open Journal Entries" })).toHaveAttribute("href", "/accounting/journal-entries");
    expect(screen.getByRole("link", { name: "Open Ledger Explorer" })).toHaveAttribute("href", "/accounting/ledger");
  });

  it("fails closed when the governed journal source is unavailable", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockRejectedValueOnce(new Error("offline"));

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=manual-je-1");

    expect(await screen.findByRole("alert")).toHaveTextContent("Source unavailable");
    expect(screen.queryByText("Manual close adjustment")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Retry" })).toBeInTheDocument();
  });

  it("retains the investigation return path and evidence-time distinction when a posted journal is unavailable", async () => {
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockRejectedValueOnce(new Error("offline"));
    const returnPath = postedExplanationReturnPath(postedComparisonOnlyFixture(), explanationScope.accountKey, "?view=trial-balance");
    const query = new URLSearchParams({ journalEntryId: "retained-journal", periodId: explanationScope.periodId,
      ledgerBookId: explanationScope.bookId, [POSTED_EXPLANATION_RETURN_PARAM]: returnPath });
    await renderScreen(`/accounting/journal-entries/detail?${query}`);
    expect(await screen.findByRole("alert")).toHaveTextContent("Source unavailable");
    expect(screen.getByRole("link", { name: "Return to posted change" })).toHaveAttribute("href", returnPath);
    expect(screen.getByText(/Journal proof evaluates currently retained evidence separately/)).toHaveTextContent("Dec 9, 2026, 17:00 UTC");
  });

  it.each(["https://foreign.example/accounting/ledger", "/accounting/journal-entries", "/accounting/ledger?ledgerBookId=another-book"])(
    "does not offer a foreign or unpinned investigation return target: %s", async returnPath => {
      vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockRejectedValueOnce(new Error("offline"));
      const query = new URLSearchParams({ journalEntryId: "retained-journal", periodId: explanationScope.periodId,
        ledgerBookId: explanationScope.bookId, [POSTED_EXPLANATION_RETURN_PARAM]: returnPath });
      await renderScreen(`/accounting/journal-entries/detail?${query}`);
      await screen.findByRole("alert");
      expect(screen.queryByRole("link", { name: "Return to posted change" })).not.toBeInTheDocument();
    }
  );

  it("renders full detail for a manual draft entry", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(workbench);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=manual-je-1&runId=run-42");

    expect(await screen.findByText("Manual close adjustment")).toBeInTheDocument();
    expect(screen.getByText("Approved")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Lines for journal entry manual-je-1" })).toHaveTextContent("Cash");
    expect(screen.getByRole("region", { name: "Lines for journal entry manual-je-1" })).toHaveTextContent("Suspense");
    expect(screen.getByText("Draft → Approved (Approve)")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Bank statement.pdf" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Approval" })).toBeInTheDocument();
    expect(screen.getAllByText("browser-user").length).toBeGreaterThan(0);
    expect(screen.getByRole("heading", { name: "Source lineage" })).toBeInTheDocument();
    expect(screen.getByText("Manual journal workbench")).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Actions" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Reverse" })).toBeDisabled();
    expect(screen.getByRole("link", { name: "Clone" })).toHaveAttribute("href", "/accounting/journal-entries");
    expect(screen.getByRole("link", { name: "Attach evidence" })).toHaveAttribute(
      "href",
      "/reporting/evidence?subjectKind=journal-entry&subjectId=manual-je-1"
    );
    expect(screen.getByRole("button", { name: "Request review" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Export" })).toBeDisabled();
    // Run evidence lives under Strategy now; /accounting/ledger reads the posted book and
    // ignores runId, so these links used to drop operators into the wrong book entirely.
    expect(screen.getByRole("link", { name: "Back to Run Ledger" })).toHaveAttribute(
      "href",
      "/strategy/run-ledger?runId=run-42"
    );
  });

  it("falls back to a summary-only view for a posted entry not in the manual workbench", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(workbench);
    vi.mocked(api.getRunLedgerJournal).mockResolvedValueOnce([journalLine]);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=je-posted-1&runId=run-42");

    expect(await screen.findByText("Summary-only entry")).toBeInTheDocument();
    expect(screen.getByText(/only the run-ledger summary is available/)).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Posting summary" })).toBeInTheDocument();
    expect(screen.getAllByText("≈ 500 (currency unavailable)")).toHaveLength(2);
    expect(screen.queryByText(/\$/)).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open in Run Ledger" })).toHaveAttribute(
      "href",
      "/strategy/run-ledger?runId=run-42"
    );
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("still resolves a run entry when the manual workbench refuses the caller", async () => {
    // A ViewStrategies-only operator is refused by the manual workbench but authorized on the run
    // journal. The workbench's rejection must not decide the screen, or the run's own evidence is
    // reported as an unavailable workbench record to the very operators it is meant for.
    vi.mocked(api.getManualJournalEntryWorkbench).mockRejectedValueOnce(new Error("forbidden"));
    vi.mocked(api.getRunLedgerJournal).mockResolvedValueOnce([journalLine]);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=je-posted-1&runId=run-42");

    expect(await screen.findByText("Summary-only entry")).toBeInTheDocument();
    expect(api.getRunLedgerJournal).toHaveBeenCalledWith("run-42", {}, { allowDevelopmentFallback: false });
    expect(screen.getAllByText("≈ 500 (currency unavailable)")).toHaveLength(2);
    expect(screen.queryByText(/\$/)).not.toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it.each([
    [0.001, "≈ 0.001"], [0, "0"], [1e-7, "≈ 0.0000001"], [1234.56789, "≈ 1,234.56789"]
  ] as const)("preserves %s in a run summary without inventing currency or precision", async (value, expected) => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(workbench);
    vi.mocked(api.getRunLedgerJournal).mockResolvedValueOnce([{ ...journalLine, totalDebits: value, totalCredits: value }]);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=je-posted-1&runId=run-42");

    expect(await screen.findAllByText(`${expected} (currency unavailable)`)).toHaveLength(2);
    expect(screen.queryByText(/\$/)).not.toBeInTheDocument();
  });

  it.each([null, NaN, 1e-29, 100000000000000.02, Number.MAX_SAFE_INTEGER + 1])("withholds an unsupported run total %s without losing a real zero", async (value) => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(workbench);
    vi.mocked(api.getRunLedgerJournal).mockResolvedValueOnce([{ ...journalLine, totalDebits: value, totalCredits: 0 }] as never);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=je-posted-1&runId=run-42");

    expect(screen.getByText("Total debits").parentElement).toHaveTextContent("Not available");
    expect(screen.getByText("Total credits").parentElement).toHaveTextContent("0 (currency unavailable)");
    expect(screen.queryByText(/\$/)).not.toBeInTheDocument();
  });

  it("uses exact decimal strings for large cents and finer units in the run ledger", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(workbench);
    vi.mocked(api.getRunLedgerJournal).mockResolvedValueOnce([{
      ...journalLine,
      totalDebits: Number("9007199254740993.0100"), totalDebitsExact: "9007199254740993.0100",
      totalCredits: 0.001, totalCreditsExact: "0.001"
    }]);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=je-posted-1&runId=run-42");

    expect(screen.getByText("Total debits").parentElement).toHaveTextContent("9,007,199,254,740,993.0100 (currency unavailable)");
    expect(screen.getByText("Total credits").parentElement).toHaveTextContent("0.001 (currency unavailable)");
    expect(screen.queryByText(/\$/)).not.toBeInTheDocument();
    expect(api.getManualJournalEntryWorkbench).toHaveBeenCalledWith({}, { allowDevelopmentFallback: false });
  });

  it.each(["", "$500", "invalid", "501", "5e2", null])("does not fall back to a numeric amount when exact text is invalid (%s)", async exact => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(workbench);
    vi.mocked(api.getRunLedgerJournal).mockResolvedValueOnce([{ ...journalLine, totalDebitsExact: exact }] as never);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=je-posted-1&runId=run-42");

    expect(screen.getByText("Total debits").parentElement).toHaveTextContent("Not available");
    expect(screen.getByText("Total credits").parentElement).toHaveTextContent("≈ 500 (currency unavailable)");
  });

  it("never requests tax results for a new route with the previous book", async () => {
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries)
      .mockResolvedValueOnce([{
        ...journalLine, ledgerBookId: "book-1", periodId: "period-7",
        lines: [{ entryId: "line", journalEntryId: "je-posted-1", debit: 500, credit: 0, accountName: "Cash" }]
      }] as never).mockResolvedValueOnce([]);
    renderWithRouter(<><Link to="?journalEntryId=next&periodId=period-8&ledgerBookId=book-2">Next posting</Link>
      <JournalEntryDetailScreen /></>, { initialEntries: ["/accounting/journal-entries/detail?journalEntryId=je-posted-1&periodId=period-7"] });
    await screen.findByRole("table");
    await waitFor(() => expect(getLedgerJournalEntryTaxResults).toHaveBeenCalledTimes(1));
    fireEvent.click(screen.getByText("Next posting"));
    await screen.findByRole("heading", { name: "Journal entry not found" });
    expect(getLedgerJournalEntryTaxResults).toHaveBeenCalledTimes(1);
    expect(screen.queryByText("Cash sweep")).not.toBeInTheDocument();
  });

  it.each([
    { lines: Array(2).fill({ entryId: "line", journalEntryId: "je-posted-1", debit: 500, credit: 0 }) },
    { lines: [{ entryId: "line", journalEntryId: "je-posted-1", debit: 500, credit: 500 }] },
    { lines: [] }, { lines: null }, { ledgerBookId: null }, { ledgerBookId: "other" }, { periodId: "other" },
    { lines: [{ entryId: "line", journalEntryId: "other", debit: 500, credit: 0 }] }
  ])("withholds incomplete or foreign period detail and tax lookups (%j)", async overrides => {
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValueOnce([{
      ...journalLine, ledgerBookId: "book-1", periodId: "period-7",
      lines: [{ entryId: "line", journalEntryId: "je-posted-1", debit: 500, credit: 0 }], ...overrides
    }] as never);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=je-posted-1&periodId=period-7&ledgerBookId=book-1&runId=run-42");

    expect(await screen.findByRole("alert")).toHaveTextContent("incomplete or does not match");
    expect(screen.queryByText("Cash sweep")).not.toBeInTheDocument();
    expect(screen.queryByText("Posting summary")).not.toBeInTheDocument();
    expect(ledgerReportsApi.getLedgerBooks).not.toHaveBeenCalled();
    expect(getLedgerJournalEntryTaxResults).not.toHaveBeenCalled();
    expect(api.getRunLedgerJournal).not.toHaveBeenCalled();
  });

  it("renders a not-found state when the entry cannot be located anywhere", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(workbench);
    vi.mocked(api.getRunLedgerJournal).mockResolvedValueOnce([]);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=unknown-je&runId=run-42");

    expect(await screen.findByRole("heading", { name: "Journal entry not found" })).toBeInTheDocument();
    expect(screen.getByText(/No matching journal entry was found/)).toBeInTheDocument();
  });

  it("renders a not-found state without a runId and does not call the run ledger fallback", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(workbench);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=unknown-je");

    expect(await screen.findByRole("heading", { name: "Journal entry not found" })).toBeInTheDocument();
    expect(api.getRunLedgerJournal).not.toHaveBeenCalled();
  });
  it("resolves a posted entry through the period journal when the link carries a periodId", async () => {
    // Trial Balance links posted entries by period. Before this the screen only knew the manual
    // workbench and strategy runs, so the fund's own postings always read as "not found".
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(workbench);
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValueOnce([
      {
        journalEntryId: "je-posted-1", periodId: "period-7", ledgerBookId: "book-1",
        timestamp: "2026-06-30T00:00:00Z",
        description: "Posted close entry",
        totalDebits: 500,
        totalCredits: 500,
        isBalanced: true,
        lines: [
          { entryId: "e-1", journalEntryId: "je-posted-1", timestamp: "2026-06-30T00:00:00Z", accountName: "Cash", accountType: "Asset", debit: 500, credit: 0, description: "Sweep in" },
          { entryId: "e-2", journalEntryId: "je-posted-1", timestamp: "2026-06-30T00:00:00Z", accountName: "Suspense", accountType: "Asset", debit: 0, credit: 500, description: "Sweep out" }
        ],
        dimensions: null
      }
    ] as never);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=je-posted-1&periodId=period-7");

    // The period response already carried full posting lines; the drill-through must render them
    // rather than reporting "summary only" over detail it was handed.
    expect(await screen.findByRole("table")).toBeInTheDocument();
    expect(screen.getByText("Sweep in")).toBeInTheDocument();
    expect(screen.queryByText("Summary-only entry")).not.toBeInTheDocument();
    expect(ledgerReportsApi.getLedgerPeriodJournalEntries).toHaveBeenCalledWith("period-7", {}, { allowDevelopmentFallback: false });
    expect(screen.queryByRole("heading", { name: "Journal entry not found" })).not.toBeInTheDocument();
    // The posted journal and a strategy run are different books; a period scope must never
    // fall back to the run ledger.
    expect(api.getRunLedgerJournal).not.toHaveBeenCalled();
  });
  it("shows the order, fill and run a posted entry was recorded from, linking only where a page exists", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(workbench);
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValueOnce([
      {
        journalEntryId: "je-fill-1", periodId: "period-7", ledgerBookId: "book-1", timestamp: "2026-06-30T00:00:00Z", description: "Trade fill", totalDebits: 500, totalCredits: 500, isBalanced: true,
        lines: [
          { entryId: "e-1", journalEntryId: "je-fill-1", timestamp: "2026-06-30T00:00:00Z", accountName: "Securities", accountType: "Asset", debit: 500, credit: 0, description: "Buy AAPL" },
          { entryId: "e-2", journalEntryId: "je-fill-1", timestamp: "2026-06-30T00:00:00Z", accountName: "Cash", accountType: "Asset", debit: 0, credit: 500, description: "Settle" }
        ],
        execution: { orderId: "PO-1", fillId: "6f8b2c1e-0000-4000-8000-000000000001", strategyRunId: "run-7" }
      }
    ] as never);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=je-fill-1&periodId=period-7");

    const lineage = await screen.findByRole("list", { name: "Execution lineage" });
    expect(within(lineage).getByRole("link", { name: "PO-1" })).toHaveAttribute("href", "/trading/orders?orderId=PO-1");
    expect(within(lineage).getByRole("link", { name: "run-7" })).toHaveAttribute("href", "/strategy/run-ledger?runId=run-7");
    // The fill has no page of its own: shown, not linked.
    expect(within(lineage).getByText("6f8b2c1e-0000-4000-8000-000000000001").closest("a")).toBeNull();
    expect(within(lineage).getByText("je-fill-1")).toHaveAttribute("aria-current", "page");
  });

  it("shows no lineage for a posted entry not recorded from an execution", async () => {
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(workbench);
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValueOnce([
      { journalEntryId: "je-close-1", periodId: "period-7", ledgerBookId: "book-1", timestamp: "2026-06-30T00:00:00Z", description: "Close", totalDebits: 1, totalCredits: 1, isBalanced: true,
        lines: [{ entryId: "e-1", journalEntryId: "je-close-1", timestamp: "2026-06-30T00:00:00Z", accountName: "Cash", accountType: "Asset", debit: 1, credit: 0, description: "x" },
          { entryId: "e-2", journalEntryId: "je-close-1", timestamp: "2026-06-30T00:00:00Z", accountName: "Equity", accountType: "Equity", debit: 0, credit: 1, description: "y" }] }
    ] as never);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=je-close-1&periodId=period-7");

    await screen.findByRole("table");
    expect(screen.queryByRole("list", { name: "Execution lineage" })).not.toBeInTheDocument();
  });

  it("renders a posted entry as governed evidence in its book currency", async () => {
    // A posted entry is "full" in the same sense a draft is, but it has no approval workflow,
    // no lifecycle and no attached evidence, and its amounts are in the book's own currency.
    // Deciding those from completeness rendered manual-workflow panels over a governed posting
    // and labelled a EUR book's lines as dollars.
    vi.mocked(api.getManualJournalEntryWorkbench).mockResolvedValueOnce(workbench);
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValueOnce([
      { ledgerBookId: "book-eur", displayName: "Feeder Fund", baseCurrency: "EUR" }
    ] as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValueOnce([
      {
        journalEntryId: "je-posted-1",
        periodId: "period-7",
        ledgerBookId: "book-eur",
        timestamp: "2026-06-30T00:00:00Z",
        description: "Posted close entry",
        totalDebits: 500,
        totalCredits: 500,
        isBalanced: true,
        lines: [
          { entryId: "e-1", journalEntryId: "je-posted-1", timestamp: "2026-06-30T00:00:00Z", accountName: "Cash", accountType: "Asset", debit: 500, credit: 0, description: "Sweep in" }
        ],
        dimensions: null
      }
    ] as never);

    await renderScreen("/accounting/journal-entries/detail?journalEntryId=je-posted-1&periodId=period-7");
    await waitForAsyncEffects();

    expect(await screen.findByText("Posted journal")).toBeInTheDocument();
    expect(screen.queryByText("Manual journal workbench")).not.toBeInTheDocument();
    // No manual workflow behind a posted entry, so none of its panels — and in particular no
    // "Approval pending" that can never resolve.
    expect(screen.queryByRole("heading", { name: "Approval" })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "Lifecycle" })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "Evidence" })).not.toBeInTheDocument();
    expect(screen.queryByText("Approval pending")).not.toBeInTheDocument();
    // Book currency, not dollars.
    await waitFor(() => expect(screen.getByRole("table")).toHaveTextContent("€"));
    expect(screen.getByRole("table")).not.toHaveTextContent("$");
    expect(screen.getByRole("heading", { name: "Disposal tax results" })).toBeInTheDocument();
    await waitFor(() => expect(getLedgerJournalEntryTaxResults).toHaveBeenCalledWith(
      { ledgerBookId: "book-eur", periodId: "period-7", journalEntryId: "je-posted-1" },
      expect.objectContaining({ signal: expect.any(AbortSignal) })
    ));
  });
});
