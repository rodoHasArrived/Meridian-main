import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { Route, Routes, useLocation } from "react-router-dom";
import * as ledgerReportsApi from "@/lib/ledger-reports-api";
import { getPostedPeriodComparison } from "@/lib/posted-period-comparison-api";
import { getLedgerJournalEntryTaxResults } from "@/lib/ledger-tax-results-api";
import { postedExplanationReturnPath, POSTED_EXPLANATION_ACCOUNT_PARAM, POSTED_EXPLANATION_POPULATION_PARAM } from "@/lib/posted-explanation-navigation";
import { TrialBalanceScreen } from "@/screens/trial-balance-screen";
import { JournalEntryDetailScreen } from "@/screens/journal-entry-detail-screen";
import { TestMemoryRouter, renderWithRouter, waitForAsyncEffects } from "@/test/render";
import { postedExplanationFixture, POSTED_EXPLANATION_SCOPE as explanationScope } from "@/test/posted-explanation-fixtures";
import type {
  LedgerPeriod,
  LedgerPeriodPnlSummary,
  LedgerPeriodTrialBalanceLine,
  LedgerPostedJournalEntry
} from "@/types";

vi.mock("@/lib/posted-period-comparison-api", async importOriginal => ({
  ...await importOriginal<typeof import("@/lib/posted-period-comparison-api")>(), getPostedPeriodComparison: vi.fn()
}));
vi.mock("@/lib/ledger-tax-results-api", () => ({ getLedgerJournalEntryTaxResults: vi.fn() }));
vi.mock("@/lib/table-workbench", async importOriginal => ({
  ...await importOriginal<typeof import("@/lib/table-workbench")>(), loadTableViews: vi.fn().mockResolvedValue([])
}));

const DEFAULT_BOOK_ID = vi.hoisted(() => "00000000-0000-0000-0000-0000000000aa");

vi.mock("@/lib/ledger-reports-api", () => ({
  getLedgerBooks: vi.fn().mockResolvedValue([{
    ledgerBookId: DEFAULT_BOOK_ID,
    fundProfileId: "fund-alpha",
    fundStructureNodeId: "00000000-0000-0000-0000-0000000000bb",
    fundStructureNodeKind: "Fund",
    displayName: "Master Fund",
    baseCurrency: "USD",
    createdAt: "2026-01-01T00:00:00Z",
    updatedAt: "2026-01-01T00:00:00Z",
    accountingBasis: "Primary",
    accountingPolicyId: "legacy-v1",
    accountingPolicyVersion: "legacy-v1"
  }]),
  getLedgerPeriods: vi.fn(),
  getLedgerPeriodTrialBalance: vi.fn(),
  getLedgerPeriodPnlSummary: vi.fn(),
  getLedgerPeriodJournalEntries: vi.fn()
}));

const PERIOD_ID = "11111111-1111-1111-1111-111111111111";
const PRIOR_PERIOD_ID = "22222222-2222-2222-2222-222222222222";

function makePeriod(overrides: Partial<LedgerPeriod> = {}): LedgerPeriod {
  return {
    periodId: PERIOD_ID,
    ledgerBookId: DEFAULT_BOOK_ID,
    fiscalYear: 2026,
    periodNo: 7,
    label: "July 2026",
    startDate: "2026-07-01",
    endDate: "2026-07-31",
    status: "HardClosed",
    openedAt: "2026-07-01T00:00:00Z",
    closedAt: "2026-08-02T00:00:00Z",
    version: 1,
    ...overrides
  };
}

const postedLines: LedgerPeriodTrialBalanceLine[] = [
  {
    accountName: "Cash",
    accountType: "Asset",
    symbol: null,
    financialAccountId: "acct-cash",
    debitTotal: 125000,
    creditTotal: 4500,
    balance: 120500,
    entryCount: 12,
    accountingBasis: "Primary",
    sourceJournalEntryId: "je-cash-1"
  },
  {
    accountName: "Apple Inc.",
    accountType: "Asset",
    symbol: "AAPL",
    financialAccountId: "acct-aapl",
    debitTotal: 5000,
    creditTotal: 0,
    balance: 5000,
    entryCount: 3,
    accountingBasis: "Primary"
  },
  {
    accountName: "Financing payable",
    accountType: "Liability",
    symbol: null,
    financialAccountId: "acct-financing",
    debitTotal: 0,
    creditTotal: 500,
    balance: -500,
    entryCount: 2,
    accountingBasis: "Primary"
  }
];

const postedEntries: LedgerPostedJournalEntry[] = [
  {
    journalEntryId: "je-cash-1",
    periodId: PERIOD_ID,
    ledgerBookId: DEFAULT_BOOK_ID,
    timestamp: "2026-07-30T00:00:00Z",
    description: "Cash sweep",
    totalDebits: 500,
    totalCredits: 500,
    isBalanced: true,
    lines: [
      { entryId: "e-1", journalEntryId: "je-cash-1", timestamp: "2026-07-30T00:00:00Z", accountName: "Cash", accountType: "Asset", debit: 500, credit: 0, description: "Sweep in" },
      { entryId: "e-2", journalEntryId: "je-cash-1", timestamp: "2026-07-30T00:00:00Z", accountName: "Suspense", accountType: "Asset", debit: 0, credit: 500, description: "Sweep out" }
    ]
  }
];

function makePnl(): LedgerPeriodPnlSummary {
  return {
    periodId: PERIOD_ID,
    ledgerBookId: DEFAULT_BOOK_ID,
    fiscalYear: 2026,
    periodNo: 7,
    label: "July 2026",
    totalRevenue: 5000,
    totalExpenses: 1800,
    netIncome: 3200,
    periodOnPeriodVariance: null,
    openBreakCount: 0,
    signoffStatus: "SignedOff",
    completedAt: "2026-08-02T00:00:00Z",
    revenueLines: [],
    expenseLines: []
  };
}

/** The posted trial balance for July 2026, as the region is labelled once loaded. */
const POSTED_REGION = "Primary trial balance lines for the posted journal for period July 2026";

function primeHappyPath(lines: LedgerPeriodTrialBalanceLine[] = postedLines) {
  vi.mocked(ledgerReportsApi.getLedgerPeriods).mockResolvedValue([makePeriod()]);
  vi.mocked(ledgerReportsApi.getLedgerPeriodTrialBalance).mockResolvedValue(lines);
  vi.mocked(ledgerReportsApi.getLedgerPeriodPnlSummary).mockResolvedValue(makePnl());
  vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue(postedEntries);
}

/**
 * Renders the screen alongside a probe that publishes the live query string, so a test can assert
 * what a copied or refreshed link would actually carry. Returns a reader rather than a value --
 * the point is what the URL says after the interaction, not at render.
 */
function renderTrialBalanceScreenWithLocation(initialEntry: string): () => string {
  function LocationProbe() {
    return <output data-testid="route-search">{useLocation().search}</output>;
  }

  render(
    <TestMemoryRouter initialEntries={[initialEntry]}>
      <TrialBalanceScreen />
      <LocationProbe />
    </TestMemoryRouter>
  );

  return () => screen.getByTestId("route-search").textContent ?? "";
}

async function renderTrialBalanceScreen(initialEntry = "/accounting/ledger?view=trial-balance") {
  const result = renderWithRouter(<TrialBalanceScreen />, { initialEntries: [initialEntry] });
  await waitForAsyncEffects();
  return result;
}

beforeEach(() => {
  vi.clearAllMocks();
});

describe("TrialBalanceScreen", () => {
  it("renders the posted book even when the accounting workspace payload is absent", async () => {
    // The screen's figures all come from its own /api/ledger/* requests now. It used to blank
    // itself whenever the unrelated aggregate workspace payload was null, which hid a perfectly
    // good posted book during a partial outage of a request it no longer depends on.
    primeHappyPath();
    renderWithRouter(<TrialBalanceScreen />, { initialEntries: ["/accounting/ledger?view=trial-balance"] });
    await waitForAsyncEffects();

    expect(screen.getByRole("heading", { name: "Trial Balance" })).toBeInTheDocument();
    expect(screen.queryByRole("status", { name: "Loading Trial Balance" })).not.toBeInTheDocument();
  });

  it("explains how to start the governed book when no ledger period exists", async () => {
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockResolvedValue([]);
    vi.mocked(ledgerReportsApi.getLedgerPeriodTrialBalance).mockResolvedValue([]);
    vi.mocked(ledgerReportsApi.getLedgerPeriodPnlSummary).mockResolvedValue(makePnl());
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue([]);

    await renderTrialBalanceScreen();

    expect(await screen.findByText(/No ledger periods exist yet/)).toBeInTheDocument();
    expect(screen.getByRole("combobox", { name: "Ledger book" })).toBeEnabled();
    expect(screen.getByRole("combobox", { name: "Period" })).toBeDisabled();
  });

  /**
   * The load-bearing regression for adversarial-program-review-2026-08-25 §1: this screen is
   * what an operator reaches for "Accounting → Trial Balance", and it must read the fund's
   * posted journal rather than a strategy run's simulation ledger.
   */
  it("reads the posted journal, not a strategy run's simulation ledger", async () => {
    primeHappyPath();

    await renderTrialBalanceScreen(`/accounting/ledger?view=trial-balance&periodId=${PERIOD_ID}`);
    await waitForAsyncEffects();

    expect(ledgerReportsApi.getLedgerPeriodTrialBalance).toHaveBeenCalledWith(PERIOD_ID);
    expect(ledgerReportsApi.getLedgerPeriodJournalEntries).toHaveBeenCalledWith(PERIOD_ID);
    // The status row is collapsed above the trial balance. Its one line names only what is not
    // ready, so a ready source is not in it; the breakdown behind Details names the posted
    // journal as the source.
    const confidence = screen.getByRole("region", { name: "Data confidence" });
    expect(within(confidence.querySelector("summary") as HTMLElement).queryByText("Posted journal")).toBeNull();
    expect(within(confidence.querySelector("dl") as HTMLElement).getByText("Posted journal")).toBeInTheDocument();
    expect(confidence.querySelector("details")).not.toHaveAttribute("open");
    expect(screen.getByRole("heading", { name: "Trial balance scope" })).toBeInTheDocument();
    // The structure node the book is scoped to. This asserted the hard-coded "All entities" — an
    // affirmative claim about a book scoped to exactly one node — and then, briefly, the book's
    // fund profile, which names the fund even for an entity-scoped book.
    expect(screen.getByLabelText("Entity / fund / portfolio")).toHaveValue("Fund · 00000000-0000-0000-0000-0000000000bb");
    // The scope card names the book actually in scope, not a fixed "Primary GL": the card asks
    // operators to confirm the book before drill-through, so it must not label another book's
    // balances as the primary one.
    expect(screen.getByRole("combobox", { name: "Ledger book" })).toHaveValue("Master Fund · USD");
    expect(await screen.findByRole("region", { name: POSTED_REGION })).toBeInTheDocument();
    expect(screen.getByRole("row", { name: /Cash Asset\. Primary basis/ })).toBeInTheDocument();
  });

  it("loads the period named in the periodId query param", async () => {
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockResolvedValue([
      makePeriod(),
      makePeriod({ periodId: PRIOR_PERIOD_ID, periodNo: 6, label: "June 2026" })
    ]);
    vi.mocked(ledgerReportsApi.getLedgerPeriodTrialBalance).mockResolvedValue(postedLines);
    vi.mocked(ledgerReportsApi.getLedgerPeriodPnlSummary).mockResolvedValue(makePnl());
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue(postedEntries);

    await renderTrialBalanceScreen(`/accounting/ledger?view=trial-balance&periodId=${PRIOR_PERIOD_ID}`);
    await waitForAsyncEffects();

    expect(ledgerReportsApi.getLedgerPeriodTrialBalance).toHaveBeenCalledWith(PRIOR_PERIOD_ID);
    expect(screen.getByRole("combobox", { name: "Period" })).toHaveValue("June 2026 · Hard closed");
  });

  it("searches periods above their results and loads only the confirmed selection", async () => {
    const user = userEvent.setup();
    primeHappyPath();
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockResolvedValue([
      makePeriod(),
      makePeriod({ periodId: PRIOR_PERIOD_ID, periodNo: 6, label: "June 2026" })
    ]);
    const search = renderTrialBalanceScreenWithLocation(`/accounting/ledger?view=trial-balance&periodId=${PERIOD_ID}`);
    await waitForAsyncEffects();
    const picker = screen.getByRole("combobox", { name: "Period" });
    const results = screen.getByRole("region", { name: POSTED_REGION });
    expect(picker.compareDocumentPosition(results) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    await user.type(picker, "June");
    expect(screen.queryByRole("option", { name: "July 2026 · Hard closed" })).not.toBeInTheDocument();
    expect(ledgerReportsApi.getLedgerPeriodTrialBalance).not.toHaveBeenCalledWith(PRIOR_PERIOD_ID);
    await user.keyboard("{Enter}{Tab}");
    await waitForAsyncEffects();
    expect(picker).toHaveValue("June 2026 · Hard closed");
    expect(ledgerReportsApi.getLedgerPeriodTrialBalance).toHaveBeenCalledWith(PRIOR_PERIOD_ID);
    expect(search()).toContain(PRIOR_PERIOD_ID);
  });

  it("opens a period in a book other than the first, which the periodId alone cannot name", async () => {
    // Periods are scoped to the selected book, and the initial load takes the first book in
    // display order. A link carrying only the period was declined against that book's set and
    // landed silently on its default -- a deep link opening a different period than it named.
    const FEEDER_BOOK_ID = "00000000-0000-0000-0000-0000000000cc";
    const FEEDER_PERIOD_ID = "33333333-3333-3333-3333-333333333333";
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([
      {
        ledgerBookId: "00000000-0000-0000-0000-0000000000aa",
        fundProfileId: "fund-alpha",
        fundStructureNodeId: "00000000-0000-0000-0000-0000000000bb",
        fundStructureNodeKind: "Fund",
        displayName: "Alpha Master Fund",
        baseCurrency: "USD",
        createdAt: "2026-01-01T00:00:00Z",
        updatedAt: "2026-01-01T00:00:00Z",
        accountingBasis: "Primary",
        accountingPolicyId: "legacy-v1",
        accountingPolicyVersion: "legacy-v1"
      },
      {
        ledgerBookId: FEEDER_BOOK_ID,
        fundProfileId: "fund-alpha",
        fundStructureNodeId: "00000000-0000-0000-0000-0000000000bb",
        fundStructureNodeKind: "Fund",
        displayName: "Beta Feeder Fund",
        baseCurrency: "EUR",
        createdAt: "2026-01-01T00:00:00Z",
        updatedAt: "2026-01-01T00:00:00Z",
        accountingBasis: "Primary",
        accountingPolicyId: "legacy-v1",
        accountingPolicyVersion: "legacy-v1"
      }
    ] as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockImplementation((query) =>
      Promise.resolve(query?.ledgerBookId === FEEDER_BOOK_ID
        ? [makePeriod({ periodId: FEEDER_PERIOD_ID, ledgerBookId: FEEDER_BOOK_ID, periodNo: 6, label: "June 2026" })]
        : [makePeriod()]) as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriodTrialBalance).mockResolvedValue(postedLines);
    vi.mocked(ledgerReportsApi.getLedgerPeriodPnlSummary).mockResolvedValue(makePnl());
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue(postedEntries);

    await renderTrialBalanceScreen(
      `/accounting/ledger?view=trial-balance&ledgerBookId=${FEEDER_BOOK_ID}&periodId=${FEEDER_PERIOD_ID}`
    );
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(ledgerReportsApi.getLedgerPeriods).toHaveBeenCalledWith({ ledgerBookId: FEEDER_BOOK_ID });
    expect(ledgerReportsApi.getLedgerPeriodTrialBalance).toHaveBeenCalledWith(FEEDER_PERIOD_ID);
    expect(screen.getByRole("combobox", { name: "Period" })).toHaveValue("June 2026 · Hard closed");
  });

  it("reports the retained closed-summary timestamp instead of claiming none was kept", async () => {
    // The P&L response carries completedAt for every closed period, yet freshness was hard-coded
    // to "Needs review — no as-of timestamp was retained", asserting an evidence gap that is not
    // there on a perfectly good governed summary.
    primeHappyPath();

    await renderTrialBalanceScreen(`/accounting/ledger?view=trial-balance&periodId=${PERIOD_ID}`);
    await waitForAsyncEffects();

    expect(screen.queryByText("No trial-balance as-of timestamp was retained.")).not.toBeInTheDocument();
    expect(screen.getByText("Closed-period summary completion retained with the posted journal.")).toBeInTheDocument();
  });

  it.each(["book", "period"])("withholds the completion time from a different %s", async (scope) => {
    primeHappyPath();
    vi.mocked(ledgerReportsApi.getLedgerPeriodPnlSummary).mockResolvedValue({
      ...makePnl(),
      ...(scope === "book" ? { ledgerBookId: "00000000-0000-0000-0000-0000000000ff" } : { periodId: PRIOR_PERIOD_ID })
    });

    await renderTrialBalanceScreen(`/accounting/ledger?view=trial-balance&periodId=${PERIOD_ID}`);
    await waitForAsyncEffects();

    expect(ledgerReportsApi.getLedgerPeriodPnlSummary).toHaveBeenCalledWith(PERIOD_ID);
    expect(screen.getByText("No trial-balance as-of timestamp was retained.")).toBeInTheDocument();
    expect(screen.queryByText("Closed-period summary completion retained with the posted journal.")).not.toBeInTheDocument();
  });

  it("names the selected book's fund scope rather than claiming every entity", async () => {
    primeHappyPath();

    await renderTrialBalanceScreen(`/accounting/ledger?view=trial-balance&periodId=${PERIOD_ID}`);
    await waitForAsyncEffects();

    // The book is attached to a fund-structure node; "All entities" was an affirmative claim
    // about a book scoped to exactly one.
    // The heading names the node by its kind; the exact node identifier stays in the read-only
    // scope field rather than in the page's reading path.
    expect(screen.getAllByText((_, node) => /^Fund · [^·]*Master Fund · /.test(node?.textContent ?? "")).length)
      .toBeGreaterThan(0);
    expect(screen.queryAllByText((_, node) => (node?.textContent ?? "").includes("00000000-0000-0000-0000-0000000000bb")))
      .toHaveLength(0);
    expect(screen.getByLabelText("Entity / fund / portfolio")).toHaveValue("Fund · 00000000-0000-0000-0000-0000000000bb");
  });

  it("lets a book chosen by hand supersede a deep link whose period request failed", async () => {
    // A failed period request is deliberately not settled: an empty list from an outage says
    // nothing about what the book holds, so the link stays pending and survives a retry. But
    // pending blocked every write-back, so when the operator gave up and picked a book that
    // worked, the screen showed that book under a URL still naming the failing one -- and
    // copying or refreshing the route went straight back to it.
    const MASTER_BOOK_ID = "00000000-0000-0000-0000-0000000000aa";
    const FEEDER_BOOK_ID = "00000000-0000-0000-0000-0000000000cc";
    const FEEDER_PERIOD_ID = "33333333-3333-3333-3333-333333333333";
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([
      {
        ledgerBookId: MASTER_BOOK_ID,
        fundProfileId: "fund-alpha",
        fundStructureNodeId: "00000000-0000-0000-0000-0000000000bb",
        fundStructureNodeKind: "Fund",
        displayName: "Alpha Master Fund",
        baseCurrency: "USD",
        createdAt: "2026-01-01T00:00:00Z",
        updatedAt: "2026-01-01T00:00:00Z",
        accountingBasis: "Primary",
        accountingPolicyId: "legacy-v1",
        accountingPolicyVersion: "legacy-v1"
      },
      {
        ledgerBookId: FEEDER_BOOK_ID,
        fundProfileId: "fund-alpha",
        fundStructureNodeId: "00000000-0000-0000-0000-0000000000dd",
        fundStructureNodeKind: "Fund",
        displayName: "Beta Feeder Fund",
        baseCurrency: "USD",
        createdAt: "2026-01-01T00:00:00Z",
        updatedAt: "2026-01-01T00:00:00Z",
        accountingBasis: "Primary",
        accountingPolicyId: "legacy-v1",
        accountingPolicyVersion: "legacy-v1"
      }
    ] as never);
    // The book the link names is the one that is down.
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockImplementation((query) =>
      (query?.ledgerBookId === FEEDER_BOOK_ID
        ? Promise.reject(new Error("Ledger periods are unavailable."))
        : Promise.resolve([makePeriod()])) as never);
    vi.mocked(ledgerReportsApi.getLedgerPeriodTrialBalance).mockResolvedValue(postedLines);
    vi.mocked(ledgerReportsApi.getLedgerPeriodPnlSummary).mockResolvedValue(makePnl());
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue(postedEntries);

    const search = renderTrialBalanceScreenWithLocation(
      `/accounting/ledger?view=trial-balance&ledgerBookId=${FEEDER_BOOK_ID}&periodId=${FEEDER_PERIOD_ID}`
    );
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    // While the failure stands the bookmark is left alone, so a retry can still honour it.
    expect(search()).toContain(FEEDER_BOOK_ID);
    expect(search()).toContain(FEEDER_PERIOD_ID);

    await userEvent.type(screen.getByRole("combobox", { name: "Ledger book" }), "Alpha Master");
    await userEvent.click(screen.getByRole("option", { name: "Alpha Master Fund · USD" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(screen.getByRole("combobox", { name: "Period" })).toHaveValue("July 2026 · Hard closed");
    expect(search()).toContain(MASTER_BOOK_ID);
    expect(search()).toContain(PERIOD_ID);
    expect(search()).not.toContain(FEEDER_BOOK_ID);
    expect(search()).not.toContain(FEEDER_PERIOD_ID);
  });

  it("follows the book on screen even when its periods failed too", async () => {
    // The narrower case of the same bug: with no book able to answer, waiting on the link's period
    // left the URL naming the book the operator had already moved off. What the route says has to
    // follow what is on screen, so a refresh retries the book being looked at rather than the one
    // abandoned.
    const MASTER_BOOK_ID = "00000000-0000-0000-0000-0000000000aa";
    const FEEDER_BOOK_ID = "00000000-0000-0000-0000-0000000000cc";
    const FEEDER_PERIOD_ID = "33333333-3333-3333-3333-333333333333";
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([
      {
        ledgerBookId: MASTER_BOOK_ID,
        fundProfileId: "fund-alpha",
        fundStructureNodeId: "00000000-0000-0000-0000-0000000000bb",
        fundStructureNodeKind: "Fund",
        displayName: "Alpha Master Fund",
        baseCurrency: "USD",
        createdAt: "2026-01-01T00:00:00Z",
        updatedAt: "2026-01-01T00:00:00Z",
        accountingBasis: "Primary",
        accountingPolicyId: "legacy-v1",
        accountingPolicyVersion: "legacy-v1"
      },
      {
        ledgerBookId: FEEDER_BOOK_ID,
        fundProfileId: "fund-alpha",
        fundStructureNodeId: "00000000-0000-0000-0000-0000000000dd",
        fundStructureNodeKind: "Fund",
        displayName: "Beta Feeder Fund",
        baseCurrency: "USD",
        createdAt: "2026-01-01T00:00:00Z",
        updatedAt: "2026-01-01T00:00:00Z",
        accountingBasis: "Primary",
        accountingPolicyId: "legacy-v1",
        accountingPolicyVersion: "legacy-v1"
      }
    ] as never);
    // Neither book can answer, so nothing ever settles.
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockRejectedValue(new Error("Ledger periods are unavailable."));
    vi.mocked(ledgerReportsApi.getLedgerPeriodTrialBalance).mockResolvedValue(postedLines);
    vi.mocked(ledgerReportsApi.getLedgerPeriodPnlSummary).mockResolvedValue(makePnl());
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue(postedEntries);

    const search = renderTrialBalanceScreenWithLocation(
      `/accounting/ledger?view=trial-balance&ledgerBookId=${FEEDER_BOOK_ID}&periodId=${FEEDER_PERIOD_ID}`
    );
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    await userEvent.type(screen.getByRole("combobox", { name: "Ledger book" }), "Alpha Master");
    await userEvent.click(screen.getByRole("option", { name: "Alpha Master Fund · USD" }));
    await waitForAsyncEffects();
    await waitForAsyncEffects();

    expect(screen.getByRole("combobox", { name: "Ledger book" })).toHaveValue("Alpha Master Fund · USD");
    expect(search()).toContain(MASTER_BOOK_ID);
    expect(search()).not.toContain(FEEDER_BOOK_ID);
    // No book answered, so there is no period to name.
    expect(search()).not.toContain(FEEDER_PERIOD_ID);
  });

  it("accepts a deep link whose GUIDs are upper-case", async () => {
    // GUID text is case-insensitive — the API and .NET Guid treat these as the same ids. Comparing
    // the raw query string exactly rejected a valid link, opened the default scope, and then
    // rewrote the link to that different scope, losing the bookmark to a formatting difference.
    primeHappyPath();

    await renderTrialBalanceScreen(
      `/accounting/ledger?view=trial-balance&ledgerBookId=${"00000000-0000-0000-0000-0000000000AA"}&periodId=${PERIOD_ID.toUpperCase()}`
    );
    await waitForAsyncEffects();

    expect(ledgerReportsApi.getLedgerPeriodTrialBalance).toHaveBeenCalledWith(PERIOD_ID);
    expect(screen.getByRole("combobox", { name: "Period" })).toHaveValue("July 2026 · Hard closed");
  });

  it("switches basis and narrows rows with the account filter", async () => {
    primeHappyPath();
    const user = userEvent.setup();

    await renderTrialBalanceScreen(`/accounting/ledger?view=trial-balance&periodId=${PERIOD_ID}`);

    const filterInput = screen.getByPlaceholderText(/Account name, account id, type, symbol, or security/);
    await user.type(filterInput, "Apple");

    const table = await screen.findByRole("region", { name: POSTED_REGION });
    expect(table).toHaveTextContent("Apple Inc.");
    expect(table).not.toHaveTextContent("Financing payable");
  });

  it("switches to the account hierarchy view and rolls up balances by account type", async () => {
    primeHappyPath();
    const user = userEvent.setup();

    await renderTrialBalanceScreen(`/accounting/ledger?view=trial-balance&periodId=${PERIOD_ID}`);
    await screen.findByRole("region", { name: POSTED_REGION });

    await user.click(screen.getByRole("button", { name: "Hierarchy" }));

    expect(screen.getByRole("tree", { name: "Chart of accounts" })).toBeInTheDocument();
    expect(screen.getByRole("treeitem", { name: /Asset/ })).toBeInTheDocument();
    expect(screen.getByRole("treeitem", { name: /Liability/ })).toBeInTheDocument();
    expect(screen.getByRole("treeitem", { name: /Cash/ })).toBeInTheDocument();
    expect(screen.getByRole("treeitem", { name: /Financing payable/ })).toBeInTheDocument();
  });

  it("links posted journal entries to the Journal Entry Detail route scoped by period", async () => {
    primeHappyPath();

    await renderTrialBalanceScreen(`/accounting/ledger?view=trial-balance&periodId=${PERIOD_ID}`);

    const journalLink = await screen.findByRole("link", { name: "Cash sweep" });
    expect(journalLink).toHaveAttribute(
      "href",
      `/accounting/journal-entries/detail?journalEntryId=je-cash-1&periodId=${PERIOD_ID}`
    );
  });

  it.each(["book", "parent entry"])("withholds the journal link for a mismatched %s", async (mismatch) => {
    primeHappyPath();
    const entry = postedEntries[0];
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue([
      mismatch === "book"
        ? { ...entry, ledgerBookId: "00000000-0000-0000-0000-0000000000ff" }
        : { ...entry, lines: entry.lines.map((line, index) => index === 0 ? { ...line, journalEntryId: "je-other" } : line) }
    ]);

    await renderTrialBalanceScreen(`/accounting/ledger?view=trial-balance&periodId=${PERIOD_ID}`);

    expect(await screen.findByRole("alert")).toHaveTextContent("Journal lineage unavailable");
    expect(screen.queryByRole("link", { name: "Cash sweep" })).not.toBeInTheDocument();
  });

  it("distinguishes unavailable journal lineage from an empty journal", async () => {
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockResolvedValue([makePeriod()]);
    vi.mocked(ledgerReportsApi.getLedgerPeriodTrialBalance).mockResolvedValue(postedLines);
    vi.mocked(ledgerReportsApi.getLedgerPeriodPnlSummary).mockResolvedValue(makePnl());
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockRejectedValue(new Error("offline"));

    await renderTrialBalanceScreen(`/accounting/ledger?view=trial-balance&periodId=${PERIOD_ID}`);
    await waitForAsyncEffects();

    expect(await screen.findByRole("alert")).toHaveTextContent("Journal lineage unavailable");
  });

  it("renders empty trial-balance evidence without a fabricated table", async () => {
    primeHappyPath([]);

    await renderTrialBalanceScreen(`/accounting/ledger?view=trial-balance&periodId=${PERIOD_ID}`);

    expect(await screen.findByText("No posted trial balance lines")).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: POSTED_REGION })).not.toBeInTheDocument();
  });
});

describe("TrialBalanceScreen posted explanation return scope", () => {
  const secondBookId = "00000000-0000-0000-0000-000000000200";
  const secondPeriodId = "00000000-0000-0000-0000-000000000022";
  const octoberPeriodId = "00000000-0000-0000-0000-000000000010";
  const initialRoute = `/accounting/ledger?view=trial-balance&comparison=closing&ledgerBookId=${explanationScope.bookId}&periodId=${explanationScope.periodId}`;

  function pinnedRoute(search = initialRoute.split("?")[1]) {
    const comparison = postedExplanationFixture();
    comparison.accountingBasis = "Gaap";
    return postedExplanationReturnPath(comparison, explanationScope.accountKey, search);
  }

  function renderInvestigation(initialEntry = initialRoute) {
    function LocationProbe() { return <output data-testid="route-search">{useLocation().search}</output>; }
    render(<TestMemoryRouter initialEntries={[initialEntry]}>
      <Routes>
        <Route path="/accounting/ledger" element={<TrialBalanceScreen />} />
        <Route path="/accounting/journal-entries/detail" element={<JournalEntryDetailScreen />} />
      </Routes>
      <LocationProbe />
    </TestMemoryRouter>);
    return () => new URLSearchParams(screen.getByTestId("route-search").textContent ?? "");
  }

  beforeEach(() => {
    vi.mocked(ledgerReportsApi.getLedgerBooks).mockResolvedValue([
      { ledgerBookId: explanationScope.bookId, displayName: "Synthetic investment book" },
      { ledgerBookId: secondBookId, displayName: "Synthetic second book" }
    ].map(book => ({ ...book, fundProfileId: explanationScope.fundProfileId,
      fundStructureNodeId: "00000000-0000-0000-0000-000000000300", fundStructureNodeKind: "Fund",
      baseCurrency: "USD", accountingBasis: "Primary" as const, accountingPolicyId: "synthetic-policy", accountingPolicyVersion: "1",
      createdAt: "2026-01-01T00:00:00Z", updatedAt: "2026-01-01T00:00:00Z" })));
    vi.mocked(ledgerReportsApi.getLedgerPeriods).mockImplementation(async query => query?.ledgerBookId === secondBookId
      ? [makePeriod({ ledgerBookId: secondBookId, periodId: secondPeriodId, label: "Second December 2026", periodNo: 12,
        startDate: "2026-12-01", endDate: "2026-12-31", status: "Open" })]
      : [makePeriod({ ledgerBookId: explanationScope.bookId, periodId: explanationScope.periodId, label: "December 2026", periodNo: 12,
        startDate: "2026-12-01", endDate: "2026-12-31", status: "Open" }),
      makePeriod({ ledgerBookId: explanationScope.bookId, periodId: explanationScope.baselinePeriodId, label: "November 2026", periodNo: 11,
        startDate: "2026-11-01", endDate: "2026-11-30" }),
      makePeriod({ ledgerBookId: explanationScope.bookId, periodId: octoberPeriodId, label: "October 2026", periodNo: 10,
        startDate: "2026-10-01", endDate: "2026-10-31" })]);
    // Every load defaults back to Primary, including the actual parent remount after journal
    // navigation. GAAP is available but is deliberately not the hook's automatic selection.
    vi.mocked(ledgerReportsApi.getLedgerPeriodTrialBalance).mockResolvedValue([
      { ...postedLines[0], accountingBasis: "Primary" }, { ...postedLines[0], accountingBasis: "Gaap" }
    ]);
    vi.mocked(ledgerReportsApi.getLedgerPeriodPnlSummary).mockResolvedValue(makePnl());
    const source = postedExplanationFixture().explanation!.entries[0];
    vi.mocked(ledgerReportsApi.getLedgerPeriodJournalEntries).mockResolvedValue([{
      journalEntryId: source.journalEntryId, ledgerBookId: explanationScope.bookId, periodId: explanationScope.periodId,
      timestamp: source.recordedAtUtc, description: source.description, totalDebits: 2500, totalCredits: 2500, isBalanced: true, accountingBasis: "Gaap",
      lines: [{ entryId: source.entryId, journalEntryId: source.journalEntryId, timestamp: source.recordedAtUtc,
        accountName: "Cash", accountType: "Asset", debit: 2500, credit: 0, description: source.description },
      { entryId: "00000000-0000-0000-0000-000000001199", journalEntryId: source.journalEntryId, timestamp: source.recordedAtUtc,
        accountName: "Coupon income", accountType: "Revenue", debit: 0, credit: 2500, description: source.description }]
    }]);
    vi.mocked(getLedgerJournalEntryTaxResults).mockImplementation(async request => ({
      ...request, functionalCurrency: "USD", evaluatedAt: explanationScope.asOf, evidenceState: "Available",
      message: "Synthetic coupon posting has no disposal tax result.", disposals: []
    }));
    vi.mocked(getPostedPeriodComparison).mockImplementation(async query => {
      const result = postedExplanationFixture();
      result.ledgerBookId = query.bookId;
      result.accountingBasis = query.accountingBasis ?? "Primary";
      result.current.periodId = query.periodId;
      if (query.dimensions?.dimensionEntityId) result.dimensions = { entityId: query.dimensions.dimensionEntityId };
      if (query.periodId === explanationScope.baselinePeriodId) {
        result.current.label = "November 2026";
        result.baseline!.periodId = octoberPeriodId;
        result.baseline!.label = "October 2026";
      }
      if (!query.explainAccountKey) delete result.explanation;
      return result;
    });
  });

  it("restores the selected GAAP basis through the actual parent → journal → parent workflow", async () => {
    const search = renderInvestigation();
    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: /^GAAP basis/ }));
    await user.click(await screen.findByRole("button", { name: "Explain change for Cash" }));
    await screen.findByLabelText("Exact balance bridge");
    await user.click(screen.getAllByRole("link", { name: "Open journal and amount proof" })[0]);
    await screen.findByRole("heading", { name: "Synthetic coupon receipts" });
    expect(screen.getByText(/Journal proof evaluates currently retained evidence separately/)).toBeInTheDocument();
    vi.mocked(getPostedPeriodComparison).mockClear();
    await user.click(screen.getByRole("link", { name: "Return to posted change" }));

    await screen.findByLabelText("Exact balance bridge");
    expect(screen.getByRole("button", { name: /^GAAP basis/ })).toHaveAttribute("aria-pressed", "true");
    expect(screen.queryByText(/does not match the selected Primary basis/)).not.toBeInTheDocument();
    expect(Object.fromEntries(search())).toMatchObject({ ledgerBookId: explanationScope.bookId, periodId: explanationScope.periodId,
      baselinePeriodId: explanationScope.baselinePeriodId, asOf: explanationScope.asOf, accountingBasis: "Gaap",
      [POSTED_EXPLANATION_ACCOUNT_PARAM]: explanationScope.accountKey, [POSTED_EXPLANATION_POPULATION_PARAM]: explanationScope.populationHash });
    expect(getPostedPeriodComparison).toHaveBeenCalled();
    for (const [query] of vi.mocked(getPostedPeriodComparison).mock.calls) {
      expect(query).toMatchObject({ bookId: explanationScope.bookId, periodId: explanationScope.periodId,
        baselinePeriodId: explanationScope.baselinePeriodId, asOf: explanationScope.asOf, accountingBasis: "Gaap", measure: "ClosingBalances" });
    }
    expect(vi.mocked(getPostedPeriodComparison).mock.calls.some(([query]) => query.explainAccountKey === explanationScope.accountKey
      && query.expectedPopulationHash === explanationScope.populationHash)).toBe(true);
  });

  it("starts a new investigation when the operator explicitly changes the returned accounting basis", async () => {
    // A previous account deep link must not fight the retained explanation's GAAP basis.
    const search = renderInvestigation(`${pinnedRoute()}&accountRow=old-linked-account&accountBasis=Primary&accountBook=${explanationScope.bookId}&accountPeriod=${explanationScope.periodId}`);
    await screen.findByLabelText("Exact balance bridge");
    vi.mocked(getPostedPeriodComparison).mockClear();
    await userEvent.click(screen.getByRole("button", { name: /^Primary basis/ }));
    await screen.findByRole("button", { name: "Explain change for Cash" });

    expect(screen.getByRole("button", { name: /^Primary basis/ })).toHaveAttribute("aria-pressed", "true");
    expect(screen.queryByLabelText("Exact balance bridge")).not.toBeInTheDocument();
    expect(search().has(POSTED_EXPLANATION_ACCOUNT_PARAM)).toBe(false);
    expect(search().has(POSTED_EXPLANATION_POPULATION_PARAM)).toBe(false);
    expect(search().has("accountingBasis")).toBe(false);
    expect(search().has("accountBasis")).toBe(false);
    expect(search().get("asOf")).toBe(explanationScope.asOf);
    expect(search().get("baselinePeriodId")).toBe(explanationScope.baselinePeriodId);
    expect(getPostedPeriodComparison).toHaveBeenCalled();
    for (const [query] of vi.mocked(getPostedPeriodComparison).mock.calls) {
      expect(query.accountingBasis).toBe("Primary");
      expect(query.explainAccountKey).toBeUndefined();
      expect(query.expectedPopulationHash).toBeUndefined();
    }
  });

  it.each(["Period", "Ledger book"] as const)("clears the old investigation and baseline when the operator changes %s", async control => {
    const search = renderInvestigation(pinnedRoute(`${initialRoute.split("?")[1]}&dimensionEntityId=synthetic-entity`));
    await screen.findByLabelText("Exact balance bridge");
    vi.mocked(getPostedPeriodComparison).mockClear();
    const user = userEvent.setup();
    await user.type(screen.getByRole("combobox", { name: control }), control === "Period" ? "November" : "Synthetic second");
    await user.click(within(screen.getByRole("listbox", { name: control })).getByRole("option", {
      name: control === "Period" ? "November 2026 · Hard closed" : "Synthetic second book · USD"
    }));
    const nextPeriodId = control === "Period" ? explanationScope.baselinePeriodId : secondPeriodId;
    const nextBookId = control === "Period" ? explanationScope.bookId : secondBookId;
    await waitFor(() => expect(search().get("periodId")).toBe(nextPeriodId));
    await waitFor(() => expect(vi.mocked(getPostedPeriodComparison).mock.lastCall?.[0]).toMatchObject({
      bookId: nextBookId, periodId: nextPeriodId, baselinePeriodId: ""
    }));
    expect(search().get("ledgerBookId")).toBe(nextBookId);
    expect(search().has("baselinePeriodId")).toBe(false);
    expect(search().has("accountingBasis")).toBe(false);
    expect(search().has(POSTED_EXPLANATION_ACCOUNT_PARAM)).toBe(false);
    expect(search().has(POSTED_EXPLANATION_POPULATION_PARAM)).toBe(false);
    expect(search().get("asOf")).toBe(explanationScope.asOf);
    expect(search().get("dimensionEntityId")).toBe("synthetic-entity");
    expect(screen.queryByLabelText("Exact balance bridge")).not.toBeInTheDocument();
    expect(screen.queryByText("Selected baseline unavailable in this book")).not.toBeInTheDocument();
    for (const [query] of vi.mocked(getPostedPeriodComparison).mock.calls) {
      expect(query.explainAccountKey).toBeUndefined();
      expect(query.expectedPopulationHash).toBeUndefined();
      expect(query.baselinePeriodId).toBe("");
      expect(query.dimensions).toMatchObject({ dimensionEntityId: "synthetic-entity" });
    }
  });

  it("retains the stale-population guard when the operator clicks the already selected basis", async () => {
    const changed = postedExplanationFixture();
    changed.accountingBasis = "Gaap";
    changed.populationHash = "d".repeat(64);
    delete changed.explanation;
    vi.mocked(getPostedPeriodComparison).mockResolvedValue(changed);
    const search = renderInvestigation(pinnedRoute());
    await screen.findByText("Posted population changed");
    vi.mocked(getPostedPeriodComparison).mockClear();
    await userEvent.click(screen.getByRole("button", { name: /^GAAP basis/ }));
    expect(screen.getByText("Posted population changed")).toBeInTheDocument();
    expect(search().get(POSTED_EXPLANATION_POPULATION_PARAM)).toBe(explanationScope.populationHash);
    expect(getPostedPeriodComparison).not.toHaveBeenCalled();
    expect(screen.queryByLabelText("Exact balance bridge")).not.toBeInTheDocument();
  });

  it.each([null, "Unsupported"])("keeps a missing or unsupported return basis explicit (%s)", async basis => {
    renderInvestigation(pinnedRoute().replace("&accountingBasis=Gaap", basis ? `&accountingBasis=${basis}` : ""));
    await screen.findByText(basis ? "Comparison unavailable" : "Investigation context unavailable");
    expect(screen.queryByLabelText("Exact balance bridge")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Export analysis JSON" })).not.toBeInTheDocument();
    expect(vi.mocked(getPostedPeriodComparison).mock.calls.every(([query]) => !query.explainAccountKey)).toBe(true);
  });
});
