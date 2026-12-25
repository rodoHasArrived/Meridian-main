import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { renderWithRouter } from "@/test/render";
import { PeriodComparisonPanel } from "./period-comparison-panel";
import { normalizePeriodComparison, type PeriodComparison } from "@/lib/api/period-comparison.api";
import { defaultMaterialityPolicyForClass } from "@/lib/reporting-materiality";
import { NavComparisonScreen, fundProfileOptionsFromBooks } from "@/screens/nav-comparison-screen";
import type { LedgerBook } from "@/types";
import { CashLadderPeriodComparison } from "@/screens/cash-ladder-screen.comparison";
import { RunAttributionPeriodComparison } from "@/screens/portfolio-screen.attribution-comparison";
import { NavTrendChart } from "@/components/meridian/nav-trend-chart";
import type { FundNavTrend } from "@/lib/api/period-comparison.api";
import type { ApiRequestOptions } from "@/lib/api";

function trend(points: Array<[string, number]>, notes: string[] = [], exposure?: Array<[number, number]>): FundNavTrend {
  return { fundProfileId: "fund-alpha", subject: "Alpha Fund", currency: "USD", generatedAt: "2026-11-17T12:00:00Z", notes,
    points: points.map(([asOf, nav], index) => {
      const [long, short] = exposure?.[index] ?? [null, null];
      return { asOf, totalNav: String(nav), componentCount: 3,
        longExposure: long === null ? null : String(long), shortExposure: short === null ? null : String(short),
        grossExposure: long === null || short === null ? null : String(long + short), netExposure: long === null || short === null ? null : String(long - short) };
    }) };
}

vi.mock("@/lib/table-workbench", async (load) => ({ ...await load<typeof import("@/lib/table-workbench")>(), loadTableViews: vi.fn(async () => []), saveTableView: vi.fn() }));

function comparison(overrides: Partial<PeriodComparison> = {}): PeriodComparison {
  return normalizePeriodComparison({
    status: "Ready", reason: null, subject: "Alpha Fund", currency: "USD",
    current: { label: "As of Nov 17, 2026", start: null, end: "2026-11-17", isPartial: true },
    baseline: { label: "As of Oct 31, 2026", start: null, end: "2026-10-31", isPartial: false },
    lines: [
      { key: "total", label: "Total NAV", current: 1_450_000, prior: 1_100_000, change: 350_000, percentChange: 31.818181818, isTotal: true },
      { key: "asset-class:Equity", label: "Equity", current: "500.00", prior: "0", change: "500.00", percentChange: null, isTotal: false },
      { key: "breaches", label: "Buckets below the minimum", current: 2, prior: 1, change: 1, percentChange: 100, isTotal: false }
    ],
    notes: ["NAV is rebuilt from the posted ledger as of each date."],
    generatedAt: "2026-11-17T12:00:00Z",
    basis: "Posted ledger",
    ...overrides
  } as Parameters<typeof normalizePeriodComparison>[0]);
}

describe("normalizePeriodComparison", () => {
  it("keeps amounts as decimal text and rejects malformed responses", () => {
    expect(comparison().lines[0]).toMatchObject({ current: "1450000", prior: "1100000", change: "350000", percentChange: "31.818181818", isTotal: true });
    expect(() => normalizePeriodComparison({ status: "Weird" } as never)).toThrow(/not a recognised/);
    expect(() => normalizePeriodComparison({ ...comparison(), lines: [{ key: "x", label: "X", current: "1,000", prior: 0, change: 0, percentChange: null }] } as never)).toThrow(/invalid current/);
  });
});

describe("PeriodComparisonPanel", () => {
  it("shows both windows, flags material variances, keeps counts whole and lists the notes", () => {
    renderWithRouter(<PeriodComparisonPanel title="NAV comparison" workbenchId="test-comparison" state={{ loading: false, error: null, result: comparison() }}
      policy={defaultMaterialityPolicyForClass("Portfolio")} currentLabel="Now" countKeys={["breaches"]} />);
    const frame = screen.getByRole("group", { name: "What is compared" });
    expect(frame).toHaveTextContent("ScopeAlpha FundCurrencyUSDBasisPosted ledgerNowAs of Nov 17, 2026 · not finalPriorAs of Oct 31, 2026VarianceNow minus prior");
    const table = screen.getByRole("table", { name: "NAV comparison" });
    const total = within(table).getByRole("row", { name: /Total NAV/ });
    expect(total).toHaveTextContent("1,450,000.00");
    expect(total).toHaveTextContent("31.82%");
    expect(total.querySelector("[data-variance-material]")).not.toBeNull();
    expect(within(table).getByRole("row", { name: /Equity/ })).toHaveTextContent("Not comparable · prior zero");
    const breaches = within(table).getByRole("row", { name: /Buckets below/ });
    expect(breaches).toHaveTextContent("2");
    expect(breaches).not.toHaveTextContent("2.00");
    expect(breaches.querySelector("[data-variance-material]")).toBeNull();
    expect(screen.getByText("NAV is rebuilt from the posted ledger as of each date.")).toBeInTheDocument();
  });

  it("says why when there is nothing to compare, and offers a retry on failure", async () => {
    const { rerender } = renderWithRouter(<PeriodComparisonPanel title="NAV comparison" workbenchId="t" state={{ loading: false, error: null, result: comparison({ status: "Unavailable", reason: "The ledger has no NAV components as of Dec 31, 2025.", lines: [] }) }} />);
    expect(screen.getByText("The ledger has no NAV components as of Dec 31, 2025.")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    const retry = vi.fn();
    rerender(<PeriodComparisonPanel title="NAV comparison" workbenchId="t" state={{ loading: false, error: "Server unavailable", result: null }} onRetry={retry} />);
    await userEvent.setup().click(screen.getByRole("button", { name: "Retry comparison" }));
    expect(retry).toHaveBeenCalledOnce();
  });
});

describe("prior-period surfaces", () => {
  it("NAV loads for the reporting fund and the chosen prior date", async () => {
    const service = vi.fn(async () => comparison());
    const trendService = vi.fn(async () => trend([["2026-09-30", 1_100_000], ["2026-10-31", 1_250_000], ["2026-11-17", 1_450_000]]));
    renderWithRouter(<NavComparisonScreen defaultFundProfileId="fund-alpha" service={service} trendService={trendService} />, { initialEntries: ["/portfolio/nav?baselineAsOf=2026-09-30"] });
    expect(await screen.findByRole("table", { name: "NAV comparison" })).toBeInTheDocument();
    expect(service).toHaveBeenCalledWith({ fundProfileId: "fund-alpha", baselineAsOf: "2026-09-30T23:59:59.9999999Z" }, expect.objectContaining({ signal: expect.any(AbortSignal) }));
    const trendSection = await screen.findByRole("region", { name: "NAV trend" });
    expect(trendSection).toHaveAttribute("data-chart-table", "nav-trend");
    expect(within(trendSection).getByRole("img", { name: "Ledger NAV from 2026-09-30 to 2026-11-17" })).toBeInTheDocument();
    expect(trendService).toHaveBeenCalledWith({ fundProfileId: "fund-alpha", months: 12 }, expect.anything());
  });

  it("NAV asks for a fund profile when none is known", () => {
    const service = vi.fn();
    const trendService = vi.fn();
    renderWithRouter(<NavComparisonScreen service={service} trendService={trendService} />, { initialEntries: ["/portfolio/nav"] });
    expect(screen.getByText("Choose a fund profile to compare its NAV with a prior date.")).toBeInTheDocument();
    expect(service).not.toHaveBeenCalled();
    expect(trendService).not.toHaveBeenCalled();
  });

  it("NAV offers fund profiles from the ledger books instead of a free-text ID (Phase 1)", async () => {
    const service = vi.fn(async () => comparison());
    const trendService = vi.fn(async () => trend([["2026-10-31", 1_250_000], ["2026-11-17", 1_450_000]]));
    const booksService = vi.fn(async () => [
      { ledgerBookId: "b1", fundProfileId: "alpha-income", displayName: "Alpha Master Book" },
      { ledgerBookId: "b2", fundProfileId: "alpha-income", displayName: "Alpha Tax Book" },
      { ledgerBookId: "b3", fundProfileId: "beta-growth", displayName: "Beta Book" }
    ] as unknown as LedgerBook[]);
    renderWithRouter(<NavComparisonScreen service={service} trendService={trendService} booksService={booksService} />, { initialEntries: ["/portfolio/nav"] });
    const picker = await screen.findByRole("combobox", { name: "Fund profile" });
    await userEvent.click(picker);
    await userEvent.click(await screen.findByRole("option", { name: "Alpha Master Book, Alpha Tax Book · alpha-income" }));
    await waitFor(() => expect(service).toHaveBeenCalledWith(expect.objectContaining({ fundProfileId: "alpha-income" }), expect.anything()));
  });

  const book = (ledgerBookId: string, displayName: string, fundStructureNodeKind = "Entity") =>
    ({ ledgerBookId, displayName, fundStructureNodeKind, fundProfileId: "fund-alpha", baseCurrency: "USD" }) as unknown as LedgerBook;
  const renderMovement = (books: () => Promise<LedgerBook[]>) => renderWithRouter(
    <NavComparisonScreen defaultFundProfileId="fund-alpha" service={async () => comparison()} booksService={books}
      trendService={async () => trend([["2026-10-31", 1_250_000], ["2026-11-17", 1_450_000]])} />, { initialEntries: ["/portfolio/nav"] });

  it("NAV explains the change in the fund's one entity book over the compared dates", async () => {
    renderMovement(async () => [book("b1", "Alpha Book"), book("b2", "Alpha Account Book", "Account")]);
    const section = await screen.findByRole("region", { name: "Why NAV changed" });
    await waitFor(() => expect(within(section).getByLabelText("From the close of")).toHaveValue("2026-10-31"));
    expect(within(section).getByLabelText("To the close of")).toHaveValue("2026-11-17");
    expect(within(section).getByText(/the change in Alpha Book/)).toBeVisible();
    expect(within(section).getByRole("button", { name: "Explain the movement" })).toBeEnabled();
  });

  it.each([
    ["two books", async () => [book("b1", "Alpha Book"), book("b2", "Alpha Tax Book")], /2 ledger books: Alpha Book, Alpha Tax Book/],
    ["no entity book", async () => [book("b1", "Alpha Book", "Account")], /No ledger book owned by a legal entity/],
    ["unreadable books", () => Promise.reject(new Error("offline")), /could not be read/]
  ])("NAV does not guess a book with %s and links to the register", async (_case, books, reason) => {
    renderMovement(books);
    const section = await screen.findByRole("region", { name: "Why NAV changed" });
    expect(await within(section).findByText(reason)).toBeVisible();
    expect(within(section).queryByRole("button", { name: "Explain the movement" })).toBeNull();
    expect(within(section).getByRole("link")).toHaveAttribute("href", "/accounting/capital-accounts");
  });

  it("NAV keeps typed entry when the ledger books cannot be read", async () => {
    renderWithRouter(<NavComparisonScreen service={vi.fn()} trendService={vi.fn()} booksService={() => Promise.reject(new Error("offline"))} />, { initialEntries: ["/portfolio/nav"] });
    expect(await screen.findByPlaceholderText("Fund profile ID")).toBeInTheDocument();
    expect(fundProfileOptionsFromBooks([], "x")).toEqual([]);
  });

  it("the NAV trend needs two dated points and lists its notes", async () => {
    const service = vi.fn(async () => trend([["2026-11-17", 1_450_000]], ["Months before the ledger's first NAV component are left out."]));
    renderWithRouter(<NavTrendChart fundProfileId="fund-alpha" service={service} />);
    expect(await screen.findByText("At least two dates with ledger NAV are needed for a trend.")).toBeInTheDocument();
    expect(screen.getByText("Months before the ledger's first NAV component are left out.")).toBeInTheDocument();
    expect(screen.queryByRole("img")).not.toBeInTheDocument();
  });

  it("the exposure trend draws long, short and gross with a table, and is hidden without securities", async () => {
    const service = vi.fn(async () => trend([["2026-10-31", 1_000], ["2026-11-17", 1_100]], [], [[700, 100], [800, 150]]));
    const { unmount } = renderWithRouter(<NavTrendChart fundProfileId="fund-alpha" service={service} />);
    const section = await screen.findByRole("region", { name: "Exposure trend" });
    expect(section).toHaveAttribute("data-chart-table", "exposure-trend");
    expect(within(section).getByRole("img", { name: "Securities exposure from 2026-10-31 to 2026-11-17" })).toBeInTheDocument();
    expect(within(section).getByRole("table")).toHaveTextContent("950.00");
    unmount();

    const flat = vi.fn(async () => trend([["2026-10-31", 1_000], ["2026-11-17", 1_100]], [], [[0, 0], [0, 0]]));
    renderWithRouter(<NavTrendChart fundProfileId="fund-alpha" service={flat} />);
    expect(await screen.findByRole("img", { name: /Ledger NAV from/ })).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Exposure trend" })).not.toBeInTheDocument();
  });

  it("labels the returned month-ends and latest date, even when the requested window was shortened", async () => {
    const data = trend([["2026-09-30", 100], ["2026-10-31", 200], ["2026-11-17", 300]], [], [[0, 0], [5, 2], [7, 3]]);
    renderWithRouter(<NavTrendChart fundProfileId="fund-alpha" months={12} service={async () => data} />);
    for (const subject of ["Ledger NAV", "Securities exposure"]) {
      expect(await screen.findByRole("heading", { name: `${subject}, 2 prior month-ends and latest as of 2026-11-17` })).toBeVisible();
    }
    expect(screen.getAllByRole("table", { name: /through 2026-11-17, USD/ })).toHaveLength(2);
  });

  it("keeps missing exposure distinct from reported zero without drawing a continuous curve", async () => {
    const data = trend([["2026-10-31", 100], ["2026-11-17", 200]], [], [[10, 0]]);
    data.points[0]!.grossExposure = null;
    renderWithRouter(<NavTrendChart fundProfileId="fund-alpha" service={async () => data} />);
    const section = within(await screen.findByRole("region", { name: "Exposure trend" }));
    expect(section.getByText(/Exposure data is incomplete/)).toBeVisible();
    expect(section.queryByRole("img")).not.toBeInTheDocument();
    expect(section.getByRole("table", { name: /Securities exposure through 2026-11-17, USD/ })).toBeVisible();
    expect(section.getAllByRole("cell").map(cell => cell.textContent)).toEqual([
      "2026-10-31", "10.00", "0.00", "Not available", "10.00",
      "2026-11-17", "Not available", "Not available", "Not available", "Not available"
    ]);
    expect(screen.getByRole("img", { name: /Ledger NAV from/ })).toBeInTheDocument();
  });

  it("shows a reported zero alongside unavailable dates, but hides exposure from older servers", async () => {
    const data = trend([["2026-10-31", 100], ["2026-11-17", 200]]);
    const { rerender } = renderWithRouter(<NavTrendChart fundProfileId="fund-alpha" service={async () => data} />);
    await screen.findByRole("img", { name: /Ledger NAV/ });
    expect(screen.queryByRole("region", { name: "Exposure trend" })).not.toBeInTheDocument();
    const partial = trend([["2026-10-31", 100], ["2026-11-17", 200]], [], [[0, 0]]);
    rerender(<NavTrendChart fundProfileId="fund-alpha" months={2} service={async () => partial} />);
    const section = within(await screen.findByRole("region", { name: "Exposure trend" }));
    expect(section.getAllByText("0.00")).toHaveLength(4);
    expect(section.getAllByText("Not available")).toHaveLength(4);
  });

  it("the NAV trend offers a retry when it fails", async () => {
    const service = vi.fn().mockRejectedValueOnce(new Error("Ledger unavailable")).mockResolvedValue(trend([["2026-10-31", 1], ["2026-11-17", 2]]));
    renderWithRouter(<NavTrendChart fundProfileId="fund-alpha" service={service} />);
    await userEvent.setup().click(await screen.findByRole("button", { name: "Retry NAV trend" }));
    expect(await screen.findByRole("img", { name: /Ledger NAV from 2026-10-31/ })).toBeInTheDocument();
  });

  it("the cash ladder comparison loads only when asked for", async () => {
    const service = vi.fn(async () => comparison({ subject: "Portfolio cash ladder" }));
    renderWithRouter(<CashLadderPeriodComparison scenario="base" minimumCash={250} fundAccountId="acct-1" service={service} />);
    expect(service).not.toHaveBeenCalled();
    await userEvent.setup().click(screen.getByRole("button", { name: "Vs end of last month" }));
    expect(await screen.findByRole("table", { name: "Cash ladder vs end of last month" })).toBeInTheDocument();
    expect(service).toHaveBeenCalledWith({ scenario: "base", minimumCash: 250, fundAccountId: "acct-1" }, expect.anything());
  });

  it("attribution compares the selected run's month with the month before", async () => {
    const service = vi.fn(async () => comparison({ subject: "Period Strategy" }));
    const { rerender } = renderWithRouter(<RunAttributionPeriodComparison runId={null} service={service} />);
    expect(service).not.toHaveBeenCalled();
    rerender(<RunAttributionPeriodComparison runId="run-7" service={service} />);
    expect(await screen.findByRole("table", { name: "P&L by symbol vs prior month" })).toBeInTheDocument();
    expect(service).toHaveBeenCalledWith("run-7", null, expect.anything());
  });

  it("revisits a partial attribution month, shows the returned cutoff, and resets for another run", async () => {
    vi.setSystemTime(new Date(2026, 8, 15, 12));
    try {
      const historical = comparison({
        subject: "Period Strategy",
        current: { label: "Sep 2026 (partial)", start: "2026-09-01", end: "2026-09-12", isPartial: true },
        baseline: { label: "Aug 2026", start: "2026-08-01", end: "2026-08-31", isPartial: false },
        lines: [{ key: "symbol:AAPL", label: "AAPL", current: "20", prior: "10", change: "10", percentChange: "100", isTotal: false }]
      });
      const service = vi.fn(async (_run: string, end?: string | null) => end ? historical : comparison({ subject: "Latest run" }));
      const user = userEvent.setup();
      const { rerender } = renderWithRouter(<RunAttributionPeriodComparison runId="run-7" service={service} />);
      await screen.findByText(/Latest run/);
      await user.click(screen.getByRole("button", { name: "Comparison end date" }));
      await user.click(screen.getByRole("button", { name: "Tuesday, September 15, 2026" }));
      await waitFor(() => expect(service).toHaveBeenCalledWith("run-7", "2026-09-15", expect.objectContaining({ signal: expect.any(AbortSignal) })));
      expect(await screen.findByText(/Requested 2026-09-15; the comparison ends on 2026-09-12/)).toBeInTheDocument();
      expect(screen.getByText(/Sep 2026 \(partial\).*2026-09-12/)).toBeInTheDocument();
      expect(within(screen.getByRole("row", { name: /AAPL/ })).getByText("20.00")).toBeInTheDocument();
      rerender(<RunAttributionPeriodComparison runId="run-8" service={service} />);
      await waitFor(() => expect(service).toHaveBeenLastCalledWith("run-8", null, expect.anything()));
      expect(screen.queryByRole("button", { name: "Use last recorded day" })).not.toBeInTheDocument();
      rerender(<RunAttributionPeriodComparison runId="run-7" service={service} />);
      await user.click(screen.getByRole("button", { name: "Comparison end date" }));
      await user.click(screen.getByRole("button", { name: "Tuesday, September 15, 2026" }));
      await screen.findByText(/Requested 2026-09-15/);
      await user.click(screen.getByRole("button", { name: "Use last recorded day" }));
      await waitFor(() => expect(service).toHaveBeenLastCalledWith("run-7", null, expect.anything()));
    } finally {
      vi.useRealTimers();
    }
  });

  it("does not show a superseded run's delayed attribution", async () => {
    let resolveOld!: (result: PeriodComparison) => void;
    const old = new Promise<PeriodComparison>((resolve) => { resolveOld = resolve; });
    const service = vi.fn((run: string, _end?: string | null, _options?: ApiRequestOptions) =>
      run === "run-old" ? old : Promise.resolve(comparison({ subject: "New run" })));
    const { rerender } = renderWithRouter(<RunAttributionPeriodComparison runId="run-old" service={service} />);
    await waitFor(() => expect(service).toHaveBeenCalled());
    const signal = service.mock.calls[0]?.[2]?.signal as AbortSignal | undefined;
    rerender(<RunAttributionPeriodComparison runId="run-new" service={service} />);
    expect(await screen.findByText(/New run/)).toBeInTheDocument();
    await act(async () => resolveOld(comparison({ subject: "Old run" })));
    expect(screen.queryByText(/Old run/)).not.toBeInTheDocument();
    expect(signal?.aborted).toBe(true);
  });

  it("reports unavailable snapshots and retries a failed comparison without inventing values", async () => {
    const service = vi.fn()
      .mockRejectedValueOnce(new Error("Run service offline"))
      .mockResolvedValue(comparison({ status: "Unavailable", reason: "This run retained summary results only, without daily snapshots.", lines: [] }));
    renderWithRouter(<RunAttributionPeriodComparison runId="summary-run" service={service} />);
    expect(await screen.findByText("Run service offline")).toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole("button", { name: "Retry comparison" }));
    expect(await screen.findByText(/summary results only/)).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "P&L by symbol vs prior month" })).not.toBeInTheDocument();
    expect(service).toHaveBeenLastCalledWith("summary-run", null, expect.anything());
  });
});

describe("NAV review", () => {
  it("leads with ledger change, separates observations and offers only earlier dates", async () => {
    const service = vi.fn(async () => comparison({ notes: ["Source: retained strategy-run journals."] }));
    const history = trend([["2026-09-30", 0], ["2026-10-31", 1250], ["2026-11-17", 1450]]);
    const user = userEvent.setup();
    renderWithRouter(<NavComparisonScreen defaultFundProfileId="fund-alpha" service={service}
      booksService={async () => []} trendService={async () => history}
      headlineService={async () => ({ source: "AccountBalanceSnapshot", interpretationVersion: 1,
        fundProfileId: "fund-alpha", asOf: history.generatedAt, currency: "USD", amount: 0, unavailableReason: null,
        observations: [{ asOfDate: "2026-11-16", accountId: "cash", snapshotId: "snapshot-45", source: "Custodian" }],
        notes: ["1 paper or test account(s) are left out of the totals: PAPER."] })} />);
    const panel = await screen.findByRole("region", { name: "NAV comparison" });
    const chart = screen.getByRole("region", { name: "NAV trend" });
    expect(panel.compareDocumentPosition(chart) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(panel).toHaveTextContent("retained strategy-run journals");
    expect(panel).toHaveTextContent("Current period partial");
    expect(screen.getByRole("region", { name: "Observed account cash and securities" })).toHaveTextContent("0.00 USD");
    expect(screen.getByText("1 paper or test account(s) are left out of the totals: PAPER.")).toBeVisible();
    await user.click(screen.getByText("Account snapshot sources"));
    expect(screen.getByText(/Custodian · Account cash · Snapshot snapshot-45/)).toBeVisible();
    const select = await screen.findByRole("combobox", { name: "Baseline date from NAV history" });
    expect(within(select).queryByRole("option", { name: /Nov 17, 2026/ })).toBeNull();
    expect(within(select).getByRole("option", { name: /Sep 30, 2026/ })).toHaveValue("2026-09-30");
    await user.selectOptions(select, "2026-09-30");
    expect(service).toHaveBeenLastCalledWith({ fundProfileId: "fund-alpha", baselineAsOf: "2026-09-30T23:59:59.9999999Z" }, expect.anything());
    const reveal = screen.getByRole("button", { name: "Show ledger NAV data" });
    reveal.focus();
    await user.keyboard("{Enter}");
    expect(reveal).toHaveAttribute("aria-expanded", "true");
    expect(within(chart).getByRole("table", { name: /Ledger NAV through/ })).toHaveTextContent("2026-09-300.00");
  });

  it("retains periods, source and reason even when comparisons are incompatible", () => {
    const result = comparison({ status: "Incompatible", reason: "Prior date must be earlier.", notes: ["Source: Primary ledger"] });
    renderWithRouter(<PeriodComparisonPanel title="NAV" workbenchId="nav" state={{ result, loading: false, error: null }} />);
    expect(screen.getByText("Incompatible periods")).toBeVisible();
    expect(within(screen.getByRole("group", { name: "What is compared" })).getByText("As of Oct 31, 2026")).toBeVisible();
    expect(screen.getByText("Primary ledger")).toBeVisible();
    expect(screen.getByText("Prior date must be earlier.")).toBeVisible();
    expect(screen.queryByRole("table")).toBeNull();
  });

  it("keeps a zero separate from missing NAV components and partial exposure", async () => {
    const history = trend([["2026-09-30", 0], ["2026-10-31", 0], ["2026-11-17", 100]], [], [[0, 0], [0, 0], [40, 5]]);
    history.points[1]!.componentCount = 0;
    history.points[2]!.netExposure = null;
    renderWithRouter(<NavTrendChart fundProfileId="fund-alpha" service={async () => history} />);
    const table = await screen.findByRole("table", { name: /Ledger NAV through/ });
    expect(table).toHaveTextContent("2026-09-300.00");
    expect(table).toHaveTextContent("2026-10-31Not available");
    expect(screen.getByRole("table", { name: /Securities exposure through/ })).toHaveTextContent("45.00Not available");
    expect(screen.queryByRole("img")).toBeNull();
  });
});
