import { describe, expect, it } from "vitest";
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderCombinationResponse,
  StrategyBuilderDefinitionSummary,
  StrategyBuilderPeriodResponse,
  StrategyDefinition
} from "@/types";
import {
  buildCombinationChart,
  buildCombinationRequest,
  buildCorrelationRows,
  buildPeriodRows,
  buildSleeveRows,
  describeDiversification,
  describePeriodConcentration,
  formatCorrelation,
  periodMeasureLabel,
  planCombination
} from "./strategy-builder-portfolio-studies.view-model";
import { buildDataSourceLines } from "./strategy-builder-screen.view-model";

const validation = { isRunnable: true, diagnostics: [] };

function period(label: string, netPnl: number, ruleContribution: number | null) {
  return {
    label, from: `${label}-01-02`, to: `${label}-12-31`, isPartial: false, startEquity: 100_000, endEquity: 100_000 + netPnl, netPnl,
    return: netPnl / 100_000, baselineNetPnl: ruleContribution === null ? null : netPnl - ruleContribution, ruleContribution,
    maxDrawdownPercent: 0.04, closedTrades: 3, wins: 2, closedTradePnl: 120
  };
}

const periodResponse: StrategyBuilderPeriodResponse = {
  validation,
  period: "Year",
  periods: [period("2021", 900, 400), period("2022", -200, -300), period("2023", 2_500, 2_000)],
  concentration: { measure: "RuleContribution", total: 2_100, positivePeriods: 2, bestPeriod: 2, worstPeriod: 1, totalWithoutBest: 100, bestShareOfGains: 2_000 / 2_400 }
};

describe("period study view-model", () => {
  it("marks the best and worst periods and ranks by what the rules added", () => {
    const rows = buildPeriodRows(periodResponse);
    expect(rows.map((row) => [row.label, row.measure, row.best, row.worst])).toEqual([
      ["2021", 400, false, false],
      ["2022", -300, false, true],
      ["2023", 2_000, true, false]
    ]);
    expect(rows[0]!.baselineNetPnl).toBe(500);
    expect(periodMeasureLabel(periodResponse)).toBe("Rule contribution");
  });

  it("ranks by net result, and marks nothing, when there is no baseline and one period", () => {
    const response: StrategyBuilderPeriodResponse = {
      validation, period: "Year", periods: [period("2021", 900, null)],
      concentration: { measure: "NetPnl", total: 900, positivePeriods: 1, bestPeriod: 0, worstPeriod: 0, totalWithoutBest: 0, bestShareOfGains: 1 }
    };
    const [row] = buildPeriodRows(response);
    expect(row).toMatchObject({ measure: 900, baselineNetPnl: null, best: false, worst: false });
    expect(periodMeasureLabel(response)).toBe("Net P&L");
    expect(describePeriodConcentration(response)).toBeNull();
  });

  it("says whether the result rests on one period", () => {
    expect(describePeriodConcentration(periodResponse)).toEqual({
      tone: "success",
      title: "The result does not rest on one year",
      text: "2 of 3 years gained. The best, 2023, made 83.3% of what the gaining years made; without it rule contribution is +100.00 of +2,100.00."
    });

    const leaning = describePeriodConcentration({
      ...periodResponse,
      concentration: { ...periodResponse.concentration!, total: 1_700, totalWithoutBest: -300 }
    });
    expect(leaning).toMatchObject({ tone: "warning", title: "One year carries the result" });

    const losing = describePeriodConcentration({
      ...periodResponse,
      concentration: { ...periodResponse.concentration!, total: -50, positivePeriods: 1 }
    });
    expect(losing).toEqual({ tone: "info", title: "No gain to spread: rule contribution is -50.00", text: "1 of 3 years gained." });
  });
});

const saved: StrategyBuilderDefinitionSummary[] = [
  { definitionId: "trend", name: "Trend", description: "", version: "1", revision: "r1", updatedAt: "", updatedBy: "", symbols: ["SPY", "TLT"], ruleCount: 0 },
  { definitionId: "pair-copy", name: "Pair rotation", description: "", version: "1", revision: "r2", updatedAt: "", updatedBy: "", symbols: ["AAA"], ruleCount: 1 }
];

describe("combination plan", () => {
  it("needs a second sleeve, a chosen definition and capital above zero", () => {
    expect(planCombination({ name: "Pair rotation" }, "100000", [], saved)).toMatchObject({
      blocker: "Add at least one saved definition to combine with this one.", text: null
    });

    const unchosen = planCombination({ name: "Pair rotation" }, "100000", [{ key: 1, definitionId: "", capital: "50000" }], saved);
    expect(unchosen.blocker).toBe("Fix the sleeves marked above.");
    expect(unchosen.errors).toEqual({ 1: "Choose a saved definition." });

    const noCapital = planCombination({ name: "Pair rotation" }, "0", [{ key: 1, definitionId: "trend", capital: "abc" }], saved);
    expect(noCapital.ownCapitalError).toMatch(/above zero/);
    expect(noCapital.errors[1]).toMatch(/above zero/);

    // "60,5" is not read as 605: separators are refused, as on the backtest form.
    expect(planCombination({ name: "Pair rotation" }, "60,5", [{ key: 1, definitionId: "trend", capital: "1" }], saved).ownCapitalError)
      .toMatch(/without separators/);
  });

  it("states the split and tells apart a saved definition that shares the editor's name", () => {
    const plan = planCombination(
      { name: "Pair rotation" }, "60000",
      [{ key: 1, definitionId: "trend", capital: "30000" }, { key: 2, definitionId: "pair-copy", capital: "10000" }], saved);

    expect(plan.blocker).toBeNull();
    expect(plan.sleeves).toEqual([
      { definitionId: null, label: "Pair rotation", capital: 60_000 },
      { definitionId: "trend", label: "Trend", capital: 30_000 },
      { definitionId: "pair-copy", label: "Pair rotation (pair-copy)", capital: 10_000 }
    ]);
    expect(plan.text).toBe("3 sleeves on 100,000.00 in total: Pair rotation 60.0%, Trend 30.0%, Pair rotation (pair-copy) 10.0%");
  });

  it("refuses more than eight sleeves", () => {
    const drafts = Array.from({ length: 8 }, (_, index) => ({ key: index + 1, definitionId: "trend", capital: "1" }));
    expect(planCombination({ name: "Pair rotation" }, "1", drafts, saved).blocker).toBe("A combination takes at most 8 sleeves.");
  });

  it("builds a request in which each sleeve reuses the settings with its own definition and capital", () => {
    const own = { name: "Pair rotation" } as StrategyDefinition;
    const trend = { name: "Trend" } as StrategyDefinition;
    const backtest = { definition: own, from: "2024-01-01", to: "2024-12-31", initialCash: 100_000, slippageBasisPoints: 5 } as StrategyBuilderBacktestRequest;
    const plan = planCombination(own, "60000", [{ key: 1, definitionId: "trend", capital: "40000" }], saved);

    expect(buildCombinationRequest(backtest, plan, new Map([["trend", trend]]))).toEqual({
      sleeves: [
        { label: "Pair rotation", backtest: { ...backtest, definition: own, initialCash: 60_000 } },
        { label: "Trend", backtest: { ...backtest, definition: trend, initialCash: 40_000 } }
      ]
    });
    expect(() => buildCombinationRequest(backtest, plan, new Map())).toThrow(/saved definition for "Trend" could not be read/);
  });
});

const combination: StrategyBuilderCombinationResponse = {
  validation,
  sleeves: [
    {
      label: "Pair rotation", capital: 60_000, capitalShare: 0.6, symbols: ["AAA", "BBB"], carriedDays: 0, pnlShare: 0.75, riskShare: 0.9,
      annualizedVolatility: 0.2, maxDrawdownAmount: 4_000, summary: { netPnl: 3_000 } as never, returnStatistics: { annualizedSharpe: 1.1 } as never
    },
    { label: "Trend", capital: 40_000, capitalShare: 0.4, symbols: ["SPY"], carriedDays: 0, pnlShare: 0.25, riskShare: 0.1, annualizedVolatility: 0.1, maxDrawdownAmount: 1_500, summary: { netPnl: 1_000 } as never }
  ],
  combined: {
    initialCapital: 100_000, finalEquity: 104_000, netPnl: 4_000, totalReturn: 0.04, maxDrawdownAmount: 4_400, maxDrawdownPercent: 0.043,
    annualizedVolatility: 0.128, weightedSleeveVolatility: 0.16, diversificationRatio: 1.25, sumOfSleeveDrawdowns: 5_500, drawdownOverlap: 0.8
  },
  correlations: [{ first: 0, second: 1, correlation: 0.2, observations: 250 }],
  equity: [
    { date: "2024-01-02", equity: 100_500, sleeves: [60_300, 40_200] },
    { date: "2024-01-03", equity: 104_000, sleeves: [63_000, 41_000] }
  ]
};

describe("combination results view-model", () => {
  it("lists each sleeve's share of capital, risk and result", () => {
    expect(buildSleeveRows(combination)).toEqual([
      {
        id: "Pair rotation", label: "Pair rotation", capital: 60_000, capitalShare: 0.6, netPnl: 3_000, pnlShare: 0.75, riskShare: 0.9,
        annualizedVolatility: 0.2, annualizedSharpe: 1.1, maxDrawdownAmount: 4_000, symbols: "AAA, BBB", error: null
      },
      {
        id: "Trend", label: "Trend", capital: 40_000, capitalShare: 0.4, netPnl: 1_000, pnlShare: 0.25, riskShare: 0.1,
        annualizedVolatility: 0.1, annualizedSharpe: null, maxDrawdownAmount: 1_500, symbols: "SPY", error: null
      }
    ]);
  });

  it("names the pair in a correlation row", () => {
    expect(buildCorrelationRows(combination)).toEqual([{ id: "0-1", first: "Pair rotation", second: "Trend", correlation: 0.2, observations: 250 }]);
    expect(formatCorrelation(0.2)).toBe("+0.20");
    expect(formatCorrelation(-1)).toBe("-1.00");
  });

  it("says how much volatility holding the sleeves together removed", () => {
    // A ratio of 1.25 means the combination ran at 1 / 1.25 = 80% of the weighted average: 20% removed.
    expect(describeDiversification(combination)).toEqual({
      tone: "info",
      title: "Holding these together removed 20.0% of the volatility",
      text: "Weighted by the share of the whole each made up day to day, the sleeves' volatilities average 16.0% a year; together they ran at 12.8%. The combined drawdown was 80.0% of the sleeves' own worst falls added up."
    });
    expect(describeDiversification({ combined: { ...combination.combined!, diversificationRatio: 1.01, drawdownOverlap: 0.99 } }))
      .toMatchObject({ tone: "warning", title: "Holding these together removed almost no risk", text: expect.stringContaining("their worst stretches came together") });
    expect(describeDiversification({ combined: { ...combination.combined!, diversificationRatio: null } })).toBeNull();
  });

  it("draws the combined line first and each sleeve after it", () => {
    const chart = buildCombinationChart(combination)!;
    expect(chart.series).toEqual([
      { label: "Combined", points: [100_500, 104_000] },
      { label: "Pair rotation", points: [60_300, 63_000] },
      { label: "Trend", points: [40_200, 41_000] }
    ]);
    expect(chart.accessibleData.columns).toEqual(["Date", "Combined", "Pair rotation", "Trend"]);
    expect(chart.accessibleData.rows[1]).toEqual(["2024-01-03", "104,000.00", "63,000.00", "41,000.00"]);
    expect(buildCombinationChart({ ...combination, equity: combination.equity!.slice(0, 1) })).toBeNull();
  });
});

describe("data source lines", () => {
  it("groups sources by instrument and flags a mix", () => {
    expect(buildDataSourceLines([
      { symbol: "AAA", source: "ALPACA", bars: 200 }, { symbol: "AAA", source: "STOOQ", bars: 1 }, { symbol: "BBB", source: "ALPACA", bars: 201 }
    ])).toEqual([
      { symbol: "AAA", sources: "ALPACA (200 bars), STOOQ (1 bar)", mixed: true },
      { symbol: "BBB", sources: "ALPACA (201 bars)", mixed: false }
    ]);
    expect(buildDataSourceLines(null)).toEqual([]);
  });
});
