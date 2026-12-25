import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import {
  getStrategyBuilderCatalog,
  getStrategyBuilderDefinitions,
  getStrategyBuilderDividends,
  getStrategyBuilderExamples,
  runStrategyBuilderBacktest,
  runStrategyBuilderPlacebo,
  validateStrategyBuilderDefinition
} from "@/lib/api";
import type { StrategyBuilderPlaceboResponse, StrategyBuilderValidation, StrategyDefinition } from "@/types";
import { PLACEBO_LIMITS, PLACEBO_STALE_DETAIL } from "./strategy-builder-screen.copy";
import { StrategyBuilderScreen } from "./strategy-builder-screen";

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
    getStrategyBuilderExamples: vi.fn(),
    importStrategyBuilderDividends: vi.fn(),
    readStrategyBuilderSaveConflict: actual.readStrategyBuilderSaveConflict,
    runStrategyBuilderBacktest: vi.fn(),
    runStrategyBuilderCombination: vi.fn(),
    runStrategyBuilderCostSensitivity: vi.fn(),
    runStrategyBuilderPeriods: vi.fn(),
    runStrategyBuilderPlacebo: vi.fn(),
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
  parameters: {},
  series: [],
  baseAllocations: [{ instrument: "A", weight: 0.5 }],
  rules: [],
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

const reason = "The 24 trades returned 1.25% each on average from close to close; the same trades entered on random dates returned 0.20%. "
  + "3 of 500 random-timing draws did as well (one-sided p = 0.008), so in this sample the entry dates did better than chance would usually give.";

const placeboResponse: StrategyBuilderPlaceboResponse = {
  validation: runnable,
  result: {
    tradesCompared: 24, excludedTrades: 1, sessions: 250, draws: 500, seed: 42,
    actualMeanReturn: 0.0125, realizedNetMeanReturn: 0.0091,
    placeboMeanReturn: 0.002, placeboMedian: 0.0019, placeboP05: -0.004, placeboP95: 0.008, placeboStandardDeviation: 0.0036,
    timingContribution: 0.0105, drawsAtOrAboveActual: 3, drawsAtOrBelowActual: 497, pValue: 4 / 501, lowerTailPValue: 498 / 501,
    histogram: [{ lower: -0.01, upper: 0, count: 150 }, { lower: 0, upper: 0.01, count: 325 }, { lower: 0.01, upper: 0.02, count: 25 }],
    actualPosition: "WithinRange", actualBin: 2, reading: "BeatsRandomTiming", reason
  },
  method: ["Each closed trade keeps its instruments, sides, leg weights and holding length."],
  warnings: ["1 of the run's 25 closed trades was left out of the comparison and is not counted as a zero return."]
};

function studies() {
  return within(screen.getByTestId("strategy-builder-studies"));
}

async function openPlacebo(user: ReturnType<typeof userEvent.setup>) {
  render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
  await user.click(await screen.findByRole("button", { name: "Load example: Pair rotation" }));
  await within(screen.getByTestId("strategy-builder-validation")).findByText("Runnable");
  // The previous definition's badge stays visible while the example is being checked.
  const backtest = within(screen.getByTestId("strategy-builder-backtest"));
  await waitFor(() => expect(backtest.getByRole("button", { name: /Run research backtest/ })).toBeEnabled());
  fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-01" } });
  fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-12-31" } });
  await user.click(studies().getByRole("tab", { name: "Placebo" }));
}

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getStrategyBuilderCatalog).mockResolvedValue({ functions: [], fields: [], variables: [], operators: [] });
  vi.mocked(getStrategyBuilderExamples).mockResolvedValue([{ exampleId: "pair", title: "Pair rotation", summary: "", definition }]);
  vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([]);
  vi.mocked(getStrategyBuilderDividends).mockResolvedValue([]);
  vi.mocked(validateStrategyBuilderDefinition).mockResolvedValue(runnable);
});

describe("Strategy Builder studies: placebo", () => {
  it("posts the draws and seed with the backtest settings and shows the comparison with its limits", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderPlacebo).mockResolvedValue(placeboResponse);
    await openPlacebo(user);

    expect(studies().getByTestId("strategy-builder-placebo-empty")).toHaveTextContent("No comparison has been run.");
    expect(studies().getByLabelText("Random draws")).toHaveValue("1000");
    expect(studies().getByLabelText("Seed")).toHaveValue("20261220");
    expect(studies().getByTestId("study-plan")).toHaveTextContent("One backtest, then 1,000 random-timing draws");

    fireEvent.change(studies().getByLabelText("Random draws"), { target: { value: "500" } });
    fireEvent.change(studies().getByLabelText("Seed"), { target: { value: "42" } });
    await user.click(studies().getByRole("button", { name: /Run placebo comparison/ }));

    await waitFor(() => expect(runStrategyBuilderPlacebo).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderPlacebo).mock.calls[0]![0]).toEqual({ backtest: backtestRequest, draws: 500, seed: 42 });
    expect(runStrategyBuilderBacktest).not.toHaveBeenCalled();

    const results = within(await screen.findByTestId("strategy-builder-placebo-results"));
    expect(screen.queryByTestId("strategy-builder-placebo-empty")).not.toBeInTheDocument();
    const headline = results.getByTestId("strategy-builder-placebo-headline");
    expect(headline).toHaveTextContent("In this sample, the entry dates did better than random ones");
    expect(headline).toHaveTextContent(reason);

    const rows = within(results.getByRole("table", { name: "Actual timing against random timing" })).getAllByRole("row").slice(1);
    expect(rows).toHaveLength(7);
    expect(rows[0]).toHaveTextContent("Actual mean return per trade");
    expect(rows[0]).toHaveTextContent("+1.25%");
    expect(rows[1]).toHaveTextContent("+0.20%");
    expect(rows[2]).toHaveTextContent("-0.40% to +0.80%");
    expect(rows[3]).toHaveTextContent("+1.05%");
    expect(rows[4]).toHaveTextContent("0.0080");
    expect(rows[4]).toHaveTextContent("it cannot be lower than 1 in 501");
    expect(rows[5]).toHaveTextContent("1 closed trade was left out");
    expect(rows[6]).toHaveTextContent("+0.91%");
    expect(rows[6]).toHaveTextContent("For reference only");

    const chart = results.getByRole("img", { name: "Random-timing draws by mean return per trade" });
    expect(chart).toHaveAccessibleDescription(/The actual \+1\.25% lies inside the range of the draws\./);
    expect(within(chart).getByText("Actual +1.25%")).toBeInTheDocument();
    const alternative = within(results.getByRole("table", { name: "Random-timing draws by mean return per trade" })).getAllByRole("row").slice(1);
    expect(alternative).toHaveLength(3);
    expect(alternative[2]).toHaveTextContent("Yes");

    expect(results.getByTestId("strategy-builder-placebo-limits")).toHaveTextContent(PLACEBO_LIMITS);
    expect(PLACEBO_LIMITS).toContain("not a forecast");
    expect(PLACEBO_LIMITS).toContain("does not correct for how many rule variants were tried");
    expect(results.getByText("1 of the run's 25 closed trades was left out of the comparison and is not counted as a zero return.")).toBeInTheDocument();
    expect(results.getByText("Each closed trade keeps its instruments, sides, leg weights and holding length.")).toBeInTheDocument();
    expect((await axe(screen.getByTestId("strategy-builder-studies"))).violations).toEqual([]);

    // The figures describe 500 draws from seed 42 over 2024; other inputs are another comparison.
    expect(results.queryByText(PLACEBO_STALE_DETAIL)).not.toBeInTheDocument();
    fireEvent.change(studies().getByLabelText("Seed"), { target: { value: "43" } });
    expect(await results.findByText(PLACEBO_STALE_DETAIL)).toBeInTheDocument();
    fireEvent.change(studies().getByLabelText("Seed"), { target: { value: "42" } });
    await waitFor(() => expect(results.queryByText(PLACEBO_STALE_DETAIL)).not.toBeInTheDocument());
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-06-30" } });
    expect(await results.findByText(PLACEBO_STALE_DETAIL)).toBeInTheDocument();
  });

  it("does not send draws outside the allowed range", async () => {
    const user = userEvent.setup();
    await openPlacebo(user);

    fireEvent.change(studies().getByLabelText("Random draws"), { target: { value: "50" } });

    expect(studies().getByText("Enter a whole number of draws between 100 and 5,000.")).toBeInTheDocument();
    expect(studies().getByRole("button", { name: /Run placebo comparison/ })).toBeDisabled();
    expect(studies().getByText("Fix the number of draws.")).toBeInTheDocument();
    expect(runStrategyBuilderPlacebo).not.toHaveBeenCalled();
  });

  it("shows why a refused comparison did not run, with no figures", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderPlacebo).mockResolvedValue({
      validation: runnable, error: "A placebo comparison needs at least 10 closed trades; this run closed 3."
    });
    await openPlacebo(user);

    await user.click(studies().getByRole("button", { name: /Run placebo comparison/ }));

    const results = within(await screen.findByTestId("strategy-builder-placebo-results"));
    expect(results.getByRole("alert")).toHaveTextContent("The placebo comparison did not complete");
    expect(results.getByRole("alert")).toHaveTextContent("this run closed 3");
    expect(results.queryByRole("table")).not.toBeInTheDocument();
    expect(results.queryByRole("img")).not.toBeInTheDocument();
    expect(results.queryByTestId("strategy-builder-placebo-headline")).not.toBeInTheDocument();
  });

  it("reports a request that failed before the service answered", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderPlacebo).mockRejectedValue(new Error("network down"));
    await openPlacebo(user);

    await user.click(studies().getByRole("button", { name: /Run placebo comparison/ }));

    expect(await studies().findByText("The placebo comparison could not be run")).toBeInTheDocument();
    expect(screen.queryByTestId("strategy-builder-placebo-results")).not.toBeInTheDocument();
    expect(screen.queryByTestId("strategy-builder-placebo-empty")).not.toBeInTheDocument();
  });
});
