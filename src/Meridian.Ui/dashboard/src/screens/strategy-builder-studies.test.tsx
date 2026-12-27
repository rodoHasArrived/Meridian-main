import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import {
  getStrategyBuilderCatalog,
  getStrategyBuilderDefinitions,
  getStrategyBuilderDividends,
  getStrategyBuilderSavedScans,
  getStrategyBuilderExamples,
  runStrategyBuilderBacktest,
  runStrategyBuilderCostSensitivity,
  runStrategyBuilderSweep,
  runStrategyBuilderWalkForward,
  validateStrategyBuilderDefinition
} from "@/lib/api";
import { getStrategyBuilderStudyRuns, startStrategyBuilderStudyRun } from "@/lib/api/strategy-builder-study-runs.api";
import { ApiError } from "@/lib/api-errors";
import type {
  StrategyBuilderBacktestSummary,
  StrategyBuilderCostSensitivityResponse,
  StrategyBuilderResearchRun,
  StrategyBuilderSweepResponse,
  StrategyBuilderTradeStatistics,
  StrategyBuilderValidation,
  StrategyBuilderWalkForwardResponse,
  StrategyDefinition
} from "@/types";
import { STUDY_RUNNING_STATUS, STUDY_SETTINGS_INVALID, STUDY_STALE_TITLE } from "./strategy-builder-screen.copy";
import { StrategyBuilderScreen } from "./strategy-builder-screen";

vi.mock("@/lib/api/strategy-builder-study-runs.api", () => ({
  getStrategyBuilderStudyRuns: vi.fn(),
  startStrategyBuilderStudyRun: vi.fn()
}));

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api/strategy-builder.api")>("@/lib/api/strategy-builder.api");
  return {
    deleteStrategyBuilderDefinition: vi.fn(),
    deleteStrategyBuilderDividends: vi.fn(),
    getStrategyBuilderCatalog: vi.fn(),
    getStrategyBuilderDefinition: vi.fn(),
    getStrategyBuilderDefinitions: vi.fn(),
    getStrategyBuilderDividendHistory: vi.fn(),
    getStrategyBuilderDividends: vi.fn(),
    deleteStrategyBuilderSavedScan: vi.fn(),
    getStrategyBuilderSavedScans: vi.fn(),
    getStrategyBuilderScanSymbols: vi.fn(),
    runStrategyBuilderPairStatistics: vi.fn(),
    runStrategyBuilderSavedScan: vi.fn(),
    runStrategyBuilderSignalScan: vi.fn(),
    runStrategyBuilderUniverseScan: vi.fn(),
    saveStrategyBuilderScan: vi.fn(),
    getStrategyBuilderExamples: vi.fn(),
    importStrategyBuilderDividends: vi.fn(),
    readStrategyBuilderSaveConflict: actual.readStrategyBuilderSaveConflict,
    runStrategyBuilderBacktest: vi.fn(),
    runStrategyBuilderCostSensitivity: vi.fn(),
    runStrategyBuilderSweep: vi.fn(),
    runStrategyBuilderWalkForward: vi.fn(),
    saveStrategyBuilderDefinition: vi.fn(),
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
  series: [{ name: "spread", expression: "zscore(A.close - B.close, window)" }],
  baseAllocations: [{ instrument: "A", weight: 0.5 }],
  rules: [{
    name: "rotate", entry: "spread > threshold", filters: [], notional: "capacity",
    legs: [{ instrument: "A", side: "Sell", weight: 1 }, { instrument: "B", side: "Buy", weight: 1 }],
    exits: [{ reason: "reverted", when: "spread < 0" }],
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

function researchRun(parameters: Record<string, number>, ruleContribution: number, netPnl: number, objective = netPnl): StrategyBuilderResearchRun {
  return {
    parameters, objective, ruleContribution,
    summary: { netPnl, fillCount: 12, totalCommissions: 18.5, winRate: 0.5 } as StrategyBuilderBacktestSummary,
    tradeStatistics: { closedTrades: 6, winRate: 0.6667, averageReturn: 0.0125 } as StrategyBuilderTradeStatistics
  };
}

const sweepResponse: StrategyBuilderSweepResponse = {
  validation: runnable,
  objective: "NetPnl",
  runs: [
    researchRun({ window: 10, threshold: 1 }, 900, 1500),
    researchRun({ window: 10, threshold: 1.5 }, 2100, 4200),
    researchRun({ window: 10, threshold: 2 }, 400, 800),
    researchRun({ window: 20, threshold: 1 }, -300, -250),
    { parameters: { window: 20, threshold: 1.5 }, error: "No stored daily bars for BBB between the chosen dates." },
    researchRun({ window: 20, threshold: 2 }, 100, 300)
  ],
  bestRun: 1,
  warnings: ["BBB has 4 days without volume in the period."]
};

const walkForwardResponse: StrategyBuilderWalkForwardResponse = {
  validation: runnable,
  objective: "RuleContribution",
  windows: [
    {
      index: 0, trainFrom: "2024-01-01", trainTo: "2024-06-28", testFrom: "2024-06-29", testTo: "2024-08-27",
      selectedParameters: { window: 10 }, trainObjective: 1200, trainRunsFailed: 0, test: researchRun({ window: 10 }, 250, 600, 250)
    },
    {
      index: 1, trainFrom: "2024-01-01", trainTo: "2024-08-27", testFrom: "2024-08-28", testTo: "2024-10-26",
      selectedParameters: { window: 20 }, trainObjective: 800, trainRunsFailed: 1, test: researchRun({ window: 20 }, -50, 100, -50)
    },
    { index: 2, trainFrom: "2024-01-01", trainTo: "2024-10-26", testFrom: "2024-10-27", testTo: "2024-12-25", trainRunsFailed: 2, error: "Every training run failed." }
  ],
  outOfSampleNetPnl: 700,
  outOfSampleRuleContribution: 200,
  outOfSampleClosedTrades: 12,
  outOfSampleWinRate: 0.5833,
  meanTrainObjective: 1000,
  meanTestObjective: 100,
  warnings: ["One window produced no test result."]
};

const SLIPPAGE_NOTE = "Slippage is charged on every fill as a fraction of price.";

const costResponse: StrategyBuilderCostSensitivityResponse = {
  validation: runnable,
  runs: [
    { slippageBasisPoints: 0, run: researchRun({}, 500, 900, 500) },
    { slippageBasisPoints: 10, run: researchRun({}, 100, 480, 100) },
    { slippageBasisPoints: 20, run: researchRun({}, -300, 60, -300) }
  ],
  breakevenSlippageBasisPoints: 12.5,
  warnings: [SLIPPAGE_NOTE]
};

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((yes) => { resolve = yes; });
  return { promise, resolve };
}

function studies() {
  return within(screen.getByTestId("strategy-builder-studies"));
}

/** Loads the example, waits until it is runnable and, unless told otherwise, chooses the backtest window. */
async function openStudies(user: ReturnType<typeof userEvent.setup>, options: { dates?: boolean } = {}) {
  render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
  await user.click(await screen.findByRole("button", { name: "Load example: Pair rotation" }));
  await within(screen.getByTestId("strategy-builder-validation")).findByText("Runnable");
  // The previous definition's badge stays visible while the example is being checked.
  const backtest = within(screen.getByTestId("strategy-builder-backtest"));
  await waitFor(() => expect(backtest.getByRole("button", { name: /Run research backtest/ })).toBeEnabled());
  await studies().findByText("Choose at least one parameter to vary.");
  if (options.dates !== false) {
    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-01" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-12-31" } });
  }
}

async function varyWindowAndThreshold(user: ReturnType<typeof userEvent.setup>) {
  await user.click(studies().getByRole("checkbox", { name: "Vary window" }));
  await user.type(studies().getByLabelText("Values for window"), "20, 10");
  await user.click(studies().getByRole("checkbox", { name: "Vary threshold" }));
  await user.type(studies().getByLabelText("From (threshold)"), "1");
  await user.type(studies().getByLabelText("To (threshold)"), "2");
  await user.type(studies().getByLabelText("Step (threshold)"), "0.5");
}

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getStrategyBuilderStudyRuns).mockResolvedValue({ runs: [], unreadable: 0, acceptingRuns: true });
  vi.mocked(getStrategyBuilderCatalog).mockResolvedValue({ functions: [], fields: [], variables: [], operators: [] });
  vi.mocked(getStrategyBuilderExamples).mockResolvedValue([{ exampleId: "pair", title: "Pair rotation", summary: "", definition }]);
  vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([]);
  vi.mocked(getStrategyBuilderDividends).mockResolvedValue([]);
  vi.mocked(getStrategyBuilderSavedScans).mockResolvedValue([]);
  vi.mocked(validateStrategyBuilderDefinition).mockResolvedValue(runnable);
});

describe("Strategy Builder studies: parameter sweep", () => {
  it("counts combinations, posts the ranges with the backtest settings, and shows the ranked runs, the best row and the grid", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderSweep).mockResolvedValue(sweepResponse);
    await openStudies(user);

    const run = studies().getByRole("button", { name: /Run parameter sweep/ });
    expect(run).toBeDisabled();
    expect(studies().getByText("Choose at least one parameter to vary.")).toBeInTheDocument();

    await varyWindowAndThreshold(user);
    expect(within(studies().getByTestId("study-parameter-window")).getByText("2 values: 10, 20")).toBeInTheDocument();
    expect(within(studies().getByTestId("study-parameter-threshold")).getByText("3 values: 1, 1.5, 2")).toBeInTheDocument();
    expect(studies().getByTestId("study-plan")).toHaveTextContent("6 combinations of at most 200");

    await user.selectOptions(studies().getByLabelText("Rank combinations by"), "NetPnl");
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);

    await waitFor(() => expect(runStrategyBuilderSweep).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderSweep).mock.calls[0][0]).toEqual({
      backtest: backtestRequest,
      parameters: [{ name: "window", values: [10, 20] }, { name: "threshold", values: [1, 1.5, 2] }],
      objective: "NetPnl"
    });
    expect(runStrategyBuilderBacktest).not.toHaveBeenCalled();

    const results = within(await screen.findByTestId("strategy-builder-sweep-results"));
    expect(results.getByTestId("strategy-builder-sweep-best")).toHaveTextContent(
      "Best of 6 combinations: window = 10, threshold = 1.5, with Net P&L of +4,200.00. 1 run failed; each says why in its row."
    );
    expect(results.getByText("BBB has 4 days without volume in the period.")).toBeInTheDocument();

    const table = results.getByRole("table", { name: "Sweep combinations" });
    const rows = within(table).getAllByRole("row").slice(1);
    expect(rows).toHaveLength(6);
    // Ranked by objective, highest first; the run that failed has no objective and sorts last.
    const best = within(rows[0]!);
    expect(best.getByText("Best")).toBeInTheDocument();
    expect(rows[0]).toHaveClass("bg-success/10");
    for (const figure of ["10", "1.5", "+4,200.00", "+2,100.00", "6", "66.7%", "+1.25%", "12", "18.50"]) {
      expect(best.getAllByText(figure).length).toBeGreaterThan(0);
    }
    expect(within(table).getAllByText("Best")).toHaveLength(1);
    expect(within(rows[5]!).getByText("No stored daily bars for BBB between the chosen dates.")).toBeInTheDocument();

    // Every figure column sorts: by rule contribution, lowest first, the losing combination leads.
    await user.click(within(table).getByRole("button", { name: "Sort by Rule contribution" }));
    const header = within(table).getByRole("columnheader", { name: /Rule contribution/ });
    if (header.getAttribute("aria-sort") === "descending") await user.click(within(header).getByRole("button"));
    expect(header).toHaveAttribute("aria-sort", "ascending");
    expect(within(within(table).getAllByRole("row")[1]!).getByText("-300.00")).toBeInTheDocument();

    const grid = within(results.getByRole("table", { name: "Net P&L by window and threshold" }));
    expect(grid.getAllByRole("columnheader").map((header) => header.textContent)).toEqual(["window \\ threshold", "1", "1.5", "2"]);
    const gridRows = grid.getAllByRole("row").slice(1);
    expect(within(gridRows[0]!).getByText("+4,200.00").parentElement).toHaveTextContent("+4,200.00(best)");
    expect(within(gridRows[1]!).getByText("Failed")).toBeInTheDocument();
    expect(within(gridRows[1]!).getByText("-250.00")).toBeInTheDocument();
    // Net P&L can be negative, so the shading diverges around zero and has a legend.
    expect(results.getByRole("table", { name: "Net P&L by window and threshold" })).toHaveAttribute("data-heatmap-scale", "diverging");
    expect(within(gridRows[0]!).getByText("+4,200.00").closest("td")).toHaveAttribute("data-heatmap-tone", "positive");
    expect(within(gridRows[1]!).getByText("-250.00").closest("td")).toHaveAttribute("data-heatmap-tone", "negative");
    expect(results.getByTestId("strategy-builder-sweep-heatmap").querySelector("[data-heatmap-legend]")).not.toBeNull();
  });

  it("sends no benchmark with a sweep, even one the single backtest would refuse", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderSweep).mockResolvedValue(sweepResponse);
    await openStudies(user);
    // Only the single backtest reports a benchmark; a study's runs would read its bars for nothing.
    fireEvent.change(screen.getByLabelText("Benchmark symbol"), { target: { value: "1SPY" } });
    await varyWindowAndThreshold(user);
    await user.selectOptions(studies().getByLabelText("Rank combinations by"), "NetPnl");
    const run = studies().getByRole("button", { name: /Run parameter sweep/ });
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);

    await waitFor(() => expect(runStrategyBuilderSweep).toHaveBeenCalledTimes(1));
    const sent = vi.mocked(runStrategyBuilderSweep).mock.calls[0][0];
    expect(sent.backtest).toEqual(backtestRequest);
    expect("benchmarkSymbol" in sent.backtest).toBe(false);
    await screen.findByTestId("strategy-builder-sweep-results");

    // Changing the benchmark alone leaves the sweep current.
    fireEvent.change(screen.getByLabelText("Benchmark symbol"), { target: { value: "SPY" } });
    expect(studies().queryByText(STUDY_STALE_TITLE)).not.toBeInTheDocument();
  });

  it("applies a row's parameter values to the definition being edited and marks the results as stale", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderSweep).mockResolvedValue(sweepResponse);
    await openStudies(user);
    await varyWindowAndThreshold(user);
    await user.click(studies().getByRole("button", { name: /Run parameter sweep/ }));
    await screen.findByTestId("strategy-builder-sweep-results");

    expect(screen.getByLabelText("Parameter window value")).toHaveDisplayValue("20");
    await user.click(studies().getByRole("button", { name: "Apply window = 10, threshold = 2 to the definition" }));

    expect(screen.getByLabelText("Parameter window value")).toHaveDisplayValue("10");
    expect(screen.getByLabelText("Parameter threshold value")).toHaveDisplayValue("2");
    expect(screen.getByText("Applied window = 10, threshold = 2 to the definition. It is not saved yet.")).toBeInTheDocument();
    expect(screen.getByText("Unsaved changes")).toBeInTheDocument();
    expect(studies().getByText(STUDY_STALE_TITLE)).toBeInTheDocument();
    await waitFor(() => expect(vi.mocked(validateStrategyBuilderDefinition).mock.calls.at(-1)?.[0].parameters).toEqual({ window: 10, threshold: 2 }));
  });

  it("refuses more than 200 combinations and bad values before anything is sent", async () => {
    const user = userEvent.setup();
    await openStudies(user);
    await user.click(studies().getByRole("checkbox", { name: "Vary window" }));
    await user.type(studies().getByLabelText("From (window)"), "1");
    await user.type(studies().getByLabelText("To (window)"), "101");
    await user.type(studies().getByLabelText("Step (window)"), "1");
    await user.click(studies().getByRole("checkbox", { name: "Vary threshold" }));
    await user.type(studies().getByLabelText("Values for threshold"), "1, 2");

    const run = studies().getByRole("button", { name: /Run parameter sweep/ });
    expect(studies().getByTestId("study-plan")).toHaveTextContent("202 combinations of at most 200");
    expect(studies().getByText("The ranges make 202 combinations; a sweep runs at most 200. Use fewer values.")).toBeInTheDocument();
    expect(run).toBeDisabled();

    await user.clear(studies().getByLabelText("To (window)"));
    await user.type(studies().getByLabelText("To (window)"), "100");
    expect(studies().getByTestId("study-plan")).toHaveTextContent("200 combinations of at most 200");
    await waitFor(() => expect(run).toBeEnabled());

    await user.type(studies().getByLabelText("Values for threshold"), ", high");
    expect(within(studies().getByTestId("study-parameter-threshold")).getByRole("alert")).toHaveTextContent('"high" is not a number.');
    expect(run).toBeDisabled();
    fireEvent.submit(studies().getByRole("form", { name: "Parameter sweep settings" }));
    expect(runStrategyBuilderSweep).not.toHaveBeenCalled();
  });

  it("sends the earlier runs the researcher declares and shows how far the search could explain the best run", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderSweep).mockResolvedValue({
      ...sweepResponse,
      selection: {
        status: "Computed", trials: 5, priorTrials: 40, selectedRun: 1,
        selected: { observations: 261, sharpePerPeriod: 0.09, annualizedSharpe: 1.454, skewness: -0.2, kurtosis: 3.4, probabilisticSharpe: 0.926 },
        sharpeVarianceAcrossTrials: 0.002, expectedMaximumSharpe: 0.1, expectedMaximumAnnualizedSharpe: 1.616, deflatedSharpe: 0.437,
        method: ["Sharpe ratios here are measured on returns between weekday closes."]
      },
      stability: {
        neighbours: [
          { parameter: "threshold", value: 1, run: 0, objective: 1500 },
          { parameter: "threshold", value: 2, run: 2, objective: 800 },
          { parameter: "window", value: 20, run: 4, objective: null }
        ],
        worstNeighbourObjective: 800, worstRetention: 0.1905, unscoredNeighbours: 1
      },
      overfitting: {
        status: "Computed", trials: 5, runsLeftOut: 0, basis: "OverBaseline", partitions: 16, splits: 12870, observations: 256,
        observationsLeftOut: 4, probabilityOfOverfitting: 0.62, probabilityOfOutOfSampleLoss: 0.41, medianLogit: -0.3,
        meanInSampleAnnualizedSharpe: 2.1, meanOutOfSampleAnnualizedSharpe: -0.25,
        method: ["The weekday returns are cut into an even number of equal, consecutive blocks."]
      }
    });
    await openStudies(user);
    await varyWindowAndThreshold(user);
    const run = studies().getByRole("button", { name: /Run parameter sweep/ });

    const earlier = studies().getByLabelText("Runs already tried on this data (optional)");
    await user.type(earlier, "4.5");
    expect(run).toBeDisabled();
    expect(studies().getByText("Enter a whole number from 0 to 1,000,000, or leave it blank.")).toBeInTheDocument();
    await user.clear(earlier);
    await user.type(earlier, "40");
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);

    await waitFor(() => expect(runStrategyBuilderSweep).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderSweep).mock.calls[0][0]).toMatchObject({ priorTrials: 40 });

    const selection = within(await screen.findByTestId("strategy-builder-sweep-selection"));
    expect(selection.getByText("The search may explain the result")).toBeInTheDocument();
    expect(selection.getByRole("group", { name: "Runs counted: 45 (5 here, 40 earlier)" })).toBeInTheDocument();
    expect(selection.getByRole("group", { name: "Sharpe expected from luck alone: 1.62" })).toBeInTheDocument();
    expect(selection.getByRole("group", { name: "Chance it is above that level: 43.7%" })).toBeInTheDocument();
    expect(selection.getByRole("group", { name: "Chance it is above zero, taken alone: 92.6%" })).toBeInTheDocument();
    expect(selection.getByText("Sharpe ratios here are measured on returns between weekday closes.")).toBeInTheDocument();
    expect(selection.getByTestId("strategy-builder-sweep-stability")).toHaveTextContent(
      "One step away from the best values, the weakest neighbour keeps 19% of the best objective. 1 neighbouring run produced no figure and is not compared."
    );
    const neighbours = selection.getByRole("table", { name: "Runs one step from the best" });
    expect(within(neighbours).getAllByRole("row")).toHaveLength(4);
    expect(within(neighbours).getByRole("row", { name: /threshold 2 3 \+800\.00 19\.0%/ })).toBeInTheDocument();

    const overfitting = within(selection.getByTestId("strategy-builder-sweep-overfitting"));
    expect(overfitting.getByText("The choice did not hold up on the other half")).toBeInTheDocument();
    expect(overfitting.getByRole("group", { name: "Half-and-half splits: 12,870 of 16 blocks" })).toBeInTheDocument();
    expect(overfitting.getByRole("group", { name: "Chosen run at or below the median elsewhere: 62.0%" })).toBeInTheDocument();
    expect(overfitting.getByRole("group", { name: "Same run's Sharpe on the other half: -0.25" })).toBeInTheDocument();
    expect(overfitting.getByText("The weekday returns are cut into an even number of equal, consecutive blocks.")).toBeInTheDocument();
  });

  it("reuses the backtest settings: marks what is wrong with them, and sends the dividend choice", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderSweep).mockResolvedValue({ validation: runnable, objective: "RuleContribution", runs: [], bestRun: null });
    await openStudies(user, { dates: false });
    await user.click(studies().getByRole("checkbox", { name: "Vary window" }));
    await user.type(studies().getByLabelText("Values for window"), "10");

    const run = studies().getByRole("button", { name: /Run parameter sweep/ });
    await user.click(run);
    expect(runStrategyBuilderSweep).not.toHaveBeenCalled();
    expect(studies().getByRole("alert")).toHaveTextContent(STUDY_SETTINGS_INVALID);
    expect(screen.getByText("Choose the first day.")).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-01" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-12-31" } });
    const stored = screen.getByRole("checkbox", { name: /Use imported dividend histories/ });
    expect(stored).toBeChecked();
    await user.click(stored);
    await user.click(run);
    await waitFor(() => expect(runStrategyBuilderSweep).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderSweep).mock.calls[0][0]).toEqual({
      backtest: { ...backtestRequest, useStoredDividends: false },
      parameters: [{ name: "window", values: [10] }],
      objective: "RuleContribution"
    });
    expect(screen.queryByText("Choose the first day.")).not.toBeInTheDocument();
  });

  it("shows a refused sweep's error and findings, and reports a role that cannot run studies", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderSweep).mockResolvedValueOnce({
      validation: { isRunnable: false, diagnostics: [{ severity: "Error", path: "series[0].expression", message: "Unknown function 'bogus'." }] },
      objective: "RuleContribution",
      error: "The definition has errors and cannot be run.",
      warnings: ["Checked without the Security Master."]
    });
    await openStudies(user);
    await user.click(studies().getByRole("checkbox", { name: "Vary window" }));
    await user.type(studies().getByLabelText("Values for window"), "10, 20");
    const run = studies().getByRole("button", { name: /Run parameter sweep/ });
    await user.click(run);

    const refusal = await studies().findByText("The definition has errors and cannot be run.");
    expect(refusal.closest("[role=alert]")).toHaveTextContent("The sweep did not complete");
    expect(studies().getByText("series[0].expression: Unknown function 'bogus'.")).toBeInTheDocument();
    expect(studies().getByText("Checked without the Security Master.")).toBeInTheDocument();
    expect(studies().queryByRole("table", { name: "Sweep combinations" })).not.toBeInTheDocument();

    vi.mocked(runStrategyBuilderSweep).mockRejectedValueOnce(new ApiError({ path: "/x", status: 403 }));
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    const denied = await studies().findByText(/cannot save, delete or backtest them/);
    expect(denied.closest("[role=alert]")).toHaveTextContent("The sweep could not be run");
    expect(screen.queryByTestId("strategy-builder-sweep-results")).not.toBeInTheDocument();
  });

  it("holds every run button while a study is in flight and says it can take a while", async () => {
    const user = userEvent.setup();
    const pending = deferred<StrategyBuilderSweepResponse>();
    vi.mocked(runStrategyBuilderSweep).mockReturnValue(pending.promise);
    await openStudies(user);
    await user.click(studies().getByRole("checkbox", { name: "Vary window" }));
    await user.type(studies().getByLabelText("Values for window"), "10, 20");
    await user.click(studies().getByRole("button", { name: /Run parameter sweep/ }));

    expect(await studies().findByText(STUDY_RUNNING_STATUS)).toBeInTheDocument();
    expect(studies().getByRole("button", { name: /Running sweep/ })).toBeDisabled();
    expect(studies().getByRole("tab", { name: "Walk-forward" })).toBeDisabled();
    expect(studies().getByRole("tab", { name: "Cost sensitivity" })).toBeDisabled();
    expect(screen.getByRole("button", { name: /Run research backtest/ })).toBeDisabled();
    fireEvent.submit(studies().getByRole("form", { name: "Parameter sweep settings" }));
    expect(runStrategyBuilderSweep).toHaveBeenCalledTimes(1);

    pending.resolve(sweepResponse);
    await screen.findByTestId("strategy-builder-sweep-results");
    expect(studies().queryByText(STUDY_RUNNING_STATUS)).not.toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole("button", { name: /Run research backtest/ })).toBeEnabled());
    expect(studies().getByRole("tab", { name: "Walk-forward" })).toBeEnabled();
  });
});

describe("Strategy Builder studies: walk-forward", () => {
  it("takes a rolling pair selection into a separate fixed backtest only after explicit editing", async () => {
    const user = userEvent.setup();
    const periods = [
      ["2024-01-01", "2024-06-28", "2024-06-29", "2024-09-29"],
      ["2024-04-03", "2024-09-29", "2024-09-30", "2024-12-31"]
    ];
    const observations = periods.map(([trainFrom, trainTo, testFrom, testTo], index) => ({
      index, trainFrom, trainTo, testFrom, testTo, selectedParameters: { window: index ? 20 : 10 },
      trainObjective: 50, testObjective: index ? -5 : 15, tradingDays: 62, netPnl: 100,
      trainRunsFailed: 0, status: "Measured" as const, result: index ? -5 : 15,
      ruleContribution: index ? -5 : 15, withoutWindow: index ? 15 : -5
    }));
    vi.mocked(runStrategyBuilderWalkForward).mockResolvedValue({
      validation: runnable, objective: "RuleContribution", outOfSampleClosedTrades: 12,
      windows: observations.map(row => ({
        ...row, test: { ...researchRun(row.selectedParameters, row.result, 100, row.result),
          summary: { netPnl: 100, tradingDays: 62 } as StrategyBuilderBacktestSummary }
      })),
      diagnostics: { windows: observations, basis: "RuleContribution", datasetIdentity: null, complete: true,
        total: 10, strongestIndex: 0, withoutStrongest: -5, dependsOnStrongest: true,
        pairedObjectives: 2, measuredWindows: 2, positiveWindows: 1 }
    });
    vi.mocked(runStrategyBuilderBacktest).mockResolvedValue({ validation: runnable, error: "Synthetic feed unavailable" });
    await openStudies(user);
    await user.click(studies().getByRole("tab", { name: "Walk-forward" }));
    await user.click(studies().getByRole("checkbox", { name: "Vary window" }));
    const update = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });
    update("Values for window", "10, 20");
    update("Training period (days)", "180");
    update("Test period (days)", "93");
    await user.click(studies().getByRole("button", { name: /Run walk-forward study/ }));
    const copy = { name: "Copy window = 10 to editor" };
    await studies().findByRole("button", copy);
    expect(studies().getByText(/Selection changed in 1 of 1/)).toBeInTheDocument();
    for (const [label, edit, original] of [
      ["Test period (days)", "90", "93"], ["Values for window", "10, 30", "10, 20"],
      ["To date", "2024-12-30", "2024-12-31"],
      ["Choose in training, and report in testing, by", "NetPnl", "RuleContribution"]
    ]) {
      update(label, edit);
      expect(studies().queryByRole("button", copy)).not.toBeInTheDocument();
      expect(studies().getByText("Walk-forward inputs have changed")).toBeInTheDocument();
      update(label, original);
    }
    await user.click(studies().getByRole("button", copy));
    expect(studies().queryByRole("button", copy)).not.toBeInTheDocument();
    expect(screen.getByText("Unsaved changes")).toBeInTheDocument();
    expect(runStrategyBuilderBacktest).not.toHaveBeenCalled();
    expect(runStrategyBuilderWalkForward).toHaveBeenCalledTimes(1);
    const backtest = screen.getByRole("button", { name: /Run research backtest/ });
    await waitFor(() => expect(backtest).toBeEnabled());
    await user.click(backtest);
    await waitFor(() => expect(runStrategyBuilderBacktest).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderBacktest).mock.calls[0][0]).toEqual({
      ...backtestRequest, includeDailySeries: true, definition: { ...definition, parameters: { window: 10, threshold: 1.5 } }
    });
    expect(observations[1].selectedParameters.window).toBe(20);
  });

  it("starts the same study in the background and leaves the page's own run and backtest available", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderWalkForward).mockResolvedValue(walkForwardResponse);
    vi.mocked(startStrategyBuilderStudyRun).mockReturnValue(new Promise(() => undefined));
    await openStudies(user);
    await user.click(studies().getByRole("tab", { name: "Walk-forward" }));
    await user.click(studies().getByRole("checkbox", { name: "Vary window" }));
    await user.type(studies().getByLabelText("Values for window"), "10, 20");
    const background = studies().getByRole("button", { name: "Run in background" });
    fireEvent.change(studies().getByLabelText("Training period (days)"), { target: { value: "9999" } });
    expect(background).toBeDisabled();
    fireEvent.change(studies().getByLabelText("Training period (days)"), { target: { value: "180" } });
    fireEvent.change(studies().getByLabelText("Test period (days)"), { target: { value: "60" } });
    await waitFor(() => expect(background).toBeEnabled());

    await user.click(background);

    await waitFor(() => expect(startStrategyBuilderStudyRun).toHaveBeenCalledTimes(1));
    expect(runStrategyBuilderWalkForward).not.toHaveBeenCalled();
    expect(screen.getByRole("button", { name: /Run research backtest/ })).toBeEnabled();
    const inline = studies().getByRole("button", { name: /Run walk-forward study/ });
    expect(inline).toBeEnabled();
    await user.click(inline);
    await waitFor(() => expect(runStrategyBuilderWalkForward).toHaveBeenCalledTimes(1));
    expect(vi.mocked(startStrategyBuilderStudyRun).mock.calls[0][1]).toEqual(vi.mocked(runStrategyBuilderWalkForward).mock.calls[0][0]);
  });

  it("states windows times runs, posts the periods, and shows out-of-sample totals beside the training figure", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderWalkForward).mockResolvedValue(walkForwardResponse);
    await openStudies(user);
    await user.click(studies().getByRole("tab", { name: "Walk-forward" }));

    await user.click(studies().getByRole("checkbox", { name: "Vary window" }));
    await user.type(studies().getByLabelText("Values for window"), "10, 20");
    const training = studies().getByLabelText("Training period (days)");
    await user.clear(training);
    await user.type(training, "180");
    const test = studies().getByLabelText("Test period (days)");
    await user.clear(test);
    await user.type(test, "60");
    expect(studies().getByTestId("study-plan")).toHaveTextContent("4 windows × (2 combinations in training + 1 test run) = 12 backtests of at most 1,000");

    const step = studies().getByLabelText("Step between windows (days)");
    const run = studies().getByRole("button", { name: /Run walk-forward study/ });
    await user.type(step, "30");
    expect(studies().getByText(/A step shorter than the test period would make test periods overlap/)).toBeInTheDocument();
    expect(run).toBeDisabled();
    await user.clear(step);

    await user.click(studies().getByRole("checkbox", { name: /Anchor training at the start of the window/ }));
    await user.selectOptions(studies().getByLabelText("Choose in training, and report in testing, by"), "SharpeRatio");
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);

    await waitFor(() => expect(runStrategyBuilderWalkForward).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderWalkForward).mock.calls[0][0]).toEqual({
      backtest: backtestRequest,
      parameters: [{ name: "window", values: [10, 20] }],
      trainingDays: 180, testDays: 60, stepDays: 0, anchoredTraining: true,
      objective: "SharpeRatio"
    });

    const results = within(await screen.findByTestId("strategy-builder-walk-forward-results"));
    expect(results.getByRole("group", { name: "Out-of-sample net P&L: +700.00" })).toBeInTheDocument();
    expect(results.getByRole("group", { name: "Out-of-sample rule contribution: +200.00" })).toBeInTheDocument();
    expect(results.getByRole("group", { name: "Out-of-sample closed trades: 12" })).toBeInTheDocument();
    expect(results.getByRole("group", { name: "Out-of-sample win rate: 58.3%" })).toBeInTheDocument();

    const comparison = within(results.getByRole("region", { name: "Training against out of sample" }));
    expect(comparison.getByRole("group", { name: "Mean training objective: +1,000.00" })).toBeInTheDocument();
    expect(comparison.getByRole("group", { name: "Mean test objective: +100.00" })).toBeInTheDocument();
    expect(comparison.getByTestId("strategy-builder-walk-forward-drop-off")).toHaveTextContent(
      "Out of sample, the mean objective (Rule contribution) was 900.00 lower than in training. The chosen parameters kept 10% of their training score."
    );
    expect(results.getByText("One window produced no test result.")).toBeInTheDocument();
    expect(comparison.getByRole("img", { name: "Rule contribution by walk-forward window, training against test" })).toBeInTheDocument();
    expect(comparison.getByRole("table", { name: "Rule contribution by window, training against test" })).toBeInTheDocument();

    const rows = within(results.getByRole("table", { name: "Walk-forward windows" })).getAllByRole("row").slice(1);
    expect(rows).toHaveLength(3);
    expect(rows[0]).toHaveTextContent("2024-01-01 to 2024-06-28");
    expect(rows[0]).toHaveTextContent("2024-06-29 to 2024-08-27");
    for (const figure of ["window = 10", "+1,200.00", "+250.00", "6"]) {
      expect(within(rows[0]!).getAllByText(figure).length).toBeGreaterThan(0);
    }
    expect(within(rows[1]!).getByText("-50.00", { selector: "td:nth-of-type(5), td:nth-of-type(5) *" })).toBeInTheDocument();
    expect(within(rows[1]!).getByText("1 training run failed.")).toBeInTheDocument();
    expect(within(rows[2]!).getByText("Every training run failed.")).toBeInTheDocument();
    expect(within(rows[2]!).getByText("2 training runs failed.")).toBeInTheDocument();
  });

  it("refuses a plan over 1,000 backtests and leaves the count open until the window is chosen", async () => {
    const user = userEvent.setup();
    await openStudies(user, { dates: false });
    await user.click(studies().getByRole("tab", { name: "Walk-forward" }));
    expect(studies().getByTestId("study-plan")).toHaveTextContent("Choose the backtest window above to see how many windows this makes.");

    fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-01" } });
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-12-31" } });
    // With nothing varied each window tests the definition as it is: one training run and one test run.
    expect(studies().getByTestId("study-plan")).toHaveTextContent("1 window × (1 combination in training + 1 test run) = 2 backtests of at most 1,000");

    await user.click(studies().getByRole("checkbox", { name: "Vary window" }));
    await user.type(studies().getByLabelText("From (window)"), "1");
    await user.type(studies().getByLabelText("To (window)"), "200");
    await user.type(studies().getByLabelText("Step (window)"), "1");
    for (const [label, days] of [["Training period (days)", "30"], ["Test period (days)", "30"]] as const) {
      await user.clear(studies().getByLabelText(label));
      await user.type(studies().getByLabelText(label), days);
    }
    expect(studies().getByText(/12 windows of 200 combinations would need 2412 backtests; the limit is 1000/)).toBeInTheDocument();
    expect(studies().getByRole("button", { name: /Run walk-forward study/ })).toBeDisabled();
    expect(runStrategyBuilderWalkForward).not.toHaveBeenCalled();
  });
});

describe("Strategy Builder studies: cost sensitivity", () => {
  it("posts the default ladder and states the breakeven above the table and chart", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderCostSensitivity).mockResolvedValue(costResponse);
    await openStudies(user);
    await user.click(studies().getByRole("tab", { name: "Cost sensitivity" }));

    expect(studies().getByLabelText("Slippage levels (bps)")).toHaveValue("0, 2, 5, 10, 20, 50");
    expect(studies().getByTestId("study-plan")).toHaveTextContent("6 levels of at most 12");
    await user.click(studies().getByRole("button", { name: /Run cost sensitivity/ }));

    await waitFor(() => expect(runStrategyBuilderCostSensitivity).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderCostSensitivity).mock.calls[0][0]).toEqual({
      backtest: backtestRequest,
      slippageBasisPoints: [0, 2, 5, 10, 20, 50]
    });

    const results = within(await screen.findByTestId("strategy-builder-cost-results"));
    const breakeven = within(results.getByTestId("strategy-builder-cost-breakeven"));
    expect(breakeven.getByText("Breakeven slippage: 12.5 bp")).toBeInTheDocument();
    expect(breakeven.getByText(/the trade rules stop adding anything over the baseline/)).toBeInTheDocument();
    expect(results.getByText(SLIPPAGE_NOTE)).toBeInTheDocument();
    expect(results.getByRole("img", { name: "Rule contribution by slippage level" })).toBeInTheDocument();

    const rows = within(results.getByRole("table", { name: "Results by slippage level" })).getAllByRole("row").slice(1);
    expect(rows.map((row) => within(row).getByRole("rowheader").textContent)).toEqual(["0 bp", "10 bp", "20 bp"]);
    for (const figure of ["-300.00", "+60.00", "66.7%", "+1.25%"]) {
      expect(within(rows[2]!).getByText(figure)).toBeInTheDocument();
    }
  });

  it("explains why there is no breakeven, and validates the levels before sending", async () => {
    const user = userEvent.setup();
    const reason = "The result stays positive up to the most expensive level tested (20 bp).";
    vi.mocked(runStrategyBuilderCostSensitivity).mockResolvedValue({
      ...costResponse,
      runs: costResponse.runs?.slice(0, 2),
      breakevenSlippageBasisPoints: null,
      warnings: [reason, SLIPPAGE_NOTE]
    });
    await openStudies(user);
    await user.click(studies().getByRole("tab", { name: "Cost sensitivity" }));

    const levels = studies().getByLabelText("Slippage levels (bps)");
    const run = studies().getByRole("button", { name: /Run cost sensitivity/ });
    await user.clear(levels);
    expect(studies().getByText("Enter at least one slippage level.")).toBeInTheDocument();
    expect(run).toBeDisabled();
    await user.type(levels, "0, 1500");
    expect(studies().getByText("Each level must be between 0 and 1000 basis points.")).toBeInTheDocument();
    await user.clear(levels);
    await user.type(levels, "0,1,2,3,4,5,6,7,8,9,10,11,12");
    expect(studies().getByText("At most 12 slippage levels can be tested at once; 13 are listed.")).toBeInTheDocument();
    expect(run).toBeDisabled();
    expect(runStrategyBuilderCostSensitivity).not.toHaveBeenCalled();

    await user.clear(levels);
    await user.type(levels, "20, 0");
    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);
    await waitFor(() => expect(runStrategyBuilderCostSensitivity).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderCostSensitivity).mock.calls[0][0].slippageBasisPoints).toEqual([0, 20]);

    const results = within(await screen.findByTestId("strategy-builder-cost-results"));
    const breakeven = within(results.getByTestId("strategy-builder-cost-breakeven"));
    expect(breakeven.getByText("No breakeven slippage among the tested levels")).toBeInTheDocument();
    expect(breakeven.getByText(reason)).toBeInTheDocument();
    // The reason is stated once, in the callout; the remaining warning stays in the list.
    expect(results.getAllByText(reason)).toHaveLength(1);
    expect(results.getByText(SLIPPAGE_NOTE)).toBeInTheDocument();
  });

  it("has no accessibility violations with results on screen", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderCostSensitivity).mockResolvedValue(costResponse);
    await openStudies(user);
    await user.click(studies().getByRole("tab", { name: "Cost sensitivity" }));
    await user.click(studies().getByRole("button", { name: /Run cost sensitivity/ }));
    await screen.findByTestId("strategy-builder-cost-results");
    expect((await axe(screen.getByTestId("strategy-builder-studies"))).violations).toEqual([]);
  });
});
