import { describe, expect, it } from "vitest";
import type { StrategyBuilderResearchRun } from "@/types";
import {
  buildNeighbourRows,
  describeOverfitting,
  describeSelection,
  describeStability,
  parsePriorTrials,
  buildCostChart,
  buildCostRows,
  buildSweepGrid,
  buildSweepRows,
  buildWalkForwardRows,
  countWalkForwardWindows,
  createParameterRangeDraft,
  createWalkForwardForm,
  describeDropOff,
  formatObjective,
  MAX_SWEEP_COMBINATIONS,
  parseParameterValues,
  parseSlippageLevels,
  planParameterRanges,
  planSweep,
  planWalkForward,
  sweepParameterNames
} from "./strategy-builder-studies.view-model";

const draft = (patch: Partial<ReturnType<typeof createParameterRangeDraft>>) => ({ ...createParameterRangeDraft(), selected: true, ...patch });

function run(parameters: Record<string, number>, objective: number | null, extra: Partial<StrategyBuilderResearchRun> = {}): StrategyBuilderResearchRun {
  return { parameters, objective, ruleContribution: objective, ...extra };
}

describe("parameter values", () => {
  it("reads a list, a range, or both, as distinct ascending values", () => {
    expect(parseParameterValues(draft({ values: "30, 10; 20 10" }))).toEqual({ values: [10, 20, 30], error: null });
    expect(parseParameterValues(draft({ from: "1", to: "2", step: "0.5" }))).toEqual({ values: [1, 1.5, 2], error: null });
    expect(parseParameterValues(draft({ values: "5, 1", from: "1", to: "3", step: "1" }))).toEqual({ values: [1, 2, 3, 5], error: null });
  });

  it("does not let a fractional step drift or overshoot the end", () => {
    expect(parseParameterValues(draft({ from: "0.1", to: "0.5", step: "0.1" })).values).toEqual([0.1, 0.2, 0.3, 0.4, 0.5]);
    expect(parseParameterValues(draft({ from: "1", to: "10", step: "4" })).values).toEqual([1, 5, 9]);
  });

  it("says what is wrong with the text", () => {
    expect(parseParameterValues(draft({})).error).toMatch(/at least one value/);
    expect(parseParameterValues(draft({ values: "10, ten" })).error).toBe('"ten" is not a number.');
    expect(parseParameterValues(draft({ from: "1", to: "5" })).error).toMatch(/from, to and step/);
    expect(parseParameterValues(draft({ from: "1", to: "5", step: "0" })).error).toMatch(/greater than zero/);
    expect(parseParameterValues(draft({ from: "5", to: "1", step: "1" })).error).toMatch(/at or above its start/);
    expect(parseParameterValues(draft({ from: "0", to: "100000", step: "1" })).error).toMatch(/makes 100001 values/);
  });
});

describe("parameter plan and the sweep limit", () => {
  const definition = { parameters: { window: 20, threshold: 1.5, unused: 3 } };

  it("multiplies the chosen parameters' value counts and ignores the rest", () => {
    const plan = planParameterRanges(definition, {
      window: draft({ values: "10, 20, 30" }),
      threshold: draft({ from: "1", to: "2", step: "0.5" }),
      unused: { ...draft({ values: "1, 2" }), selected: false },
      removed: draft({ values: "1, 2" })
    });
    expect(plan.ranges).toEqual([{ name: "window", values: [10, 20, 30] }, { name: "threshold", values: [1, 1.5, 2] }]);
    expect(plan).toMatchObject({ selectedCount: 2, combinations: 9, errors: {} });
    expect(planSweep(plan)).toEqual({ text: "9 combinations of at most 200", blocker: null });
  });

  it("requires a parameter, valid values, and at most 200 combinations", () => {
    expect(planSweep(planParameterRanges(definition, {})).blocker).toBe("Choose at least one parameter to vary.");

    const invalid = planParameterRanges(definition, { window: draft({ values: "x" }) });
    expect(invalid.errors.window).toBe('"x" is not a number.');
    expect(planSweep(invalid).blocker).toMatch(/Fix the values/);

    const atLimit = planParameterRanges(definition, { window: draft({ from: "1", to: "100", step: "1" }), threshold: draft({ values: "1, 2" }) });
    expect(atLimit.combinations).toBe(MAX_SWEEP_COMBINATIONS);
    expect(planSweep(atLimit).blocker).toBeNull();

    const over = planParameterRanges(definition, { window: draft({ from: "1", to: "101", step: "1" }), threshold: draft({ values: "1, 2" }) });
    expect(planSweep(over)).toEqual({
      text: "202 combinations of at most 200",
      blocker: "The ranges make 202 combinations; a sweep runs at most 200. Use fewer values."
    });
  });
});

describe("walk-forward plan", () => {
  const none = planParameterRanges({ parameters: {} }, {});
  const two = planParameterRanges({ parameters: { window: 20 } }, { window: draft({ values: "10, 20" }) });

  it("counts windows the way the service lays them out", () => {
    // 2024 is 366 days: test periods start on day 180, 240, 300 and 360, the last cut short at the end.
    expect(countWalkForwardWindows("2024-01-01", "2024-12-31", 180, 60, 0)).toBe(4);
    expect(countWalkForwardWindows("2024-01-01", "2024-12-31", 180, 60, 90)).toBe(3);
    expect(countWalkForwardWindows("2024-01-01", "2024-06-28", 180, 60, 0)).toBe(0);
    expect(countWalkForwardWindows("2024-01-01", "2024-06-29", 180, 60, 0)).toBe(1);
  });

  it("states windows times runs against the 1,000 limit", () => {
    const form = { ...createWalkForwardForm(), trainingDays: "180", testDays: "60" };
    const plan = planWalkForward(form, "2024-01-01", "2024-12-31", two);
    expect(plan).toMatchObject({ windows: 4, runs: 12, blocker: null, errors: {} });
    expect(plan.text).toBe("4 windows × (2 combinations in training + 1 test run) = 12 backtests of at most 1,000");
    expect(plan.settings).toEqual({ trainingDays: 180, testDays: 60, stepDays: 0, anchoredTraining: false });
    expect(planWalkForward(form, "2024-01-01", "2024-12-31", none)).toMatchObject({ windows: 4, runs: 8 });
  });

  it("refuses more than 1,000 backtests, a step shorter than the test period, and a window that is too short", () => {
    const wide = planParameterRanges({ parameters: { window: 20 } }, { window: draft({ from: "1", to: "200", step: "1" }) });
    const many = planWalkForward({ ...createWalkForwardForm(), trainingDays: "30", testDays: "30" }, "2024-01-01", "2024-12-31", wide);
    expect(many.runs).toBe(12 * 201);
    expect(many.blocker).toMatch(/would need 2412 backtests; the limit is 1000/);

    const overlapping = planWalkForward({ ...createWalkForwardForm(), trainingDays: "180", testDays: "60", stepDays: "30" }, "2024-01-01", "2024-12-31", two);
    expect(overlapping.errors.stepDays).toMatch(/shorter than the test period/);
    expect(overlapping).toMatchObject({ settings: null, blocker: "Fix the walk-forward periods." });

    expect(planWalkForward({ ...createWalkForwardForm(), trainingDays: "400", testDays: "60" }, "2024-01-01", "2024-12-31", two).blocker)
      .toMatch(/too short for one training period/);
    expect(planWalkForward({ ...createWalkForwardForm(), trainingDays: "1.5", testDays: "" }, "2024-01-01", "2024-12-31", two).errors)
      .toMatchObject({ trainingDays: expect.stringMatching(/whole number/), testDays: expect.stringMatching(/whole number/) });
  });

  it("leaves the count open until the backtest window is chosen", () => {
    const plan = planWalkForward(createWalkForwardForm(), "", "", two);
    expect(plan).toMatchObject({ windows: null, runs: null, blocker: null });
    expect(plan.text).toMatch(/Choose the backtest window/);
  });
});

describe("slippage levels", () => {
  it("reads distinct levels cheapest first and enforces the count and range", () => {
    expect(parseSlippageLevels("5, 0, 2.5, 5")).toEqual({ levels: [0, 2.5, 5], error: null });
    expect(parseSlippageLevels("").error).toBe("Enter at least one slippage level.");
    expect(parseSlippageLevels("0, 1001").error).toMatch(/between 0 and 1000/);
    expect(parseSlippageLevels("-1").error).toMatch(/between 0 and 1000/);
    expect(parseSlippageLevels("0, five").error).toBe('"five" is not a number.');
    expect(parseSlippageLevels(Array.from({ length: 13 }, (_, index) => index).join(",")).error).toMatch(/At most 12 slippage levels.*13 are listed/);
    expect(parseSlippageLevels(Array.from({ length: 12 }, (_, index) => index).join(",")).error).toBeNull();
  });
});

describe("study results", () => {
  it("formats an objective in the unit of what it measures", () => {
    expect(formatObjective("RuleContribution", 1234.5)).toBe("+1,234.50");
    expect(formatObjective("TotalReturn", 0.1234)).toBe("+12.34%");
    expect(formatObjective("WinRate", 0.625)).toBe("62.5%");
    expect(formatObjective("SharpeRatio", 1.416)).toBe("1.42");
    expect(formatObjective("NetPnl", null)).toBe("Not available");
  });

  it("builds sweep rows with the best run marked and failures carrying their error", () => {
    const rows = buildSweepRows({
      runs: [
        run({ window: 10 }, 100, {
          summary: { netPnl: 250, fillCount: 8, totalCommissions: 4 } as StrategyBuilderResearchRun["summary"],
          tradeStatistics: { closedTrades: 4, winRate: 0.75, averageReturn: 0.012 } as StrategyBuilderResearchRun["tradeStatistics"]
        }),
        run({ window: 20 }, null, { ruleContribution: null, error: " No stored daily bars. " })
      ],
      bestRun: 0
    });
    expect(rows[0]).toMatchObject({ position: 1, best: true, objective: 100, netPnl: 250, closedTrades: 4, winRate: 0.75, averageReturn: 0.012, fills: 8, commissions: 4, error: null });
    expect(rows[1]).toMatchObject({ best: false, objective: null, netPnl: null, error: "No stored daily bars." });
    expect(sweepParameterNames(rows)).toEqual(["window"]);
    expect(buildSweepGrid(rows)).toBeNull();
  });

  it("lays two parameters out as a grid shaded from the lowest to the highest objective", () => {
    const rows = buildSweepRows({
      runs: [
        run({ window: 20, threshold: 1 }, 50), run({ window: 20, threshold: 2 }, 150),
        run({ window: 10, threshold: 1 }, -50), run({ window: 10, threshold: 2 }, null, { error: "Failed." })
      ],
      bestRun: 1
    });
    const grid = buildSweepGrid(rows);
    expect(grid).toMatchObject({ rowParameter: "window", columnParameter: "threshold", columnValues: [1, 2] });
    expect(grid?.rows.map((row) => row.value)).toEqual([10, 20]);
    expect(grid?.rows[0]?.cells).toEqual([
      { objective: -50, best: false, failed: false, share: 0 },
      { objective: null, best: false, failed: true, share: null }
    ]);
    expect(grid?.rows[1]?.cells).toEqual([
      { objective: 50, best: false, failed: false, share: 0.5 },
      { objective: 150, best: true, failed: false, share: 1 }
    ]);
  });

  it("builds walk-forward rows from each window's test run and reports the drop-off", () => {
    const rows = buildWalkForwardRows({
      windows: [
        {
          index: 0, trainFrom: "2024-01-01", trainTo: "2024-06-28", testFrom: "2024-06-29", testTo: "2024-08-27",
          selectedParameters: { window: 10 }, trainObjective: 400, trainRunsFailed: 1,
          test: run({ window: 10 }, 100, { tradeStatistics: { closedTrades: 3 } as StrategyBuilderResearchRun["tradeStatistics"] })
        },
        { index: 1, trainFrom: "2024-03-01", trainTo: "2024-08-27", testFrom: "2024-08-28", testTo: "2024-10-26", trainRunsFailed: 0, error: "Every training run failed." }
      ]
    });
    expect(rows[0]).toMatchObject({ position: 1, parameters: { window: 10 }, trainObjective: 400, testObjective: 100, testRuleContribution: 100, testTrades: 3, trainRunsFailed: 1, error: null });
    expect(rows[1]).toMatchObject({ parameters: null, trainObjective: null, testObjective: null, error: "Every training run failed." });

    expect(describeDropOff("RuleContribution", 400, 100))
      .toBe("Out of sample, the mean objective (Rule contribution) was 300.00 lower than in training. The chosen parameters kept 25% of their training score.");
    expect(describeDropOff("SharpeRatio", 1, 1.25)).toBe("Out of sample, the mean objective (Sharpe ratio) was 0.25 higher than in training.");
    expect(describeDropOff("NetPnl", -10, -30)).toBe("Out of sample, the mean objective (Net P&L) was 20.00 lower than in training.");
    expect(describeDropOff("NetPnl", null, 5)).toBeNull();
  });

  it("charts rule contribution by slippage, or net P&L for a definition without trade rules", () => {
    const withRules = buildCostRows({
      runs: [
        { slippageBasisPoints: 0, run: run({}, 300) },
        { slippageBasisPoints: 10, run: run({}, 60) },
        { slippageBasisPoints: 20, run: run({}, null, { ruleContribution: null, error: "Failed." }) },
        { slippageBasisPoints: 50, run: run({}, -120) }
      ]
    });
    const chart = buildCostChart(withRules);
    expect(chart).toMatchObject({ seriesLabel: "Rule contribution", points: [300, 60, -120], labels: ["0 bp", "10 bp", "50 bp"] });
    expect(chart?.accessibleData.rows).toEqual([["0 bp", "300.00"], ["10 bp", "60.00"], ["50 bp", "-120.00"]]);

    const withoutRules = buildCostRows({
      runs: [0, 5].map((level) => ({
        slippageBasisPoints: level,
        run: { parameters: {}, objective: 10 - level, ruleContribution: null, summary: { netPnl: 10 - level } as StrategyBuilderResearchRun["summary"] }
      }))
    });
    expect(buildCostChart(withoutRules)).toMatchObject({ seriesLabel: "Net P&L", points: [10, 5] });
    expect(buildCostChart(withRules.slice(0, 1))).toBeNull();
  });
});

describe("selection evidence", () => {
  const selected = { observations: 261, sharpePerPeriod: 0.09, annualizedSharpe: 1.454, skewness: 0, kurtosis: 3, probabilisticSharpe: 0.926 };

  it("reads the earlier-runs field: blank is none, anything but a whole number in range is refused", () => {
    expect(parsePriorTrials("  ")).toEqual({ value: 0, error: null });
    expect(parsePriorTrials("40")).toEqual({ value: 40, error: null });
    for (const text of ["-1", "4.5", "1e3", "1000001", "many"]) expect(parsePriorTrials(text).error).toMatch(/whole number/);
    expect(planSweep(planParameterRanges({ parameters: { window: 20 } } as never, { window: draft({ values: "10, 20" }) }), "bad").blocker)
      .toBe("Fix the number of earlier runs.");
  });

  it("warns when luck alone would explain the best run, and not when it clears the customary level", () => {
    const base = { status: "Computed" as const, trials: 12, priorTrials: 0, selected, expectedMaximumAnnualizedSharpe: 1.1 };
    const weak = describeSelection({ ...base, deflatedSharpe: 0.94 })!;
    expect(weak.tone).toBe("warning");
    expect(weak.headline).toContain("best of 12 runs with no edge");
    expect(weak.tiles.find((tile) => tile.id === "deflated")).toMatchObject({ value: "94.0%", tone: "warning" });

    const strong = describeSelection({ ...base, deflatedSharpe: 0.95 })!;
    expect(strong.tone).toBe("success");
    expect(strong.headline).toContain("not a forecast");
  });

  it("shows counted and declared earlier runs apart", () => {
    const base = { status: "Computed" as const, trials: 5, selected, expectedMaximumAnnualizedSharpe: 1.1, deflatedSharpe: 0.5 };
    const tried = (patch: { priorTrials: number; countedPriorTrials?: number }) =>
      describeSelection({ ...base, ...patch })!.tiles.find((tile) => tile.id === "trials")!.value;
    expect(tried({ priorTrials: 40 })).toBe("45 (5 here, 40 earlier)");
    expect(tried({ priorTrials: 40, countedPriorTrials: 12 })).toBe("45 (5 here, 12 counted earlier, 28 declared)");
    expect(tried({ priorTrials: 12, countedPriorTrials: 12 })).toBe("17 (5 here, 12 counted earlier)");
    expect(tried({ priorTrials: 0, countedPriorTrials: 0 })).toBe("5");
    const unread = describeSelection({ ...base, deflatedSharpe: 0.99, priorTrials: 0, earlierCountUnreadable: true })!;
    expect(unread.tone).toBe("warning");
    expect(unread.headline).toMatch(/^The record of variants tried earlier on this definition could not be read/);
  });

  it("says why there is no allowance instead of showing a zero", () => {
    const missing = describeSelection({ status: "NotComputable", trials: 3, priorTrials: 0, reason: "The best run has 12 weekday returns; at least 30 are needed." })!;
    expect(missing.headline).toBe("No allowance for the number of runs could be worked out. The best run has 12 weekday returns; at least 30 are needed.");
    expect(missing.tiles.map((tile) => tile.id)).toEqual(["trials"]);

    const single = describeSelection({ status: "SingleTrial", trials: 1, priorTrials: 0, selected })!;
    expect(single.headline).toContain("Only one run");
    expect(single.tiles.some((tile) => tile.id === "deflated")).toBe(false);
    expect(describeSelection(null)).toBeNull();
  });

  it("warns when the run chosen on one half usually falls to the median on the other, and not otherwise", () => {
    const base = {
      status: "Computed" as const, trials: 8, runsLeftOut: 0, partitions: 10, splits: 252, observations: 250,
      probabilityOfOutOfSampleLoss: 0.3, meanInSampleAnnualizedSharpe: 1.8, meanOutOfSampleAnnualizedSharpe: 0.4
    };
    const overfit = describeOverfitting({ ...base, probabilityOfOverfitting: 0.5 })!;
    expect(overfit.tone).toBe("warning");
    expect(overfit.headline).toContain("did no better than the median");
    expect(overfit.tiles.find((tile) => tile.id === "pbo")).toMatchObject({ value: "50.0%", tone: "warning" });
    expect(overfit.tiles.find((tile) => tile.id === "pbo-splits")?.value).toBe("252 of 10 blocks");

    const holds = describeOverfitting({ ...base, probabilityOfOverfitting: 0.12, runsLeftOut: 1 })!;
    expect(holds.tone).toBe("success");
    expect(holds.headline).toContain("not a forecast");
    expect(holds.headline).toContain("1 run could not be compared and is left out.");
  });

  it("says why there is no split-half check instead of showing a zero", () => {
    const missing = describeOverfitting({ status: "NotComputable", trials: 3, runsLeftOut: 0, reason: "The runs have 30 weekday returns; at least 40 are needed to cut them into four blocks of 10." })!;
    expect(missing.headline).toBe("No split-half check could be worked out. The runs have 30 weekday returns; at least 40 are needed to cut them into four blocks of 10.");
    expect(missing.tiles.map((tile) => tile.id)).toEqual(["pbo-trials"]);
    expect(describeOverfitting({ status: "SingleTrial", trials: 1, runsLeftOut: 0 })!.headline).toContain("Only one run");
    expect(describeOverfitting(undefined)).toBeNull();
  });

  it("lists the best run's neighbours with their share of its objective", () => {
    const response = {
      runs: [run({ window: 10 }, 40), run({ window: 20 }, 100), run({ window: 30 }, null)],
      bestRun: 1,
      stability: {
        neighbours: [{ parameter: "window", value: 10, run: 0, objective: 40 }, { parameter: "window", value: 30, run: 2, objective: null }],
        worstNeighbourObjective: 40, worstRetention: 0.4, unscoredNeighbours: 1
      }
    };
    expect(buildNeighbourRows(response)).toEqual([
      { id: "neighbour-0", parameter: "window", value: 10, position: 1, objective: 40, retention: 0.4 },
      { id: "neighbour-1", parameter: "window", value: 30, position: 3, objective: null, retention: null }
    ]);
    expect(describeStability(response.stability)).toBe(
      "One step away from the best values, the weakest neighbour keeps 40% of the best objective. 1 neighbouring run produced no figure and is not compared."
    );
    expect(describeStability({ neighbours: response.stability.neighbours, worstNeighbourObjective: -5, worstRetention: -0.05, unscoredNeighbours: 0 }))
      .toContain("falls to zero or below");
    expect(describeStability({ neighbours: response.stability.neighbours, worstNeighbourObjective: -9, worstRetention: null, unscoredNeighbours: 0 }))
      .toContain("not positive");
    expect(describeStability(null)).toBeNull();
  });
});
