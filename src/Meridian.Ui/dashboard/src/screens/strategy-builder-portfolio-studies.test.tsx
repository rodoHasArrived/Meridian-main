import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import {
  getStrategyBuilderCatalog,
  getStrategyBuilderDefinition,
  getStrategyBuilderDefinitions,
  getStrategyBuilderDividends,
  getStrategyBuilderExamples,
  runStrategyBuilderBacktest,
  runStrategyBuilderCombination,
  runStrategyBuilderPeriods,
  validateStrategyBuilderDefinition
} from "@/lib/api";
import type {
  StrategyBuilderCombinationResponse,
  StrategyBuilderPeriodResponse,
  StrategyBuilderValidation,
  StrategyDefinition
} from "@/types";
import { COMBINATION_STALE_DETAIL, PERIOD_STALE_DETAIL, STUDY_STALE_TITLE } from "./strategy-builder-screen.copy";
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

const trend: StrategyDefinition = { ...definition, name: "Trend", instruments: [{ alias: "S", symbol: "SPY", constants: {} }], baseAllocations: [{ instrument: "S", weight: 1 }] };

const runnable: StrategyBuilderValidation = { isRunnable: true, diagnostics: [] };

const backtestRequest = {
  definition, from: "2024-01-01", to: "2024-12-31", initialCash: 100000, maxParticipationRate: 0.1,
  slippageBasisPoints: 5, commissionPerShare: 0.005, commissionMinimum: 1, corporateActions: "SecurityMaster", useStoredDividends: true
};

function period(label: string, netPnl: number, ruleContribution: number) {
  return {
    label, from: `${label}-01-02`, to: `${label}-12-31`, isPartial: label === "2023", startEquity: 100_000, endEquity: 100_000 + netPnl, netPnl,
    return: netPnl / 100_000, baselineNetPnl: netPnl - ruleContribution, ruleContribution, maxDrawdownPercent: 0.04, closedTrades: 3, wins: 2, closedTradePnl: 120
  };
}

const periodResponse: StrategyBuilderPeriodResponse = {
  validation: runnable,
  period: "Quarter",
  periods: [period("2021", 900, 400), period("2022", -200, -300), period("2023", 2_500, 2_000)],
  concentration: { measure: "RuleContribution", total: 2_100, positivePeriods: 2, bestPeriod: 2, worstPeriod: 1, totalWithoutBest: 100, bestShareOfGains: 2_000 / 2_400 },
  warnings: ["The best quarter is picked out after the fact."]
};

const combinationResponse: StrategyBuilderCombinationResponse = {
  validation: runnable,
  sleeves: [
    {
      label: "Pair rotation", capital: 60_000, capitalShare: 0.6, symbols: ["AAA", "BBB"], carriedDays: 0, pnlShare: 0.75, riskShare: 0.9,
      annualizedVolatility: 0.2, maxDrawdownAmount: 4_000, summary: { netPnl: 3_000 } as never, returnStatistics: { annualizedSharpe: 1.1 } as never
    },
    {
      label: "Trend", capital: 40_000, capitalShare: 0.4, symbols: ["AAA", "SPY"], carriedDays: 0, pnlShare: 0.25, riskShare: 0.1,
      annualizedVolatility: 0.1, maxDrawdownAmount: 1_500, summary: { netPnl: 1_000 } as never
    }
  ],
  combined: {
    initialCapital: 100_000, finalEquity: 104_000, netPnl: 4_000, totalReturn: 0.04, maxDrawdownAmount: 4_400, maxDrawdownPercent: 0.043,
    annualizedVolatility: 0.128, weightedSleeveVolatility: 0.16, diversificationRatio: 1.25, sumOfSleeveDrawdowns: 5_500, drawdownOverlap: 0.8,
    returnStatistics: { annualizedSharpe: 1.4 } as never
  },
  correlations: [{ first: 0, second: 1, correlation: 0.2, observations: 250 }],
  equity: [
    { date: "2024-01-02", equity: 100_500, sleeves: [60_300, 40_200] },
    { date: "2024-01-03", equity: 104_000, sleeves: [63_000, 41_000] }
  ],
  sharedInstruments: [{ symbol: "AAA", sleeves: ["Pair rotation", "Trend"], offsettingDays: 2, offsettingShares: 150, offsettingNotional: 3_015.5 }],
  method: ["Each sleeve is its own backtest on its own starting cash."],
  warnings: ["AAA is named by more than one sleeve."]
};

function studies() {
  return within(screen.getByTestId("strategy-builder-studies"));
}

async function openStudies(user: ReturnType<typeof userEvent.setup>, tab: string) {
  render(<MemoryRouter><StrategyBuilderScreen /></MemoryRouter>);
  await user.click(await screen.findByRole("button", { name: "Load example: Pair rotation" }));
  await within(screen.getByTestId("strategy-builder-validation")).findByText("Runnable");
  // The previous definition's badge stays visible while the example is being checked.
  const backtest = within(screen.getByTestId("strategy-builder-backtest"));
  await waitFor(() => expect(backtest.getByRole("button", { name: /Run research backtest/ })).toBeEnabled());
  fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-01" } });
  fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-12-31" } });
  await user.click(studies().getByRole("tab", { name: tab }));
}

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getStrategyBuilderCatalog).mockResolvedValue({ functions: [], fields: [], variables: [], operators: [] });
  vi.mocked(getStrategyBuilderExamples).mockResolvedValue([{ exampleId: "pair", title: "Pair rotation", summary: "", definition }]);
  vi.mocked(getStrategyBuilderDefinitions).mockResolvedValue([
    { definitionId: "trend", name: "Trend", description: "", version: "1", revision: "r1", updatedAt: "2024-01-01T00:00:00Z", updatedBy: "me", symbols: ["SPY"], ruleCount: 0 }
  ]);
  vi.mocked(getStrategyBuilderDefinition).mockResolvedValue({ definitionId: "trend", revision: "r1", updatedAt: "2024-01-01T00:00:00Z", updatedBy: "me", definition: trend });
  vi.mocked(getStrategyBuilderDividends).mockResolvedValue([]);
  vi.mocked(validateStrategyBuilderDefinition).mockResolvedValue(runnable);
});

describe("Strategy Builder studies: by period", () => {
  it("posts the chosen period with the backtest settings and shows where the result was earned", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderPeriods).mockResolvedValue(periodResponse);
    await openStudies(user, "By period");

    await user.selectOptions(studies().getByLabelText("Split the result by"), "Quarter");
    await user.click(studies().getByRole("button", { name: /Run period study/ }));

    await waitFor(() => expect(runStrategyBuilderPeriods).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderPeriods).mock.calls[0][0]).toEqual({ backtest: backtestRequest, period: "Quarter" });
    expect(runStrategyBuilderBacktest).not.toHaveBeenCalled();

    const results = within(await screen.findByTestId("strategy-builder-period-results"));
    expect(results.getByTestId("strategy-builder-period-headline")).toHaveTextContent("The result does not rest on one quarter");
    expect(results.getByTestId("strategy-builder-period-headline")).toHaveTextContent("without it rule contribution is +100.00 of +2,100.00");
    expect(results.getByText("The best quarter is picked out after the fact.")).toBeInTheDocument();
    expect(results.getByRole("group", { name: "Rule contribution without the best period: +100.00" })).toBeInTheDocument();
    expect(results.getByRole("group", { name: "Periods that gained: 2 of 3" })).toBeInTheDocument();

    const rows = within(results.getByRole("table", { name: "Result by period" })).getAllByRole("row").slice(1);
    expect(rows).toHaveLength(3);
    expect(within(rows[1]!).getByText("Worst")).toBeInTheDocument();
    expect(within(rows[1]!).getByText("-300.00")).toBeInTheDocument();
    expect(within(rows[2]!).getByText("Best")).toBeInTheDocument();
    expect(within(rows[2]!).getByText("Part")).toBeInTheDocument();
    expect(within(rows[2]!).getByText("+2,000.00")).toBeInTheDocument();
    expect(within(rows[2]!).getByText("+500.00")).toBeInTheDocument();

    // The table describes quarters over 2024 at 5 bp; a different period or window is another study.
    expect(results.queryByText(STUDY_STALE_TITLE)).not.toBeInTheDocument();
    await user.selectOptions(studies().getByLabelText("Split the result by"), "Month");
    expect(await results.findByText(PERIOD_STALE_DETAIL)).toBeInTheDocument();
    await user.selectOptions(studies().getByLabelText("Split the result by"), "Quarter");
    await waitFor(() => expect(results.queryByText(STUDY_STALE_TITLE)).not.toBeInTheDocument());
    fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-06-30" } });
    expect(await results.findByText(STUDY_STALE_TITLE)).toBeInTheDocument();
  });

  it("shows why a refused study did not run", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderPeriods).mockResolvedValue({ validation: runnable, period: "Year", error: "No stored daily bars for BBB." });
    await openStudies(user, "By period");

    await user.click(studies().getByRole("button", { name: /Run period study/ }));

    const results = within(await screen.findByTestId("strategy-builder-period-results"));
    expect(results.getByRole("alert")).toHaveTextContent("The period study did not complete");
    expect(results.getByRole("alert")).toHaveTextContent("No stored daily bars for BBB.");
    expect(results.queryByRole("table")).not.toBeInTheDocument();
  });
});

describe("Strategy Builder studies: combine", () => {
  it("needs a second sleeve, then posts each sleeve with the shared settings and its own capital", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderCombination).mockResolvedValue(combinationResponse);
    await openStudies(user, "Combine");

    const run = studies().getByRole("button", { name: /Run combination/ });
    expect(run).toBeDisabled();
    expect(studies().getByText("Add at least one saved definition to combine with this one.")).toBeInTheDocument();

    await user.click(studies().getByRole("button", { name: /Add a saved definition/ }));
    expect(studies().getByText("Choose a saved definition.")).toBeInTheDocument();
    expect(run).toBeDisabled();

    await user.selectOptions(studies().getByLabelText("Saved definition for sleeve 2"), "trend");
    const ownCapital = studies().getByLabelText("Capital for the definition in the editor");
    await user.clear(ownCapital);
    await user.type(ownCapital, "60000");
    const secondCapital = studies().getByLabelText("Capital for sleeve 2");
    await user.clear(secondCapital);
    await user.type(secondCapital, "40000");
    expect(studies().getByTestId("study-plan")).toHaveTextContent("2 sleeves on 100,000.00 in total: Pair rotation 60.0%, Trend 40.0%");

    await waitFor(() => expect(run).toBeEnabled());
    await user.click(run);

    await waitFor(() => expect(runStrategyBuilderCombination).toHaveBeenCalledTimes(1));
    expect(vi.mocked(getStrategyBuilderDefinition).mock.calls[0][0]).toBe("trend");
    expect(vi.mocked(runStrategyBuilderCombination).mock.calls[0][0]).toEqual({
      sleeves: [
        { label: "Pair rotation", backtest: { ...backtestRequest, initialCash: 60000 } },
        { label: "Trend", backtest: { ...backtestRequest, definition: trend, initialCash: 40000 } }
      ]
    });

    const results = within(await screen.findByTestId("strategy-builder-combination-results"));
    expect(results.getByTestId("strategy-builder-combination-headline")).toHaveTextContent("Holding these together removed 20.0% of the volatility");
    expect(results.getByRole("group", { name: "Combined net P&L: +4,000.00" })).toBeInTheDocument();
    expect(results.getByRole("group", { name: "Diversification ratio: 1.25" })).toBeInTheDocument();
    expect(results.getByText("AAA is named by more than one sleeve.")).toBeInTheDocument();

    const sleeves = within(results.getByRole("table", { name: "Sleeves" })).getAllByRole("row").slice(1);
    expect(sleeves).toHaveLength(2);
    for (const figure of ["Pair rotation", "60.0%", "90.0%", "+3,000.00", "75.0%", "AAA, BBB"]) {
      expect(within(sleeves[0]!).getAllByText(figure).length).toBeGreaterThan(0);
    }

    const pairs = within(results.getByRole("table", { name: "How the sleeves moved together" }));
    expect(pairs.getByText("Pair rotation and Trend")).toBeInTheDocument();
    expect(pairs.getByText("+0.20")).toBeInTheDocument();

    expect(results.getByTestId("strategy-builder-combination-shared")).toHaveTextContent(
      "AAA: Pair rotation, Trend. On 2 days one sleeve bought what another sold: 150 shares, about 3,015.50."
    );
    expect(results.getByText("Each sleeve is its own backtest on its own starting cash.")).toBeInTheDocument();

    // The result describes 60,000 and 40,000; changing a sleeve's capital marks it as out of date.
    expect(results.queryByText(STUDY_STALE_TITLE)).not.toBeInTheDocument();
    await user.type(studies().getByLabelText("Capital for sleeve 2"), "0");
    expect(await results.findByText(STUDY_STALE_TITLE)).toBeInTheDocument();
    expect(results.getByText(COMBINATION_STALE_DETAIL)).toBeInTheDocument();
  });

  it("sends nothing when a saved definition cannot be read, and says which sleeve", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderDefinition).mockResolvedValue({} as never);
    await openStudies(user, "Combine");
    await user.click(studies().getByRole("button", { name: /Add a saved definition/ }));
    await user.selectOptions(studies().getByLabelText("Saved definition for sleeve 2"), "trend");
    await user.click(studies().getByRole("button", { name: /Run combination/ }));

    expect(await studies().findByText('The saved definition for "Trend" could not be read, so the combination was not sent.')).toBeInTheDocument();
    expect(runStrategyBuilderCombination).not.toHaveBeenCalled();
  });

  it("lists each sleeve's error when the service combines nothing, and removes a sleeve", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderCombination).mockResolvedValue({
      validation: runnable,
      sleeves: [
        { label: "Pair rotation", capital: 100_000, capitalShare: 0.5, symbols: ["AAA", "BBB"], carriedDays: 0, summary: { netPnl: 10 } as never },
        { label: "Trend", capital: 100_000, capitalShare: 0.5, symbols: ["SPY"], carriedDays: 0, error: "No stored daily bars for SPY." }
      ],
      error: "Trend could not be run, so nothing was combined."
    });
    await openStudies(user, "Combine");
    await user.click(studies().getByRole("button", { name: /Add a saved definition/ }));
    await user.selectOptions(studies().getByLabelText("Saved definition for sleeve 2"), "trend");
    await user.click(studies().getByRole("button", { name: /Run combination/ }));

    const results = within(await screen.findByTestId("strategy-builder-combination-results"));
    expect(results.getByRole("alert")).toHaveTextContent("Trend could not be run, so nothing was combined.");
    expect(results.getByText("No stored daily bars for SPY.")).toBeInTheDocument();
    expect(results.queryByRole("table", { name: "How the sleeves moved together" })).not.toBeInTheDocument();

    await user.click(studies().getByRole("button", { name: "Remove sleeve 2" }));
    expect(studies().queryByLabelText("Saved definition for sleeve 2")).not.toBeInTheDocument();
    expect(studies().getByRole("button", { name: /Run combination/ })).toBeDisabled();
  });

  it("has no accessibility violations with results on screen", async () => {
    const user = userEvent.setup();
    vi.mocked(runStrategyBuilderCombination).mockResolvedValue(combinationResponse);
    await openStudies(user, "Combine");
    await user.click(studies().getByRole("button", { name: /Add a saved definition/ }));
    await user.selectOptions(studies().getByLabelText("Saved definition for sleeve 2"), "trend");
    await user.click(studies().getByRole("button", { name: /Run combination/ }));
    await screen.findByTestId("strategy-builder-combination-results");
    expect((await axe(screen.getByTestId("strategy-builder-studies"))).violations).toEqual([]);
  });
});
