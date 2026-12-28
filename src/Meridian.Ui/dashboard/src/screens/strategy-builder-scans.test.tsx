import { requestConfirmation } from "@/lib/request-confirmation";
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import {
  deleteStrategyBuilderSavedScan,
  getStrategyBuilderCatalog,
  getStrategyBuilderDefinitions,
  getStrategyBuilderDividends,
  getStrategyBuilderExamples,
  getStrategyBuilderSavedScans,
  getStrategyBuilderScanSymbols,
  runStrategyBuilderPairStatistics,
  runStrategyBuilderSavedScan,
  runStrategyBuilderSignalScan,
  runStrategyBuilderUniverseScan,
  saveStrategyBuilderScan,
  validateStrategyBuilderDefinition
} from "@/lib/api";
import { ApiError } from "@/lib/api-errors";
import type {
  StrategyBuilderBacktestSummary,
  StrategyBuilderPairStatisticsResponse,
  StrategyBuilderSavedScan,
  StrategyBuilderSignalScanResponse,
  StrategyBuilderTradeStatistics,
  StrategyBuilderUniverseScanResponse,
  StrategyBuilderValidation,
  StrategyDefinition
} from "@/types";
import { SAVED_SCAN_FIRST_RUN, SCAN_RUNNING_STATUS, SCAN_SETTINGS_INVALID, SCAN_STALE_TITLE } from "./strategy-builder-screen.copy";
import { StrategyBuilderScreen } from "./strategy-builder-screen";

vi.mock("@/lib/request-confirmation", () => ({ requestConfirmation: vi.fn() }));
vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/strategy-builder.api")>("@/lib/api/strategy-builder.api");
  return {
    deleteStrategyBuilderDefinition: vi.fn(),
    deleteStrategyBuilderDividends: vi.fn(),
    deleteStrategyBuilderSavedScan: vi.fn(),
    getStrategyBuilderCatalog: vi.fn(),
    getStrategyBuilderDefinition: vi.fn(),
    getStrategyBuilderDefinitions: vi.fn(),
    getStrategyBuilderDividendHistory: vi.fn(),
    getStrategyBuilderDividends: vi.fn(),
    getStrategyBuilderExamples: vi.fn(),
    getStrategyBuilderSavedScans: vi.fn(),
    getStrategyBuilderScanSymbols: vi.fn(),
    importStrategyBuilderDividends: vi.fn(),
    readStrategyBuilderSaveConflict: actual.readStrategyBuilderSaveConflict,
    runStrategyBuilderBacktest: vi.fn(),
    runStrategyBuilderCostSensitivity: vi.fn(),
    runStrategyBuilderPairStatistics: vi.fn(),
    runStrategyBuilderSavedScan: vi.fn(),
    runStrategyBuilderSignalScan: vi.fn(),
    runStrategyBuilderSweep: vi.fn(),
    runStrategyBuilderUniverseScan: vi.fn(),
    runStrategyBuilderWalkForward: vi.fn(),
    saveStrategyBuilderDefinition: vi.fn(),
    saveStrategyBuilderScan: vi.fn(),
    searchSecurities: vi.fn(),
    validateStrategyBuilderDefinition: vi.fn()
  };
});

const definition: StrategyDefinition = {
  name: "Pair rotation",
  description: "",
  version: "1",
  instruments: [{ alias: "A", symbol: "AAA", constants: {} }, { alias: "B", symbol: "BBB", constants: {} }],
  parameters: { window: 20, threshold: 1.5 },
  series: [
    { name: "spread", expression: "A.close - B.close" }, { name: "z", expression: "zscore(spread, window)" },
    { name: "mean", expression: "mean(spread, window)" }, { name: "wide", expression: "abs(z)" }
  ],
  baseAllocations: [{ instrument: "A", weight: 0.5 }],
  rules: [{
    name: "rotate", entry: "z > threshold", filters: [], notional: "capacity",
    legs: [{ instrument: "A", side: "Sell", weight: 1 }, { instrument: "B", side: "Buy", weight: 1 }],
    exits: [{ reason: "reverted", when: "z < 0" }],
    entryOrderWorkingDays: 3, cooldownDays: 0, balanceLegs: false,
    entryOrder: { type: "Market", limitOffsetBps: 0 }, exitOrder: { type: "Market", limitOffsetBps: 0 }
  }],
  rebalances: [],
  halts: [],
  data: { maxStaleDays: 3, resetWindowsOnGap: true, requireFreshPrices: false },
  maxOpenTrades: 1,
  allowShort: false,
  // As the editor holds an example written before versions existed.
  expressionSemantics: "builder-v1"
};

const runnable: StrategyBuilderValidation = { isRunnable: true, diagnostics: [] };

const backtestRequest = {
  definition, from: "2024-01-01", to: "2024-12-31", initialCash: 100000, maxParticipationRate: 0.1,
  slippageBasisPoints: 5, commissionPerShare: 0.005, commissionMinimum: 1, corporateActions: "SecurityMaster", useStoredDividends: true
};

function scored(ruleContribution: number, netPnl: number) {
  return {
    parameters: {}, objective: ruleContribution, ruleContribution,
    summary: { netPnl, fillCount: 12, totalCommissions: 18.5, winRate: 0.5 } as StrategyBuilderBacktestSummary,
    tradeStatistics: { closedTrades: 6, winRate: 0.6667, averageReturn: 0.0125 } as StrategyBuilderTradeStatistics
  };
}

const CHANCE_WARNING = "The best of 3 candidates will look good partly by chance. Confirm a candidate on a period the scan did not cover before relying on it.";

const universeResponse: StrategyBuilderUniverseScanResponse = {
  validation: runnable,
  objective: "RuleContribution",
  rows: [
    { label: "CCC / DDD", symbols: { A: "CCC", B: "DDD" }, run: scored(2100, 4200), coverage: 0.763, dataWarnings: 4 },
    { label: "AAA / CCC", symbols: { A: "AAA", B: "CCC" }, run: scored(-300, -250), coverage: 1, dataWarnings: 0 },
    { label: "AAA / DDD", symbols: { A: "AAA", B: "DDD" }, run: { parameters: {}, error: "No stored daily bars for DDD between the chosen dates." }, dataWarnings: 0 }
  ],
  warnings: [CHANCE_WARNING, "1 of 3 candidates could not be run; each row gives its reason."]
};

const signalResponse: StrategyBuilderSignalScanResponse = {
  validation: runnable,
  asOf: "2024-06-28",
  rows: [
    { label: "AAA / BBB", symbols: { A: "AAA", B: "BBB" }, lastBarDate: "2024-06-28", series: { spread: 1.25, z: 2.4, mean: 0.5, wide: 2.4 }, rules: [{ rule: "rotate", state: "Entered", lastSignalDate: "2024-06-28" }] },
    {
      label: "AAA / CCC", symbols: { A: "AAA", B: "CCC" }, lastBarDate: "2024-06-26", series: { spread: 3.5, z: 1.9, mean: 0.5, wide: 1.9 },
      rules: [{ rule: "rotate", state: "Blocked", reason: "max_open_trades", lastSignalDate: "2024-06-26" }]
    },
    { label: "BBB / CCC", symbols: { A: "BBB", B: "CCC" }, lastBarDate: "2024-06-28", series: { spread: 0.1, z: 0.2, mean: 0.5, wide: 0.2 }, rules: [{ rule: "rotate", state: "Quiet" }] },
    { label: "BBB / DDD", symbols: { A: "BBB", B: "DDD" }, error: "No stored daily bars for DDD." }
  ],
  warnings: ["A signal here is the definition's entry condition on the latest stored bar. It is research output, not an order."]
};

const pairResponse: StrategyBuilderPairStatisticsResponse = {
  rows: [
    {
      a: "CCC", b: "DDD", lastDate: "2024-12-31", observations: 250, bothTradedShare: 0.92, spread: 0.1121, spreadMean: 0.0864, spreadStdev: 0.0221,
      spreadZ: 1.17, halfLifeDays: 1.1, returnCorrelation: 0.65, medianDollarVolumeA: 160203.6, medianDollarVolumeB: 49891.5
    },
    { a: "AAA", b: "CCC", lastDate: "2024-12-31", observations: 250, bothTradedShare: 1, spread: 2, spreadMean: 1, spreadStdev: 1, spreadZ: 1, halfLifeDays: null, returnCorrelation: 0.1 },
    { a: "AAA", b: "DDD", observations: 0, error: "No stored daily bars for DDD." }
  ],
  warnings: ["Each figure looks back 250 trading days from the pair's last day."]
};

const savedScan: StrategyBuilderSavedScan = {
  scanId: "ab12cd34", name: "Pair signals", savedAt: "2026-11-30T15:04:00Z", savedBy: "operator",
  scan: { definition, universe: { symbols: ["AAA", "BBB", "CCC"] }, lookbackDays: 250 },
  lastRun: { ranAt: "2026-11-30T16:00:00Z", asOf: "2024-06-27", signals: [{ label: "AAA / CCC", rule: "rotate", state: "Entered" }] }
};

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((yes) => { resolve = yes; });
  return { promise, resolve };
}

function scans() {
  return within(screen.getByTestId("strategy-builder-scans"));
}

/** Loads the example, waits until it is runnable and, unless told otherwise, chooses the backtest window. */
async function openScans(user: ReturnType<typeof userEvent.setup>, options: { dates?: boolean } = {}) {
  render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
  await user.click(await screen.findByRole("button", { name: "Load example: Pair rotation" }));
  await within(screen.getByTestId("strategy-builder-validation")).findByText("Runnable");
  // The previous definition's badge stays visible while the example is being checked.
  const backtest = within(screen.getByTestId("strategy-builder-backtest"));
  await waitFor(() => expect(backtest.getByRole("button", { name: /Run research backtest/ })).toBeEnabled());
  if (options.dates !== false) {
    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-01" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-12-31" } });
  }
}

function typeSymbols(label: string, value: string) {
  fireEvent.change(scans().getByLabelText(label), { target: { value } });
}

beforeEach(() => {
  vi.resetAllMocks();
  window.localStorage.clear();
  vi.mocked(requestConfirmation).mockResolvedValue(true);
  vi.mocked(getStrategyBuilderCatalog).mockResolvedValue({ functions: [], fields: [], variables: [], operators: [] });
  vi.mocked(getStrategyBuilderExamples).mockResolvedValue([{ exampleId: "pair", title: "Pair rotation", summary: "", definition }]);
  vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([]);
  vi.mocked(getStrategyBuilderDividends).mockResolvedValue([]);
  vi.mocked(getStrategyBuilderSavedScans).mockResolvedValue([]);
  vi.mocked(validateStrategyBuilderDefinition).mockResolvedValue(runnable);
});

describe("Strategy Builder scans: universe", () => {
  it("counts candidates, posts the backtest settings with the universe, and ranks the candidates with the best row and the warnings", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderUniverseScan).mockResolvedValue(universeResponse);
    await openScans(user);

    const run = scans().getByRole("button", { name: /Run universe scan/ });
    expect(run).toBeDisabled();
    expect(scans().getByText("List the symbols to scan.")).toBeInTheDocument();

    typeSymbols("Symbols to scan", "aaa, ccc\nddd aaa");
    expect(scans().getByTestId("strategy-builder-scan-universe-count")).toHaveTextContent("3 symbols make 3 candidates: every unordered pair, n(n − 1) / 2.");
    expect(scans().getByTestId("study-plan")).toHaveTextContent("3 candidates of at most 300");
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);

    await waitFor(() => expect(runStrategyBuilderUniverseScan).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderUniverseScan).mock.calls[0][0]).toEqual({
      backtest: backtestRequest, universe: { symbols: ["AAA", "CCC", "DDD"] }, objective: "RuleContribution"
    });

    const results = within(await screen.findByTestId("strategy-builder-universe-scan-results"));
    expect(results.getByTestId("strategy-builder-universe-scan-best")).toHaveTextContent(
      "Best of 3 candidates: CCC / DDD, with Rule contribution of +2,100.00. 1 candidate could not be run; each says why in its row."
    );
    expect(within(results.getByRole("region", { name: "Warnings from the universe scan" })).getByText(CHANCE_WARNING)).toBeInTheDocument();

    const table = results.getByRole("table", { name: "Universe scan candidates" });
    const rows = within(table).getAllByRole("row").slice(1);
    expect(rows).toHaveLength(3);
    const best = within(rows[0]!);
    expect(rows[0]).toHaveClass("bg-success/10");
    expect(within(table).getAllByText("Best")).toHaveLength(1);
    for (const figure of ["CCC / DDD", "A CCC · B DDD", "+2,100.00", "+4,200.00", "6", "66.7%", "+1.25%", "76.3%", "4"]) {
      expect(best.getAllByText(figure).length).toBeGreaterThan(0);
    }
    expect(within(rows[2]!).getByText("No stored daily bars for DDD between the chosen dates.")).toBeInTheDocument();

    // Sortable: by net P&L, lowest first, the losing candidate leads.
    await user.click(within(table).getByRole("button", { name: "Sort by Net P&L" }));
    const header = within(table).getByRole("columnheader", { name: /Net P&L/ });
    if (header.getAttribute("aria-sort") === "descending") await user.click(within(header).getByRole("button"));
    expect(within(within(table).getAllByRole("row")[1]!).getByText("AAA / CCC")).toBeInTheDocument();
  });

  it("writes a candidate's symbols into the definition's instruments without saving, and marks the result stale", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderUniverseScan).mockResolvedValue(universeResponse);
    await openScans(user);
    typeSymbols("Symbols to scan", "AAA CCC DDD");
    const run = scans().getByRole("button", { name: /Run universe scan/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    await user.click(await scans().findByRole("button", { name: "Use these instruments: A CCC · B DDD" }));

    expect(screen.getByLabelText("Instrument 1 symbol")).toHaveValue("CCC");
    expect(screen.getByLabelText("Instrument 2 symbol")).toHaveValue("DDD");
    expect(screen.getByText("Set A to CCC and B to DDD in the definition's instruments. It is not saved yet.")).toBeInTheDocument();
    expect(scans().getByText(SCAN_STALE_TITLE)).toBeInTheDocument();
  });

  it("fills the list with every stored symbol for the backtest window, and holds a list to 300 candidates", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderScanSymbols).mockResolvedValue(["PCG-PA", "PCG-PB"]);
    await openScans(user, { dates: false });
    const fill = scans().getByRole("button", { name: "Use every symbol with stored bars" });
    expect(fill).toBeDisabled();
    expect(scans().getAllByText("Enter the backtest window above first.").length).toBeGreaterThan(0);

    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-01" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-12-31" } });
    await user.click(fill);
    await waitFor(() => expect(getStrategyBuilderScanSymbols).toHaveBeenCalledWith("2024-01-01", "2024-12-31", expect.anything()));
    await waitFor(() => expect(scans().getByLabelText("Symbols to scan")).toHaveValue("PCG-PA, PCG-PB"));
    expect(scans().getByText("Filled with the 2 symbols that have stored daily bars between 2024-01-01 and 2024-12-31.")).toBeInTheDocument();
    expect(scans().getByTestId("strategy-builder-scan-universe-count")).toHaveTextContent("2 symbols make 1 candidate");

    // 26 symbols pair up into 325 candidates: refused here, never sent.
    typeSymbols("Symbols to scan", Array.from({ length: 26 }, (_, index) => `S${index}`).join(" "));
    expect(scans().getByTestId("strategy-builder-scan-universe-count")).toHaveTextContent("325 candidates exceed the limit of 300.");
    expect(scans().getByRole("button", { name: /Run universe scan/ })).toBeDisabled();
    expect(runStrategyBuilderUniverseScan).not.toHaveBeenCalled();
  });

  it("sends explicit candidates keyed by instrument alias, with their labels", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderUniverseScan).mockResolvedValue(universeResponse);
    await openScans(user);
    await user.click(scans().getByRole("radio", { name: /Explicit candidates/ }));
    await user.type(scans().getByLabelText("Candidate 1 label"), "Utilities");
    await user.type(scans().getByLabelText("Candidate 1 symbol for A"), "ccc");
    expect(scans().getByText("Enter a symbol for B.")).toBeInTheDocument();
    expect(scans().getByRole("button", { name: /Run universe scan/ })).toBeDisabled();
    await user.type(scans().getByLabelText("Candidate 1 symbol for B"), "ddd");
    await user.click(scans().getByRole("button", { name: "Add candidate" }));
    await user.type(scans().getByLabelText("Candidate 2 symbol for A"), "aaa");
    await user.type(scans().getByLabelText("Candidate 2 symbol for B"), "ccc");
    await user.click(scans().getByRole("button", { name: "Add candidate" }));
    await user.click(scans().getByRole("button", { name: "Remove candidate 3" }));
    await user.selectOptions(scans().getByLabelText("Rank candidates by"), "NetPnl");

    const run = scans().getByRole("button", { name: /Run universe scan/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    await waitFor(() => expect(runStrategyBuilderUniverseScan).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderUniverseScan).mock.calls[0][0]).toEqual({
      backtest: backtestRequest,
      universe: { candidates: [{ symbols: { A: "CCC", B: "DDD" }, label: "Utilities" }, { symbols: { A: "AAA", B: "CCC" } }] },
      objective: "NetPnl"
    });
  });

  it("marks bad backtest settings, renders a refused scan, and reports a 403 in place", async () => {
    const user = userEvent.setup();
    await openScans(user, { dates: false });
    typeSymbols("Symbols to scan", "AAA BBB");
    const run = scans().getByRole("button", { name: /Run universe scan/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    expect(await scans().findByText(SCAN_SETTINGS_INVALID)).toBeInTheDocument();
    expect(screen.getByText("Choose the first day.")).toBeInTheDocument();
    expect(runStrategyBuilderUniverseScan).not.toHaveBeenCalled();

    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-01" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-12-31" } });
    vi.mocked(runStrategyBuilderUniverseScan).mockResolvedValueOnce({
      validation: { isRunnable: false, diagnostics: [{ severity: "Error", path: "series[0].expression", message: "Unknown name 'q'." }] },
      objective: "RuleContribution", error: "The definition has errors and cannot be run."
    });
    await user.click(run);
    const refused = within(await screen.findByTestId("strategy-builder-universe-scan-results"));
    expect(refused.getByText("The universe scan did not complete")).toBeInTheDocument();
    expect(refused.getByText("The definition has errors and cannot be run.")).toBeInTheDocument();
    expect(refused.getByText("series[0].expression: Unknown name 'q'.")).toBeInTheDocument();
    expect(refused.queryByRole("table")).not.toBeInTheDocument();

    vi.mocked(runStrategyBuilderUniverseScan).mockRejectedValueOnce(new ApiError({ path: "/x", status: 403 }));
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    const denied = await scans().findByText(/cannot save, delete or backtest them/);
    expect(denied.closest("[role=alert]")).toHaveTextContent("The universe scan could not be run");
    expect(screen.queryByTestId("strategy-builder-universe-scan-results")).not.toBeInTheDocument();
  });

  it("holds the other tabs and commands while a scan is in flight and says it can take a while", async () => {
    const user = userEvent.setup();
    const pending = deferred<StrategyBuilderUniverseScanResponse>();
    vi.mocked(runStrategyBuilderUniverseScan).mockReturnValue(pending.promise);
    await openScans(user);
    typeSymbols("Symbols to scan", "AAA BBB");
    const run = scans().getByRole("button", { name: /Run universe scan/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);

    expect(await scans().findByText(SCAN_RUNNING_STATUS)).toBeInTheDocument();
    expect(scans().getByRole("tab", { name: "Signals now" })).toBeDisabled();
    expect(screen.getByRole("button", { name: /Run research backtest/ })).toBeDisabled();
    expect(within(screen.getByTestId("strategy-builder-studies")).getByRole("button", { name: /Run parameter sweep/ })).toBeDisabled();

    pending.resolve(universeResponse);
    await screen.findByTestId("strategy-builder-universe-scan-results");
    expect(scans().getByRole("tab", { name: "Signals now" })).toBeEnabled();
  });
});

describe("Strategy Builder scans: signals now", () => {
  async function runSignalScan(user: ReturnType<typeof userEvent.setup>) {
    await openScans(user, { dates: false });
    await user.click(scans().getByRole("tab", { name: "Signals now" }));
    fireEvent.change(scans().getByLabelText("As of"), { target: { value: "2024-06-28" } });
    typeSymbols("Symbols to scan", "AAA BBB CCC DDD");
    const run = scans().getByRole("button", { name: /Scan for signals/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    await waitFor(() => expect(runStrategyBuilderSignalScan).toHaveBeenCalledTimes(1));
    return run;
  }

  it("defaults to today and 250 days, posts the definition with the universe, and groups candidates by state", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderSignalScan).mockResolvedValue(signalResponse);
    render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
    await user.click(await screen.findByRole("button", { name: "Load example: Pair rotation" }));
    await within(screen.getByTestId("strategy-builder-validation")).findByText("Runnable");
    await user.click(scans().getByRole("tab", { name: "Signals now" }));
    expect(scans().getByLabelText("As of")).toHaveValue(new Date().toISOString().slice(0, 10));
    expect(scans().getByRole("textbox", { name: "Lookback (days)" })).toHaveValue("250");

    fireEvent.change(scans().getByLabelText("As of"), { target: { value: "2024-06-28" } });
    fireEvent.change(scans().getByRole("textbox", { name: "Lookback (days)" }), { target: { value: "4000" } });
    expect(scans().getByText("Enter a whole number of days between 1 and 3660.")).toBeInTheDocument();
    fireEvent.change(scans().getByRole("textbox", { name: "Lookback (days)" }), { target: { value: "120" } });
    typeSymbols("Symbols to scan", "AAA BBB CCC DDD");
    const run = scans().getByRole("button", { name: /Scan for signals/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);

    await waitFor(() => expect(runStrategyBuilderSignalScan).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderSignalScan).mock.calls[0][0]).toEqual({
      definition, universe: { symbols: ["AAA", "BBB", "CCC", "DDD"] }, asOf: "2024-06-28", lookbackDays: 120
    });

    const results = within(await screen.findByTestId("strategy-builder-signal-scan-results"));
    expect(results.getByTestId("strategy-builder-signal-counts")).toHaveTextContent("4 candidates as of 2024-06-28:Entered1Blocked1Quiet1Failed1");
    expect(results.getByText("1 candidate has no bar on the scan date and was evaluated on an earlier day.")).toBeInTheDocument();

    const table = results.getByRole("table", { name: "Signals by candidate" });
    const rows = within(table).getAllByRole("row").slice(1);
    expect(rows.map((row) => within(row).getByRole("rowheader").textContent)).toEqual(["AAA / BBB", "AAA / CCC", "BBB / CCC", "BBB / DDD"]);
    const blocked = within(rows[1]!);
    expect(blocked.getAllByText("Blocked").length).toBeGreaterThan(0);
    expect(blocked.getByText("max_open_trades")).toBeInTheDocument();
    expect(blocked.getByText("Before the scan date")).toBeInTheDocument();
    expect(blocked.getAllByText("2024-06-26").length).toBe(2);
    expect(within(rows[0]!).queryByText("Before the scan date")).not.toBeInTheDocument();
    expect(within(rows[2]!).getByText("no signal in the lookback")).toBeInTheDocument();
    expect(within(rows[3]!).getByText("No stored daily bars for DDD.")).toBeInTheDocument();

    // The first three series are columns; the fourth is offered in the Columns menu.
    const headers = within(table).getAllByRole("columnheader").map((header) => header.textContent);
    expect(headers).toEqual(expect.arrayContaining([expect.stringContaining("spread"), expect.stringContaining("z"), expect.stringContaining("mean")]));
    expect(headers.some((header) => header?.includes("wide"))).toBe(false);
    expect(within(rows[0]!).getByText("2.4")).toBeInTheDocument();
  });

  it("fills stored symbols for the days the scan reads, and saves the scan that ran under a name", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderSignalScan).mockResolvedValue(signalResponse);
    vi.mocked(getStrategyBuilderScanSymbols).mockResolvedValue(["AAA", "BBB"]);
    vi.mocked(saveStrategyBuilderScan).mockResolvedValue({ ...savedScan, name: "Pair signals", lastRun: null });
    await runSignalScan(user);
    await screen.findByTestId("strategy-builder-signal-scan-results");

    await user.click(scans().getByRole("button", { name: "Use every symbol with stored bars" }));
    // 250 calendar days before 2024-06-28.
    await waitFor(() => expect(getStrategyBuilderScanSymbols).toHaveBeenCalledWith("2023-10-22", "2024-06-28", expect.anything()));

    vi.mocked(getStrategyBuilderSavedScans).mockResolvedValue([{ ...savedScan, lastRun: null }]);
    const saveForm = within(scans().getByRole("form", { name: "Save this scan" }));
    await user.type(saveForm.getByLabelText("Name (optional)"), "  Pair signals ");
    await user.click(saveForm.getByRole("button", { name: /Save this scan/ }));
    await waitFor(() => expect(saveStrategyBuilderScan).toHaveBeenCalledTimes(1));
    // What is saved is the scan that produced the result, not the list as edited since.
    expect(vi.mocked(saveStrategyBuilderScan).mock.calls[0][0]).toEqual({
      name: "Pair signals",
      scan: { definition, universe: { symbols: ["AAA", "BBB", "CCC", "DDD"] }, asOf: "2024-06-28", lookbackDays: 250 }
    });
    expect(await saveForm.findByText('Saved as "Pair signals". Run it from Saved scans below to see what changes.')).toBeInTheDocument();
    const saved = within(scans().getByRole("table", { name: "Saved scans" }));
    expect(await saved.findByText("Pair signals")).toBeInTheDocument();
    expect(saved.getByText("Never run")).toBeInTheDocument();
  });

  it("reports a 403 on the scan and on saving, each in place", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderSignalScan).mockRejectedValueOnce(new ApiError({ path: "/x", status: 403 }));
    const run = await runSignalScan(user);
    const denied = await scans().findByText(/cannot save, delete or backtest them/);
    expect(denied.closest("[role=alert]")).toHaveTextContent("The signal scan could not be run");
    expect(scans().queryByRole("form", { name: "Save this scan" })).not.toBeInTheDocument();

    vi.mocked(runStrategyBuilderSignalScan).mockResolvedValue(signalResponse);
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    const saveForm = within(await scans().findByRole("form", { name: "Save this scan" }));
    vi.mocked(saveStrategyBuilderScan).mockRejectedValue(new ApiError({ path: "/x", status: 403 }));
    await user.click(saveForm.getByRole("button", { name: /Save this scan/ }));
    expect(await saveForm.findByRole("alert")).toHaveTextContent(/cannot save, delete or backtest them/);
    expect(vi.mocked(saveStrategyBuilderScan).mock.calls[0][0]).not.toHaveProperty("name");
  });
});

describe("Strategy Builder scans: pair statistics", () => {
  it("defaults to the backtest window, posts the settings, and lists the pairs with a sortable table", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderPairStatistics).mockResolvedValue(pairResponse);
    await openScans(user);
    await user.click(scans().getByRole("tab", { name: "Pair statistics" }));
    expect(scans().getByLabelText("From date")).toHaveValue("2024-01-01");
    expect(scans().getByLabelText("To date")).toHaveValue("2024-12-31");
    expect(scans().getByLabelText("Lookback window (trading days)")).toHaveValue("250");
    expect(scans().getByLabelText("Spread expression")).toHaveValue("log(A.close / B.close)");
    expect(scans().getByRole("checkbox", { name: /Only days both traded/ })).toBeChecked();

    typeSymbols("Symbols to pair up", "aaa ccc ddd");
    expect(scans().getByTestId("strategy-builder-scan-pairs-count")).toHaveTextContent("3 symbols make 3 pairs");
    await user.click(scans().getByRole("button", { name: /Compute pair statistics/ }));
    await waitFor(() => expect(runStrategyBuilderPairStatistics).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderPairStatistics).mock.calls[0][0]).toEqual({
      from: "2024-01-01", to: "2024-12-31", symbols: ["AAA", "CCC", "DDD"], window: 250,
      spreadExpression: "log(A.close / B.close)", requireFreshPrices: true
    });

    const results = within(await screen.findByTestId("strategy-builder-pair-statistics-results"));
    expect(results.getByText("Each figure looks back 250 trading days from the pair's last day.")).toBeInTheDocument();
    const table = results.getByRole("table", { name: "Pair statistics" });
    const rows = within(table).getAllByRole("row").slice(1);
    const first = within(rows[0]!);
    for (const figure of ["CCC", "DDD", "2024-12-31", "250", "92.0%", "0.1121", "0.0864", "0.0221", "+1.17", "1.1", "0.65", "160,203.60", "49,891.50"]) {
      expect(first.getAllByText(figure).length).toBeGreaterThan(0);
    }
    expect(within(rows[1]!).getByText("Not reverting")).toBeInTheDocument();
    expect(within(rows[2]!).getByText("No stored daily bars for DDD.")).toBeInTheDocument();
    await user.click(within(table).getByRole("button", { name: "Sort by Return correlation" }));
    expect(within(table).getByRole("columnheader", { name: /Return correlation/ })).toHaveAttribute("aria-sort");
  });

  it("sends explicit pairs with its own window, expression and carried prices", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderPairStatistics).mockResolvedValue(pairResponse);
    await openScans(user);
    await user.click(scans().getByRole("tab", { name: "Pair statistics" }));
    fireEvent.change(scans().getByLabelText("From date"), { target: { value: "2024-03-01" } });
    fireEvent.change(scans().getByLabelText("Lookback window (trading days)"), { target: { value: "2" } });
    expect(scans().getByText("Enter a whole number of trading days between 3 and 5,000.")).toBeInTheDocument();
    fireEvent.change(scans().getByLabelText("Lookback window (trading days)"), { target: { value: "60" } });
    fireEvent.change(scans().getByLabelText("Spread expression"), { target: { value: "A.close - B.close" } });
    await user.click(scans().getByRole("checkbox", { name: /Only days both traded/ }));
    await user.click(scans().getByRole("radio", { name: /Explicit pairs/ }));
    await user.type(scans().getByLabelText("Pair 1 symbol A"), "ccc");
    expect(scans().getByText("Enter both symbols.")).toBeInTheDocument();
    await user.type(scans().getByLabelText("Pair 1 symbol B"), "ddd");
    await user.click(scans().getByRole("button", { name: /Compute pair statistics/ }));
    await waitFor(() => expect(runStrategyBuilderPairStatistics).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderPairStatistics).mock.calls[0][0]).toEqual({
      from: "2024-03-01", to: "2024-12-31", pairs: [{ a: "CCC", b: "DDD" }], window: 60, spreadExpression: "A.close - B.close", requireFreshPrices: false
    });
  });

  it("writes a pair into the two instruments, renders a refusal, and reports a 403 in place", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderPairStatistics).mockResolvedValueOnce(pairResponse);
    await openScans(user);
    await user.click(scans().getByRole("tab", { name: "Pair statistics" }));
    typeSymbols("Symbols to pair up", "AAA CCC DDD");
    const run = scans().getByRole("button", { name: /Compute pair statistics/ });
    await user.click(run);
    await user.click(await scans().findByRole("button", { name: "Use this pair: CCC and DDD" }));
    expect(screen.getByLabelText("Instrument 1 symbol")).toHaveValue("CCC");
    expect(screen.getByLabelText("Instrument 2 symbol")).toHaveValue("DDD");
    expect(screen.getByText("Set A to CCC and B to DDD in the definition's instruments. It is not saved yet.")).toBeInTheDocument();

    vi.mocked(runStrategyBuilderPairStatistics).mockResolvedValueOnce({ error: "The spread expression cannot be evaluated: Unknown name 'C'." });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    expect(await scans().findByText("The pair statistics did not complete")).toBeInTheDocument();
    expect(scans().getByText("The spread expression cannot be evaluated: Unknown name 'C'.")).toBeInTheDocument();
    expect(scans().queryByRole("table", { name: "Pair statistics" })).not.toBeInTheDocument();

    vi.mocked(runStrategyBuilderPairStatistics).mockRejectedValueOnce(new ApiError({ path: "/x", status: 403 }));
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    const denied = await scans().findByText(/cannot save, delete or backtest them/);
    expect(denied.closest("[role=alert]")).toHaveTextContent("The pair statistics could not be computed");
  });
});

describe("Strategy Builder scans: saved scans", () => {
  function savedSection() {
    return within(screen.getByTestId("strategy-builder-saved-scans"));
  }

  it("lists saved scans, runs one as of a day, and shows what is new and what ended since the previous run", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderSavedScans).mockResolvedValue([savedScan]);
    vi.mocked(runStrategyBuilderSavedScan).mockResolvedValue({
      saved: { ...savedScan, lastRun: { ranAt: "2026-12-01T10:00:00Z", asOf: "2024-06-28", signals: [] } },
      result: signalResponse,
      newSignals: [{ label: "AAA / BBB", rule: "rotate", state: "Entered" }, { label: "AAA / CCC", rule: "rotate", state: "Blocked", reason: "max_open_trades" }],
      endedSignals: [{ label: "CCC / DDD", rule: "rotate", state: "Entered" }],
      hadPreviousRun: true
    });
    render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);

    const table = await savedSection().findByRole("table", { name: "Saved scans" });
    const row = within(within(table).getAllByRole("row")[1]!);
    for (const text of ["Pair signals", "operator", "2024-06-27", "1"]) expect(row.getAllByText(text).length).toBeGreaterThan(0);
    expect(savedSection().getByLabelText("Run as of")).toHaveValue(new Date().toISOString().slice(0, 10));

    fireEvent.change(savedSection().getByLabelText("Run as of"), { target: { value: "2024-06-28" } });
    await user.click(savedSection().getByRole("button", { name: "Run Pair signals" }));
    await waitFor(() => expect(runStrategyBuilderSavedScan).toHaveBeenCalledWith("ab12cd34", "2024-06-28", expect.anything()));

    const run = within(await screen.findByTestId("strategy-builder-saved-scan-run"));
    expect(run.getByTestId("strategy-builder-saved-scan-headline")).toHaveTextContent("2 new signals and 1 ended signal since the previous run (as of 2024-06-27).");
    const fresh = within(run.getByText("New signals (2)").parentElement!);
    expect(fresh.getByText("Entered")).toBeInTheDocument();
    expect(fresh.getByText("max_open_trades")).toBeInTheDocument();
    const ended = within(run.getByText("Ended signals (1)").parentElement!);
    expect(ended.getByText("CCC / DDD")).toBeInTheDocument();
    expect(ended.getByText("was entered")).toBeInTheDocument();
    expect(run.queryByText(SAVED_SCAN_FIRST_RUN)).not.toBeInTheDocument();
    // The full result follows.
    expect(within(run.getByRole("table", { name: "Signals by candidate" })).getAllByRole("row")).toHaveLength(5);
    expect(getStrategyBuilderSavedScans).toHaveBeenCalledTimes(2);

    await user.click(run.getByRole("button", { name: "Close" }));
    expect(screen.queryByTestId("strategy-builder-saved-scan-run")).not.toBeInTheDocument();
  });

  it("says first run when there was no previous run", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderSavedScans).mockResolvedValue([{ ...savedScan, lastRun: null }]);
    vi.mocked(runStrategyBuilderSavedScan).mockResolvedValue({
      saved: savedScan, result: signalResponse, newSignals: [{ label: "AAA / BBB", rule: "rotate", state: "Entered" }], endedSignals: [], hadPreviousRun: false
    });
    render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
    await user.click(await savedSection().findByRole("button", { name: "Run Pair signals" }));
    const run = within(await screen.findByTestId("strategy-builder-saved-scan-run"));
    expect(run.getByTestId("strategy-builder-saved-scan-headline")).toHaveTextContent("1 signal on this first run.");
    expect(run.getByText("First run")).toBeInTheDocument();
    expect(run.getByText(SAVED_SCAN_FIRST_RUN)).toBeInTheDocument();
    expect(run.getByText("Signals (1)")).toBeInTheDocument();
    expect(run.queryByText(/Ended signals/)).not.toBeInTheDocument();
  });

  it("deletes only after confirmation, and reports a refused run or delete in place", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderSavedScans).mockResolvedValue([savedScan]);
    vi.mocked(deleteStrategyBuilderSavedScan).mockResolvedValue(undefined);
    render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
    const remove = await savedSection().findByRole("button", { name: "Delete Pair signals" });

    vi.mocked(requestConfirmation).mockResolvedValueOnce(false);
    await user.click(remove);
    expect(requestConfirmation).toHaveBeenCalledWith(expect.objectContaining({ title: 'Delete the saved scan "Pair signals"?' }));
    expect(deleteStrategyBuilderSavedScan).not.toHaveBeenCalled();

    vi.mocked(runStrategyBuilderSavedScan).mockRejectedValueOnce(new ApiError({ path: "/x", status: 403 }));
    await user.click(savedSection().getByRole("button", { name: "Run Pair signals" }));
    expect(await savedSection().findByRole("alert")).toHaveTextContent(/"Pair signals" was not run\. Your role can view strategies but cannot save, delete or backtest them/);

    vi.mocked(deleteStrategyBuilderSavedScan).mockRejectedValueOnce(new ApiError({ path: "/x", status: 403 }));
    await waitFor(() => expect(remove).toBeEnabled());
    await user.click(remove);
    await waitFor(() => expect(deleteStrategyBuilderSavedScan).toHaveBeenCalledTimes(1));
    expect(await savedSection().findByRole("alert")).toHaveTextContent(/cannot save, delete or backtest them/);

    vi.mocked(getStrategyBuilderSavedScans).mockResolvedValue([]);
    await waitFor(() => expect(remove).toBeEnabled());
    await user.click(remove);
    await waitFor(() => expect(deleteStrategyBuilderSavedScan).toHaveBeenLastCalledWith("ab12cd34", expect.anything()));
    expect(await savedSection().findByText('Deleted the saved scan "Pair signals".')).toBeInTheDocument();
    expect(savedSection().getByText(/No scans have been saved yet/)).toBeInTheDocument();
  });

  it("says when the list cannot be read", async () => {
    vi.mocked(getStrategyBuilderSavedScans).mockRejectedValue(new ApiError({ path: "/x", status: 403 }));
    render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
    expect(await savedSection().findByRole("alert")).toHaveTextContent("Your role does not include permission to view strategies.");
    expect(savedSection().queryByRole("table")).not.toBeInTheDocument();
  });
});
