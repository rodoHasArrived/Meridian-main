// Saved runs, and the backtest additions that travel with them: the trust, by-year and by-regime
// sections, the regime series setting and the leg-balancing checkbox.
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import {
  deleteStrategyBuilderRun,
  getStrategyBuilderCatalog,
  getStrategyBuilderDefinitions,
  getStrategyBuilderDividends,
  getStrategyBuilderExamples,
  getStrategyBuilderRun,
  getStrategyBuilderRuns,
  getStrategyBuilderSavedScans,
  runStrategyBuilderBacktest,
  saveStrategyBuilderRun,
  validateStrategyBuilderDefinition
} from "@/lib/api";
import { ApiError } from "@/lib/api-errors";
import type {
  StrategyBuilderBacktestResponse,
  StrategyBuilderBacktestSummary,
  StrategyBuilderSavedRun,
  StrategyBuilderSavedRunSummary,
  StrategyBuilderValidation,
  StrategyDefinition
} from "@/types";
import { NORMALISED_EQUITY_NOTE } from "./strategy-builder-screen.copy";
import { StrategyBuilderScreen } from "./strategy-builder-screen";

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/strategy-builder.api")>("@/lib/api/strategy-builder.api");
  return {
    deleteStrategyBuilderDefinition: vi.fn(),
    deleteStrategyBuilderDividends: vi.fn(),
    deleteStrategyBuilderRun: vi.fn(),
    deleteStrategyBuilderSavedScan: vi.fn(),
    getStrategyBuilderCatalog: vi.fn(),
    getStrategyBuilderDefinition: vi.fn(),
    getStrategyBuilderDefinitions: vi.fn(),
    getStrategyBuilderDividendHistory: vi.fn(),
    getStrategyBuilderDividends: vi.fn(),
    getStrategyBuilderExamples: vi.fn(),
    getStrategyBuilderRun: vi.fn(),
    getStrategyBuilderRuns: vi.fn(),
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
    saveStrategyBuilderRun: vi.fn(),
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
  parameters: { min_deviation: 0, window: 20 },
  series: [{ name: "spread", expression: "A.close - B.close" }, { name: "z", expression: "zscore(spread, window)" }],
  baseAllocations: [{ instrument: "A", weight: 0.5 }],
  rules: [{
    name: "rotate", entry: "z > min_deviation", filters: [], notional: "capacity",
    legs: [{ instrument: "A", side: "Sell", weight: 1 }, { instrument: "B", side: "Buy", weight: 1 }],
    exits: [{ reason: "reverted", when: "z < 0" }],
    entryOrderWorkingDays: 3, cooldownDays: 0, balanceLegs: false,
    entryOrder: { type: "Market", limitOffsetBps: 0 }, exitOrder: { type: "Market", limitOffsetBps: 0 }
  }],
  rebalances: [],
  halts: [],
  data: { maxStaleDays: 3, resetWindowsOnGap: true, requireFreshPrices: false },
  maxOpenTrades: 1,
  allowShort: false
};

const runnable: StrategyBuilderValidation = { isRunnable: true, diagnostics: [] };

const summary: StrategyBuilderBacktestSummary = {
  initialCapital: 25000, finalEquity: 27688.02, netPnl: 2688.02, totalReturn: 0.1075, annualizedReturn: 0.0147, sharpeRatio: -0.08,
  maxDrawdownPercent: 0.347, totalTrades: 54, winRate: 0.547, totalCommissions: 293.77, cashEventIncome: 8395.75, fillCount: 325, tradingDays: 4
};

const VERDICT = "The average return per trade is not distinguishable from zero: resampling these trades gives averages on both sides of it.";

const backtestResponse: StrategyBuilderBacktestResponse = {
  validation: runnable,
  summary,
  equity: [{ date: "2024-01-02", equity: 25000 }, { date: "2024-01-03", equity: 25500 }, { date: "2024-01-04", equity: 27688.02 }],
  fills: [], journal: [], seriesNames: ["spread", "z"], warnings: [],
  tradeSignificance: {
    closedTrades: 53, meanReturn: -0.00024, standardError: 0.004, tStatistic: -0.06, meanReturnLow: -0.00796, meanReturnHigh: 0.00707,
    shareOfResamplesPositive: 0.489, verdict: VERDICT
  },
  yearly: [
    { year: 2014, netPnl: 4289.21, baselineNetPnl: 4085.23, ruleContribution: 203.98, closedTrades: 6, wins: 3, tradePnl: 160.29 },
    { year: 2015, netPnl: 2555.9, baselineNetPnl: 2573.32, ruleContribution: -17.42, closedTrades: 7, wins: 3, tradePnl: -127.32 }
  ],
  regimes: [
    { label: "z above zero at entry", closedTrades: 26, wins: 12, tradePnl: 924.84, averageReturn: -0.0041 },
    { label: "z at or below zero at entry", closedTrades: 27, wins: 17, tradePnl: 1266.84, averageReturn: 0.0034 }
  ]
};

function savedRun(runId: string, name: string, minDeviation: number, netPnl: number, initialCash = 25000): StrategyBuilderSavedRun {
  return {
    runId, name, savedAt: "2026-12-01T21:00:00Z", savedBy: "operator",
    request: {
      definition: { ...definition, parameters: { ...definition.parameters, min_deviation: minDeviation } },
      from: "2012-01-03", to: "2018-12-31", initialCash, maxParticipationRate: 0.1, slippageBasisPoints: 5, commissionPerShare: 0.005,
      commissionMinimum: 1, corporateActions: "SecurityMaster", requireSecurityMaster: false, useStoredDividends: true, includeDailySeries: false, regimeSeries: "z"
    },
    result: {
      summary: { ...summary, initialCapital: initialCash, netPnl, finalEquity: initialCash + netPnl },
      baseline: null,
      attribution: { netPnl, baselineNetPnl: 1105.16, ruleContribution: netPnl - 1105.16, closedTradePnl: 0, cashEventIncome: 0, baselineCashEventIncome: 0, commissions: 0, baselineCommissions: 0 },
      tradeStatistics: null, tradeSignificance: null, yearly: [], signalBreakdown: [], warnings: [],
      equity: [{ date: "2012-01-03", equity: initialCash }, { date: "2015-06-30", equity: initialCash * 1.2 }, { date: "2018-12-31", equity: initialCash + netPnl }]
    }
  };
}

function listed(run: StrategyBuilderSavedRun): StrategyBuilderSavedRunSummary {
  return {
    runId: run.runId, name: run.name, savedAt: run.savedAt, savedBy: run.savedBy, definitionName: run.request.definition.name,
    from: run.request.from, to: run.request.to, netPnl: run.result.summary.netPnl,
    ruleContribution: run.result.attribution?.ruleContribution ?? null, closedTrades: 53
  };
}

const runA = savedRun("aaaa0001", "Rotation, min_deviation 0", 0, 2688.02);
const runB = savedRun("bbbb0002", "Rotation, min_deviation 15", 15, 854.13);

function backtest() {
  return within(screen.getByTestId("strategy-builder-backtest"));
}

function savedRuns() {
  return within(screen.getByTestId("strategy-builder-saved-runs"));
}

async function openBuilder(user: ReturnType<typeof userEvent.setup>, options: { dates?: boolean } = {}) {
  render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
  await user.click(await screen.findByRole("button", { name: "Load example: Pair rotation" }));
  await within(screen.getByTestId("strategy-builder-validation")).findByText("Runnable");
  if (options.dates !== false) {
    fireEvent.change(backtest().getByLabelText("From date"), { target: { value: "2024-01-01" } });
    fireEvent.change(backtest().getByLabelText("To date"), { target: { value: "2024-12-31" } });
  }
}

beforeEach(() => {
  vi.resetAllMocks();
  vi.spyOn(window, "confirm").mockReturnValue(true);
  vi.mocked(getStrategyBuilderCatalog).mockResolvedValue({ functions: [], fields: [], variables: [], operators: [] });
  vi.mocked(getStrategyBuilderExamples).mockResolvedValue([{ exampleId: "pair", title: "Pair rotation", summary: "", definition }]);
  vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([]);
  vi.mocked(getStrategyBuilderDividends).mockResolvedValue([]);
  vi.mocked(getStrategyBuilderRuns).mockResolvedValue([]);
  vi.mocked(getStrategyBuilderSavedScans).mockResolvedValue([]);
  vi.mocked(validateStrategyBuilderDefinition).mockResolvedValue(runnable);
});

describe("Strategy Builder backtest: regime series, leg balancing and trust sections", () => {
  it("sends the chosen regime series and the rule's balanceLegs, and shows the verdict, the yearly and the regime breakdowns", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderBacktest).mockResolvedValue(backtestResponse);
    await openBuilder(user);

    const split = backtest().getByLabelText("Split trades by series");
    expect(split).toHaveValue("");
    expect(within(split).getAllByRole("option").map((option) => option.textContent)).toEqual(["None", "spread", "z"]);
    await user.selectOptions(split, "z");

    const balance = screen.getByRole("checkbox", { name: /balance the legs/i });
    expect(balance).not.toBeChecked();
    expect(screen.getByText(/Buy legs are placed only as the sell legs fill/)).toBeInTheDocument();
    await user.click(balance);
    expect(balance).toBeChecked();

    const run = screen.getByRole("button", { name: /Run research backtest/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    await waitFor(() => expect(runStrategyBuilderBacktest).toHaveBeenCalledTimes(1));
    const sent = vi.mocked(runStrategyBuilderBacktest).mock.calls[0][0];
    expect(sent.regimeSeries).toBe("z");
    expect(sent.definition.rules[0]!.balanceLegs).toBe(true);

    const trust = within(await screen.findByTestId("strategy-builder-trade-trust"));
    expect(trust.getByTestId("strategy-builder-trust-verdict")).toHaveTextContent(VERDICT);
    for (const figure of ["-0.024%", "-0.796% to +0.707%", "-0.06", "48.9%", "53"]) expect(trust.getAllByText(figure).length).toBeGreaterThan(0);
    expect(trust.getByRole("img", { name: "Mean return per closed trade with its 95% interval" })).toBeInTheDocument();

    const yearly = within(screen.getByTestId("strategy-builder-yearly"));
    const yearRows = within(yearly.getByRole("table", { name: "Result by year" })).getAllByRole("row").slice(1);
    expect(yearRows).toHaveLength(2);
    for (const figure of ["2015", "+2,555.90", "+2,573.32", "-17.42", "7", "3", "-127.32"]) expect(within(yearRows[1]!).getAllByText(figure).length).toBeGreaterThan(0);
    const yearBars = yearly.getByRole("img", { name: "Rule contribution by year" });
    expect(yearBars.querySelector("[data-bar-row='year-2014'] rect")).toHaveAttribute("data-bar-sign", "positive");
    expect(yearBars.querySelector("[data-bar-row='year-2015'] rect")).toHaveAttribute("data-bar-sign", "negative");

    const regimes = within(screen.getByTestId("strategy-builder-regimes"));
    const regimeRows = within(regimes.getByRole("table", { name: "Closed trades by regime" })).getAllByRole("row").slice(1);
    for (const figure of ["z above zero at entry", "26", "12", "46.2%", "+924.84", "-0.41%"]) expect(within(regimeRows[0]!).getAllByText(figure).length).toBeGreaterThan(0);
    expect(regimes.getByRole("img", { name: "Trade P&L by regime" })).toBeInTheDocument();
    expect(regimes.getByText("z", { selector: "code" })).toBeInTheDocument();
  });

  it("leaves the sections out for a response that does not carry them, and the regime section when trades were not split", async () => {
    const user = userEvent.setup();
    const { tradeSignificance: _significance, yearly: _yearly, regimes: _regimes, ...older } = backtestResponse;
    vi.mocked(runStrategyBuilderBacktest).mockResolvedValueOnce(older);
    await openBuilder(user);
    const run = screen.getByRole("button", { name: /Run research backtest/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    await screen.findByTestId("strategy-builder-backtest-results");
    expect(vi.mocked(runStrategyBuilderBacktest).mock.calls[0][0]).not.toHaveProperty("regimeSeries");
    expect(screen.queryByTestId("strategy-builder-trade-trust")).not.toBeInTheDocument();
    expect(screen.queryByTestId("strategy-builder-yearly")).not.toBeInTheDocument();
    expect(screen.queryByTestId("strategy-builder-regimes")).not.toBeInTheDocument();

    vi.mocked(runStrategyBuilderBacktest).mockResolvedValueOnce({ ...backtestResponse, regimes: null });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    await screen.findByTestId("strategy-builder-trade-trust");
    expect(screen.getByTestId("strategy-builder-yearly")).toBeInTheDocument();
    expect(screen.queryByTestId("strategy-builder-regimes")).not.toBeInTheDocument();
  });
});

describe("Strategy Builder saved runs", () => {
  it("posts the name and the current backtest settings to save, and lists the saved run", async () => {
    const user = userEvent.setup();
    vi.mocked(saveStrategyBuilderRun).mockResolvedValue(runA);
    await openBuilder(user);
    expect(await savedRuns().findByText(/No runs have been saved yet/)).toBeInTheDocument();
    await user.selectOptions(backtest().getByLabelText("Split trades by series"), "z");
    fireEvent.change(backtest().getByLabelText("Initial cash"), { target: { value: "25000" } });

    const form = within(screen.getByTestId("strategy-builder-save-run"));
    await user.type(form.getByLabelText("Name (optional)"), " Rotation, min_deviation 0 ");
    vi.mocked(getStrategyBuilderRuns).mockResolvedValue([listed(runA)]);
    const save = form.getByRole("button", { name: /Save this run/ });
    await waitFor(() => expect(save).toBeEnabled());
    await user.click(save);

    await waitFor(() => expect(saveStrategyBuilderRun).toHaveBeenCalledTimes(1));
    expect(vi.mocked(saveStrategyBuilderRun).mock.calls[0][0]).toEqual({
      name: "Rotation, min_deviation 0",
      backtest: {
        definition, from: "2024-01-01", to: "2024-12-31", initialCash: 25000, maxParticipationRate: 0.1, slippageBasisPoints: 5,
        commissionPerShare: 0.005, commissionMinimum: 1, corporateActions: "SecurityMaster", useStoredDividends: true, regimeSeries: "z"
      }
    });
    expect(runStrategyBuilderBacktest).not.toHaveBeenCalled();
    expect(await form.findByText('Saved as "Rotation, min_deviation 0". It is listed under Saved runs below.')).toBeInTheDocument();

    const row = within(within(await savedRuns().findByRole("table", { name: "Saved runs" })).getAllByRole("row")[1]!);
    for (const text of ["Rotation, min_deviation 0", "Pair rotation", "+2,688.02", "+1,582.86", "53", "operator"]) {
      expect(row.getAllByText(text).length).toBeGreaterThan(0);
    }
    expect(row.getByText(/2012-01-03/)).toBeInTheDocument();
  });

  it("marks bad settings instead of saving, and reports the service's refusal or a 403 beside the button", async () => {
    const user = userEvent.setup();
    await openBuilder(user, { dates: false });
    const form = within(screen.getByTestId("strategy-builder-save-run"));
    const save = form.getByRole("button", { name: /Save this run/ });
    await waitFor(() => expect(save).toBeEnabled());
    await user.click(save);
    expect(await form.findByRole("alert")).toHaveTextContent("Fix the backtest settings marked above first");
    expect(backtest().getByText("Choose the first day.")).toBeInTheDocument();
    expect(saveStrategyBuilderRun).not.toHaveBeenCalled();

    fireEvent.change(backtest().getByLabelText("From date"), { target: { value: "2024-01-01" } });
    fireEvent.change(backtest().getByLabelText("To date"), { target: { value: "2024-12-31" } });
    vi.mocked(saveStrategyBuilderRun).mockRejectedValueOnce(new ApiError({ path: "/x", status: 400, detail: "No stored daily bars for AAA between the chosen dates." }));
    await user.click(save);
    expect(await form.findByText("No stored daily bars for AAA between the chosen dates.")).toBeInTheDocument();
    expect(vi.mocked(saveStrategyBuilderRun).mock.calls[0][0]).not.toHaveProperty("name");

    vi.mocked(saveStrategyBuilderRun).mockRejectedValueOnce(new ApiError({ path: "/x", status: 403 }));
    await waitFor(() => expect(save).toBeEnabled());
    await user.click(save);
    expect(await form.findByText(/cannot save, delete or backtest them/)).toBeInTheDocument();
  });

  it("compares two ticked runs: both equity curves, the figures with the difference, and what differs", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderRuns).mockResolvedValue([listed(runB), listed(runA)]);
    vi.mocked(getStrategyBuilderRun).mockImplementation(async (runId) => (runId === runA.runId ? runA : runB));
    render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);

    const compare = await savedRuns().findByRole("button", { name: /Compare the two ticked runs/ });
    expect(compare).toBeDisabled();
    expect(savedRuns().getByTestId("strategy-builder-saved-runs-chosen")).toHaveTextContent("Tick two runs.");
    await user.click(savedRuns().getByRole("checkbox", { name: "Compare Rotation, min_deviation 0" }));
    expect(compare).toBeDisabled();
    await user.click(savedRuns().getByRole("checkbox", { name: "Compare Rotation, min_deviation 15" }));
    expect(savedRuns().getByTestId("strategy-builder-saved-runs-chosen")).toHaveTextContent("A: Rotation, min_deviation 0 · B: Rotation, min_deviation 15");
    await user.click(compare);

    await waitFor(() => expect(getStrategyBuilderRun).toHaveBeenCalledTimes(2));
    expect(vi.mocked(getStrategyBuilderRun).mock.calls.map((call) => call[0])).toEqual(["aaaa0001", "bbbb0002"]);

    const comparison = within(await screen.findByTestId("strategy-builder-run-comparison"));
    const chart = comparison.getByRole("img", { name: "Equity of the two saved runs" });
    expect(chart.querySelectorAll("[data-series]")).toHaveLength(2);
    expect(comparison.queryByText(NORMALISED_EQUITY_NOTE)).not.toBeInTheDocument();

    const differences = within(comparison.getByRole("table", { name: "Differences between the two runs" })).getAllByRole("row").slice(1);
    expect(differences).toHaveLength(1);
    expect(differences[0]).toHaveTextContent("Parametermin_deviation015");

    const figures = within(comparison.getByRole("table", { name: "Figures of the two runs" }));
    const netPnl = figures.getByRole("rowheader", { name: "Net P&L" }).closest("tr")!;
    expect(netPnl).toHaveTextContent("SummaryNet P&L2,688.02854.13-1,833.89");
    expect(figures.getByRole("rowheader", { name: "Rule contribution" }).closest("tr")).toHaveTextContent("Attribution");
    expect(figures.getByRole("rowheader", { name: "Closed trades" })).toBeInTheDocument();
    expect(figures.getByRole("rowheader", { name: "Mean return per trade" }).closest("tr")).toHaveTextContent("Significance");

    await user.click(comparison.getByRole("button", { name: "Close comparison" }));
    expect(screen.queryByTestId("strategy-builder-run-comparison")).not.toBeInTheDocument();
  });

  it("normalises the equity curves and says so when the runs started with different cash", async () => {
    const user = userEvent.setup();
    const large = savedRun("cccc0003", "Larger account", 0, 9000, 100000);
    vi.mocked(getStrategyBuilderRuns).mockResolvedValue([listed(runA), listed(large)]);
    vi.mocked(getStrategyBuilderRun).mockImplementation(async (runId) => (runId === runA.runId ? runA : large));
    render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
    await user.click(await savedRuns().findByRole("checkbox", { name: "Compare Larger account" }));
    await user.click(savedRuns().getByRole("checkbox", { name: "Compare Rotation, min_deviation 0" }));
    await user.click(savedRuns().getByRole("button", { name: /Compare the two ticked runs/ }));

    const comparison = within(await screen.findByTestId("strategy-builder-run-comparison"));
    expect(comparison.getByText(NORMALISED_EQUITY_NOTE)).toBeInTheDocument();
    expect(comparison.getByText("Equity, each as a percentage of its starting equity")).toBeInTheDocument();
    const differences = comparison.getByRole("table", { name: "Differences between the two runs" });
    expect(within(differences).getByRole("rowheader", { name: "Initial cash" }).closest("tr")).toHaveTextContent("SettingInitial cash10000025000");
  });

  it("loads a saved run's definition and settings into the editor without saving", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderRuns).mockResolvedValue([listed(runB)]);
    vi.mocked(getStrategyBuilderRun).mockResolvedValue(runB);
    render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
    await user.click(await savedRuns().findByRole("button", { name: "Load the definition of Rotation, min_deviation 15" }));

    expect(await screen.findByText('Loaded the definition and backtest settings of the saved run "Rotation, min_deviation 15". The definition is not saved.')).toBeInTheDocument();
    expect(backtest().getByLabelText("From date")).toHaveValue("2012-01-03");
    expect(backtest().getByLabelText("To date")).toHaveValue("2018-12-31");
    expect(backtest().getByLabelText("Initial cash")).toHaveValue("25000");
    expect(backtest().getByLabelText("Split trades by series")).toHaveValue("z");
    expect(within(screen.getByTestId("map-row-parameters.min_deviation")).getByDisplayValue("15")).toBeInTheDocument();
    expect(screen.getByText(/Saved run: Rotation, min_deviation 15/)).toBeInTheDocument();
    expect(getStrategyBuilderRun).toHaveBeenCalledWith("bbbb0002", expect.anything());
  });

  it("deletes only after confirmation, and reports a 403 or an unreadable list in place", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderRuns).mockResolvedValue([listed(runA)]);
    vi.mocked(deleteStrategyBuilderRun).mockResolvedValue(undefined);
    const view = render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
    const remove = await savedRuns().findByRole("button", { name: "Delete Rotation, min_deviation 0" });

    vi.mocked(window.confirm).mockReturnValueOnce(false);
    await user.click(remove);
    expect(window.confirm).toHaveBeenCalledWith('Delete the saved run "Rotation, min_deviation 0"? This cannot be undone.');
    expect(deleteStrategyBuilderRun).not.toHaveBeenCalled();

    vi.mocked(deleteStrategyBuilderRun).mockRejectedValueOnce(new ApiError({ path: "/x", status: 403 }));
    await user.click(remove);
    expect(await savedRuns().findByRole("alert")).toHaveTextContent(/cannot save, delete or backtest them/);

    vi.mocked(getStrategyBuilderRuns).mockResolvedValue([]);
    await waitFor(() => expect(remove).toBeEnabled());
    await user.click(remove);
    await waitFor(() => expect(deleteStrategyBuilderRun).toHaveBeenLastCalledWith("aaaa0001", expect.anything()));
    expect(await savedRuns().findByText('Deleted the saved run "Rotation, min_deviation 0".')).toBeInTheDocument();
    expect(savedRuns().getByText(/No runs have been saved yet/)).toBeInTheDocument();

    view.unmount();
    vi.mocked(getStrategyBuilderRuns).mockRejectedValue(new ApiError({ path: "/x", status: 403 }));
    render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
    expect(await savedRuns().findByRole("alert")).toHaveTextContent("Your role does not include permission to view strategies.");
  });
});
