import { describe, expect, it } from "vitest";
import type { StrategyBuilderTradeSignificance } from "@/types";
import { buildRegimeBars, buildRegimeRows, buildTradeTrust, buildYearlyBars, buildYearlyRows, formatMeanReturn } from "./strategy-builder-trust.view-model";

const significance: StrategyBuilderTradeSignificance = {
  closedTrades: 53, meanReturn: -0.00024, standardError: 0.004, tStatistic: -0.06, meanReturnLow: -0.00796, meanReturnHigh: 0.00707,
  shareOfResamplesPositive: 0.489, verdict: "The average return per trade is not distinguishable from zero."
};

describe("trade significance", () => {
  it("shows the verdict, the figures and an interval that straddles zero", () => {
    const model = buildTradeTrust(significance)!;
    expect(model.verdict).toBe("The average return per trade is not distinguishable from zero.");
    expect(Object.fromEntries(model.tiles.map((tile) => [tile.label, tile.value]))).toEqual({
      "Mean return per trade": "-0.024%",
      "95% interval": "-0.796% to +0.707%",
      "t-statistic": "-0.06",
      "Resamples above zero": "48.9%",
      "Closed trades": "53"
    });
    expect(model.interval).toMatchObject({ low: -0.00796, high: 0.00707, mean: -0.00024, position: "straddles" });
    expect(model.interval!.description).toContain("includes zero");
    expect(model.tiles.find((tile) => tile.id === "interval")!.tone).toBe("neutral");
  });

  it("says when the interval clears zero on either side", () => {
    const above = buildTradeTrust({ ...significance, meanReturn: 0.006, meanReturnLow: 0.002, meanReturnHigh: 0.01 })!;
    expect(above.interval!.position).toBe("above");
    expect(above.tiles.find((tile) => tile.id === "interval")!.tone).toBe("success");
    const below = buildTradeTrust({ ...significance, meanReturn: -0.006, meanReturnLow: -0.01, meanReturnHigh: -0.002 })!;
    expect(below.interval!.position).toBe("below");
    expect(below.interval!.description).toContain("wholly below zero");
  });

  it("has no interval with too few trades, and nothing at all on a response without significance", () => {
    const one = buildTradeTrust({
      closedTrades: 1, meanReturn: 0.01, standardError: null, tStatistic: null, meanReturnLow: null, meanReturnHigh: null,
      shareOfResamplesPositive: null, verdict: "One closed trade says nothing about the next."
    })!;
    expect(one.interval).toBeNull();
    expect(one.tiles.find((tile) => tile.id === "interval")!.value).toBe("Not available");
    expect(one.tiles.find((tile) => tile.id === "mean-return")!.value).toBe("+1.00%");
    expect(buildTradeTrust(null)).toBeNull();
    expect(buildTradeTrust(undefined)).toBeNull();
    expect(formatMeanReturn(null)).toBe("Not available");
  });
});

describe("by year", () => {
  const yearly = [
    { year: 2015, netPnl: 2555.9, baselineNetPnl: 2573.32, ruleContribution: -17.42, closedTrades: 7, wins: 3, tradePnl: -127.32 },
    { year: 2014, netPnl: 4289.21, baselineNetPnl: 4085.23, ruleContribution: 203.98, closedTrades: 6, wins: 3, tradePnl: 160.29 }
  ];

  it("orders years oldest first and draws rule contribution per year", () => {
    const rows = buildYearlyRows(yearly);
    expect(rows.map((row) => row.year)).toEqual([2014, 2015]);
    const bars = buildYearlyBars(rows)!;
    expect(bars.measure).toBe("ruleContribution");
    expect(bars.rows.map((row) => [row.label, row.values[0], row.valueLabels[0]])).toEqual([["2014", 203.98, "+203.98"], ["2015", -17.42, "-17.42"]]);
    expect(bars.description).toContain("positive in 1 of 2 years");
  });

  it("falls back to net P&L when no year has a baseline, and to nothing with no years", () => {
    const rows = buildYearlyRows([{ year: 2024, netPnl: 120, baselineNetPnl: null, ruleContribution: null, closedTrades: 0, wins: 0, tradePnl: 0 }]);
    expect(buildYearlyBars(rows)).toMatchObject({ measure: "netPnl", rows: [{ values: [120], valueLabels: ["+120.00"] }] });
    expect(buildYearlyRows(null)).toEqual([]);
    expect(buildYearlyBars([])).toBeNull();
  });
});

describe("by regime", () => {
  it("keeps the service's order, works out the win rate and draws trade P&L", () => {
    const rows = buildRegimeRows([
      { label: "z above zero at entry", closedTrades: 26, wins: 12, tradePnl: 924.84, averageReturn: -0.0041 },
      { label: "z missing at entry", closedTrades: 0, wins: 0, tradePnl: 0, averageReturn: null }
    ])!;
    expect(rows[0]).toMatchObject({ label: "z above zero at entry", winRate: 12 / 26 });
    expect(rows[1]!.winRate).toBeNull();
    expect(buildRegimeBars(rows)!.rows.map((row) => row.valueLabels[0])).toEqual(["+924.84", "0.00"]);
  });

  it("is absent unless the run was asked to split trades", () => {
    expect(buildRegimeRows(null)).toBeNull();
    expect(buildRegimeRows(undefined)).toBeNull();
    expect(buildRegimeBars(null)).toBeNull();
    expect(buildRegimeRows([])).toEqual([]);
    expect(buildRegimeBars([])).toBeNull();
  });
});
