import { describe, expect, it } from "vitest";
import type { StrategyBuilderBacktestRequest, StrategyBuilderSavedRun, StrategyDefinition } from "@/types";
import {
  backtestFormFromRequest,
  buildEquityComparison,
  buildRunComparisonRows,
  buildRunDifferences,
  formatComparisonAxis,
  formatComparisonEquity,
  runInitialCash,
  toggleRunSelection
} from "./strategy-builder-saved-runs.view-model";
import { buildBacktestRequest, createBacktestForm, createBlankDefinition } from "./strategy-builder-screen.view-model";

const definition: StrategyDefinition = {
  ...createBlankDefinition(),
  name: "Pair rotation",
  instruments: [{ alias: "A", symbol: "AAA", constants: {} }, { alias: "B", symbol: "BBB", constants: {} }],
  parameters: { min_deviation: 0, window: 20 },
  series: [{ name: "z", expression: "zscore(A.close - B.close, window)" }]
};

function savedRun(name: string, request: Partial<StrategyBuilderBacktestRequest>, result: Partial<StrategyBuilderSavedRun["result"]> = {}): StrategyBuilderSavedRun {
  return {
    runId: name.replace(/\W/g, "").toLowerCase(), name, savedAt: "2026-12-01T21:00:00Z", savedBy: "operator",
    request: {
      definition, from: "2024-01-02", to: "2024-01-05", initialCash: 25000, maxParticipationRate: 0.1, slippageBasisPoints: 5,
      commissionPerShare: 0.005, commissionMinimum: 1, corporateActions: "SecurityMaster", requireSecurityMaster: false,
      useStoredDividends: true, includeDailySeries: false, regimeSeries: null, ...request
    },
    result: {
      summary: {
        initialCapital: request.initialCash ?? 25000, finalEquity: 27688.02, netPnl: 2688.02, totalReturn: 0.1075, annualizedReturn: 0.0147, sharpeRatio: -0.08,
        maxDrawdownPercent: 0.347, totalTrades: 54, winRate: 0.547, totalCommissions: 293.77, cashEventIncome: 8395.75, fillCount: 325, tradingDays: 4
      },
      baseline: null,
      attribution: { netPnl: 2688.02, baselineNetPnl: 1105.16, ruleContribution: 1582.85, closedTradePnl: 2191.68, cashEventIncome: 0, baselineCashEventIncome: 0, commissions: 0, baselineCommissions: 0 },
      tradeStatistics: {
        closedTrades: 53, unfinishedTrades: 1, wins: 29, winRate: 0.547, totalRelativePnl: 2191.68, averageReturn: -0.0002, medianReturn: 0.001,
        bestReturn: 0.05, worstReturn: -0.06, averageHoldingDays: 12.4, totalCommissions: 293.77, byExitReason: []
      },
      tradeSignificance: { closedTrades: 53, meanReturn: -0.00024, standardError: 0.004, tStatistic: -0.06, meanReturnLow: -0.00796, meanReturnHigh: 0.00707, shareOfResamplesPositive: 0.489, verdict: "" },
      yearly: [], signalBreakdown: [], warnings: [],
      equity: [{ date: "2024-01-02", equity: 25000 }, { date: "2024-01-03", equity: 25500 }, { date: "2024-01-04", equity: 26000 }, { date: "2024-01-05", equity: 27688.02 }],
      ...result
    }
  };
}

describe("a saved request back into the form", () => {
  it("round-trips through the form to the same request", () => {
    const request: StrategyBuilderBacktestRequest = {
      definition, from: "2012-01-03", to: "2018-12-31", initialCash: 25000, maxParticipationRate: 0.05, slippageBasisPoints: 7.5,
      commissionPerShare: 0.0035, commissionMinimum: 0.35, corporateActions: "CashEventsOnly", requireSecurityMaster: true, useStoredDividends: false,
      cashEvents: [{ symbol: "AAA", date: "2015-03-13", cashPerShare: 0.4375 }], regimeSeries: "z"
    };
    const form = backtestFormFromRequest({ ...request, includeDailySeries: false });
    expect(form).toMatchObject({ from: "2012-01-03", initialCash: "25000", slippageBasisPoints: "7.5", corporateActions: "CashEventsOnly", regimeSeries: "z", requireSecurityMaster: true, useStoredDividends: false });
    expect(buildBacktestRequest(definition, form)).toEqual({ ok: true, request });
  });

  it("keeps the form's defaults for settings a request leaves out", () => {
    expect(backtestFormFromRequest({ definition, from: "2024-01-02", to: "2024-12-31", regimeSeries: null }))
      .toEqual({ ...createBacktestForm(), from: "2024-01-02", to: "2024-12-31" });
  });
});

describe("choosing two runs", () => {
  it("keeps at most two, letting go of the one chosen first", () => {
    expect(toggleRunSelection([], "a")).toEqual(["a"]);
    expect(toggleRunSelection(["a"], "b")).toEqual(["a", "b"]);
    expect(toggleRunSelection(["a", "b"], "c")).toEqual(["b", "c"]);
    expect(toggleRunSelection(["a", "b"], "a")).toEqual(["b"]);
  });
});

describe("comparing two saved runs", () => {
  const a = savedRun("A run", {});
  const b = savedRun("B run", { definition: { ...definition, parameters: { min_deviation: 15, window: 20 } } }, {
    summary: { ...a.result.summary, netPnl: 854.13, totalReturn: 0.0342, fillCount: 29, sharpeRatio: null },
    tradeStatistics: { ...a.result.tradeStatistics!, closedTrades: 4, winRate: 0.25 },
    tradeSignificance: null
  });

  it("lists summary, attribution, trade statistics and significance with B less A", () => {
    const rows = Object.fromEntries(buildRunComparisonRows(a, b).map((row) => [row.id, row]));
    expect(rows["Summary:netPnl"]).toMatchObject({ group: "Summary", label: "Net P&L", a: "2,688.02", b: "854.13", difference: "-1,833.89" });
    expect(rows["Summary:totalReturn"]).toMatchObject({ a: "+10.75%", b: "+3.42%", difference: "-7.33 pts" });
    expect(rows["Summary:fills"]).toMatchObject({ a: "325", b: "29", difference: "-296" });
    expect(rows["Summary:sharpeRatio"]).toMatchObject({ a: "-0.08", b: "Not available", difference: "Not available" });
    expect(rows["Attribution:ruleContribution"]).toMatchObject({ a: "1,582.85", difference: "0.00" });
    expect(rows["Trade statistics:closedTrades"]).toMatchObject({ a: "53", b: "4", difference: "-49" });
    expect(rows["Trade statistics:winRate"]).toMatchObject({ a: "54.7%", b: "25.0%", difference: "-29.70 pts" });
    expect(rows["Significance:meanReturn"]).toMatchObject({ group: "Significance", a: "-0.024%", b: "Not available", difference: "Not available" });
    expect(new Set(buildRunComparisonRows(a, b).map((row) => row.group))).toEqual(new Set(["Summary", "Attribution", "Trade statistics", "Significance"]));
  });

  it("lists only the parameters, settings and parts of the definition that differ", () => {
    expect(buildRunDifferences(a, a)).toEqual([]);
    expect(buildRunDifferences(a, b)).toEqual([{ id: "parameter:min_deviation", kind: "Parameter", label: "min_deviation", a: "0", b: "15" }]);

    const other = savedRun("C run", {
      definition: {
        ...definition, parameters: { window: 20, extra: 1 }, instruments: [definition.instruments[0]!, { alias: "B", symbol: "CCC", constants: {} }],
        series: [{ name: "z", expression: "zscore(A.close - B.close, 60)" }]
      },
      to: "2024-06-28", initialCash: 100000, slippageBasisPoints: 10, corporateActions: "AdjustedPrices", useStoredDividends: false, regimeSeries: "z"
    });
    expect(buildRunDifferences(a, other).map((row) => [row.kind, row.label, row.a, row.b])).toEqual([
      ["Parameter", "min_deviation", "0", "Not declared"],
      ["Parameter", "extra", "Not declared", "1"],
      ["Setting", "To date", "2024-01-05", "2024-06-28"],
      ["Setting", "Initial cash", "25000", "100000"],
      ["Setting", "Slippage (bps)", "5", "10"],
      ["Setting", "Corporate actions", "Security Master", "Adjusted prices"],
      ["Setting", "Use imported dividend histories", "Yes", "No"],
      ["Setting", "Split trades by series", "None", "z"],
      ["Definition", "Instruments", "A AAA, B BBB", "A AAA, B CCC"],
      ["Definition", "Series", "1 series (contents differ)", "1 series (contents differ)"]
    ]);
  });

  it("draws both equity curves in their own currency when they started with the same cash", () => {
    const model = buildEquityComparison(a, b)!;
    expect(model.normalised).toBe(false);
    expect(model.labels).toEqual(["2024-01-02", "2024-01-03", "2024-01-04", "2024-01-05"]);
    expect(model.series.map((line) => [line.label, line.dashed, line.points.length])).toEqual([["A: A run", false, 4], ["B: B run", true, 4]]);
    expect(model.series[0]!.points[3]).toEqual({ index: 3, value: 27688.02 });
    expect(model.accessibleData.rows[0]).toEqual(["2024-01-02", "25,000.00", "25,000.00"]);
  });

  it("normalises each curve to its own starting cash when that differs, and says so", () => {
    const large = savedRun("Large", { initialCash: 100000, from: "2024-01-03", to: "2024-01-08" }, {
      equity: [{ date: "2024-01-03", equity: 100000 }, { date: "2024-01-04", equity: 110000 }, { date: "2024-01-08", equity: 95000 }]
    });
    const model = buildEquityComparison(a, large)!;
    expect(model.normalised).toBe(true);
    // The day axis is the union of both runs' days; each curve has points only on its own.
    expect(model.labels).toEqual(["2024-01-02", "2024-01-03", "2024-01-04", "2024-01-05", "2024-01-08"]);
    expect(model.series[0]!.points.map((point) => point.value)).toEqual([100, 102, 104, (27688.02 / 25000) * 100]);
    expect(model.series[1]!.points).toEqual([{ index: 1, value: 100 }, { index: 2, value: 110.00000000000001 }, { index: 4, value: 95 }]);
    expect(model.description).toContain("as a percentage of its starting equity");
    expect(model.accessibleData.rows[0]).toEqual(["2024-01-02", "100.0", "Not available"]);
    expect(formatComparisonEquity(102.04, true)).toBe("102.0");
    expect(formatComparisonAxis(40000)).toBe("40,000");
    expect(runInitialCash(large)).toBe(100000);
  });

  it("thins long curves but keeps the last day, and draws nothing without two days", () => {
    const long = savedRun("Long", {}, { equity: Array.from({ length: 100 }, (_, index) => ({ date: `2024-${String(Math.floor(index / 28) + 1).padStart(2, "0")}-${String((index % 28) + 1).padStart(2, "0")}`, equity: 25000 + index })) });
    const model = buildEquityComparison(long, long, 10)!;
    expect(model.series[0]!.points.length).toBeLessThanOrEqual(11);
    expect(model.series[0]!.points[model.series[0]!.points.length - 1]).toEqual({ index: 99, value: 25099 });
    const empty = savedRun("Empty", {}, { equity: [] });
    expect(buildEquityComparison(empty, empty)).toBeNull();
  });
});
