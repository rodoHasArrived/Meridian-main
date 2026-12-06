import { describe, expect, it } from "vitest";
import type { StrategyBuilderDailySeries, StrategyBuilderTrade, StrategyDefinition } from "@/types";
import type { SweepGrid, WalkForwardRow } from "./strategy-builder-studies.view-model";
import {
  availableSignalSeries,
  buildBins,
  buildBlockedSignals,
  buildClosePanes,
  buildCoverageStrip,
  buildCumulativePnl,
  buildDrawdownChart,
  buildExitReasonBars,
  buildHoldingDaysHistogram,
  buildReturnHistogram,
  buildSignalChart,
  buildSweepHeatmap,
  buildWalkForwardBars,
  defaultSignalSeries,
  defaultSignalThresholds,
  downsampleSeries,
  drawdownFromPeak,
  longestGap,
  niceStep,
  objectiveIsSigned
} from "./strategy-builder-charts.view-model";

function trade(patch: Partial<StrategyBuilderTrade>): StrategyBuilderTrade {
  return {
    rule: "into_a", status: "Closed", entryDate: "2024-01-03", exitDate: "2024-01-05", exitReason: "z_reverted", closedDate: "2024-01-08",
    holdingDays: 2, notional: 1000, relativePnl: 10, commissions: 2, legs: [], return: 0.01, ...patch
  };
}

const rules = (entries: string[]): Pick<StrategyDefinition, "rules" | "parameters"> => ({
  parameters: { entry_z: 2, exit_z: 0.5, window: 30 },
  rules: entries.map((entry, index) => ({ name: `rule${index}`, entry } as StrategyDefinition["rules"][number]))
});

/** Trading days from 2024-01-01, skipping nothing: enough for index arithmetic. */
function days(count: number, start = "2024-01-01"): string[] {
  const first = Date.parse(`${start}T00:00:00Z`);
  return Array.from({ length: count }, (_, index) => new Date(first + index * 86_400_000).toISOString().slice(0, 10));
}

describe("drawdown", () => {
  it("measures each value against the highest so far", () => {
    const drawdown = drawdownFromPeak([100, 110, 99, 121, 60.5]);
    expect(drawdown.map((value) => Number(value.toFixed(4)))).toEqual([0, 0, -0.1, 0, -0.5]);
  });

  it("builds strategy and baseline lines in percent, with the deepest point of each", () => {
    const model = buildDrawdownChart([
      { date: "2024-01-02", equity: 100, baselineEquity: 100 },
      { date: "2024-01-03", equity: 80, baselineEquity: 95 },
      { date: "2024-01-04", equity: 90, baselineEquity: 76 }
    ]);
    expect(model?.lines.map((line) => line.label)).toEqual(["Strategy drawdown", "Baseline drawdown"]);
    expect(model?.lines[0]?.points.map((point) => Math.round(point.value ?? 0))).toEqual([0, -20, -10]);
    expect(model?.lines[0]?.fillToZero).toBe(true);
    expect(model?.deepest).toEqual({ value: expect.closeTo(-0.2, 10), date: "2024-01-03" });
    expect(model?.baselineDeepest?.date).toBe("2024-01-04");
    expect(model?.description).toContain("Deepest -20.0% on 2024-01-03; baseline deepest -24.0% on 2024-01-04.");
    expect(model?.accessibleData.rows[1]).toEqual(["2024-01-03", "-20.0%", "-5.0%"]);
  });

  it("draws one line without a baseline and nothing for a single day", () => {
    expect(buildDrawdownChart([{ date: "2024-01-02", equity: 100 }, { date: "2024-01-03", equity: 90 }])?.lines).toHaveLength(1);
    expect(buildDrawdownChart([{ date: "2024-01-02", equity: 100 }])).toBeNull();
    expect(buildDrawdownChart(null)).toBeNull();
  });
});

describe("downsampling", () => {
  it("keeps every point of a short series, with nulls where a value is missing", () => {
    expect(downsampleSeries([1, null, 3, undefined, Number.NaN], 10)).toEqual([
      { index: 0, value: 1 }, { index: 1, value: null }, { index: 2, value: 3 }, { index: 3, value: null }, { index: 4, value: null }
    ]);
  });

  it("thins a long series to the low and high of each bucket, keeping their own day indices", () => {
    const values = Array.from({ length: 10_000 }, (_, index) => Math.sin(index / 50));
    values[4321] = 9; // a one-day spike must survive
    values[7000] = -9;
    const points = downsampleSeries(values, 500);
    expect(points.length).toBeLessThanOrEqual(1000);
    expect(points.find((point) => point.index === 4321)?.value).toBe(9);
    expect(points.find((point) => point.index === 7000)?.value).toBe(-9);
    expect(points.every((point, position) => position === 0 || point.index > points[position - 1]!.index)).toBe(true);
    expect(points.every((point) => point.value === values[point.index])).toBe(true);
  });

  it("keeps a gap in a thinned series", () => {
    const values: Array<number | null> = Array.from({ length: 4000 }, (_, index) => index);
    for (let index = 2000; index < 2100; index += 1) values[index] = null;
    const points = downsampleSeries(values, 400);
    expect(points.some((point) => point.value === null && point.index >= 2000 && point.index < 2100)).toBe(true);
  });
});

describe("signal chart", () => {
  const daily: StrategyBuilderDailySeries = {
    dates: days(6),
    series: { spread: [1, 2, 3, 4, 5, 6], z: [0.1, 2.4, null, 0.3, -2.2, 0.2] },
    closes: { A: [10, 10.5, null, 11, 11.5, 12], B: [20, null, null, 21, 22, 23] }
  };

  it("lists series in the service's order and defaults to the one an entry condition names", () => {
    expect(availableSignalSeries(daily, ["z", "spread", "gone"])).toEqual(["z", "spread"]);
    expect(availableSignalSeries(null, ["z"])).toEqual([]);
    expect(defaultSignalSeries(rules(["z > entry_z", "z < -entry_z"]), ["spread", "z"])).toBe("z");
    expect(defaultSignalSeries(rules(["A.close > 3"]), ["spread", "z"])).toBe("spread");
    expect(defaultSignalSeries(null, [])).toBeNull();
  });

  it("offers the parameters an entry compares the series with as default thresholds, mirrored when one is negated", () => {
    expect(defaultSignalThresholds(rules(["z > entry_z", "z < -entry_z"]), "z")).toEqual([{ parameter: "entry_z", mirrored: true }]);
    expect(defaultSignalThresholds(rules(["z > entry_z && spread > window"]), "z")).toEqual([
      { parameter: "entry_z", mirrored: false }, { parameter: "window", mirrored: false }
    ]);
    expect(defaultSignalThresholds(rules(["spread > 1"]), "z")).toEqual([]);
  });

  it("draws the selected series, threshold lines at plus and minus the parameter, and a marker per entry and exit", () => {
    const model = buildSignalChart({
      daily, selected: ["z", "missing"], parameters: { entry_z: 2, exit_z: 0.5 },
      thresholds: [{ parameter: "entry_z", mirrored: true }, { parameter: "exit_z", mirrored: false }, { parameter: "unknown", mirrored: true }],
      trades: [
        trade({ rule: "into_a", entryDate: daily.dates[1]!, exitDate: daily.dates[3]!, exitReason: "z_reverted" }),
        trade({ rule: "into_b", entryDate: daily.dates[4]!, exitDate: null, exitReason: null, status: "Open" })
      ],
      rules: ["into_a", "into_b"]
    });
    expect(model?.lines.map((line) => line.label)).toEqual(["z"]);
    expect(model?.thresholds).toEqual([
      { label: "entry_z = 2", value: 2 }, { label: "-entry_z = -2", value: -2 }, { label: "exit_z = 0.5", value: 0.5 }
    ]);
    expect(model?.markers.map((marker) => [marker.index, marker.shape, marker.value])).toEqual([[1, "up", 2.4], [3, "down", 0.3], [4, "up", -2.2]]);
    expect(model?.markers[1]?.title).toBe(`into_a exited on ${daily.dates[3]}: z_reverted`);
    expect(model?.markers[0]?.color).not.toBe(model?.markers[2]?.color);
    expect(model?.ruleLegend.map((entry) => entry.rule)).toEqual(["into_a", "into_b"]);
    expect(model?.eventsByIndex.get(4)).toEqual([`into_b entered on ${daily.dates[4]}`]);
    expect(model?.rightGutter).toBeGreaterThan(48);
    expect(model?.description).toContain("2 trade entries and 1 exit are marked.");
    expect(model?.accessibleData.columns).toEqual(["Rule", "Entered", "z at entry", "Exited", "Exit reason", "z at exit"]);
    expect(model?.accessibleData.rows[0]).toEqual(["into_a", daily.dates[1], "2.4", daily.dates[3], "z_reverted", "0.3"]);
  });

  it("keeps every marker on its exact day when the lines are thinned", () => {
    const dates = days(6000, "2000-01-01");
    const z = dates.map((_, index) => Math.sin(index / 10));
    const trades = [137, 2999, 5998].map((index) => trade({ entryDate: dates[index]!, exitDate: dates[index + 1]! }));
    const model = buildSignalChart({ daily: { dates, series: { z }, closes: {} }, selected: ["z"], trades, maxBuckets: 300 });
    expect(model?.lines[0]?.points.length).toBeLessThanOrEqual(600);
    expect(model?.labels).toHaveLength(6000);
    expect(model?.markers.map((marker) => marker.index)).toEqual([137, 138, 2999, 3000, 5998, 5999]);
    expect(model?.markers.map((marker) => marker.value)).toEqual([z[137], z[138], z[2999], z[3000], z[5998], z[5999]]);
  });

  it("returns nothing without daily series, and a chart with no lines when nothing is selected", () => {
    expect(buildSignalChart({ daily: null, selected: ["z"] })).toBeNull();
    expect(buildSignalChart({ daily: { dates: [], series: {}, closes: {} }, selected: [] })).toBeNull();
    const empty = buildSignalChart({ daily, selected: [] });
    expect(empty?.lines).toEqual([]);
    expect(empty?.rightGutter).toBe(12);
    expect(empty?.description).toContain("No series is selected.");
  });

  it("builds one close pane per instrument with its gaps counted", () => {
    const panes = buildClosePanes(daily, [{ alias: "B", symbol: "BBB" }, { alias: "A", symbol: "AAA" }]);
    expect(panes.map((pane) => [pane.label, pane.missingDays])).toEqual([["B · BBB", 2], ["A · AAA", 1]]);
    expect(panes[0]?.line.points[1]).toEqual({ index: 1, value: null });
    expect(panes[1]?.description).toContain("1 day without a bar is a gap in the line.");
    expect(buildClosePanes(null)).toEqual([]);
  });
});

describe("trade distribution", () => {
  it("chooses round steps", () => {
    expect(niceStep(0.143, 20)).toBeCloseTo(0.01, 10);
    expect(niceStep(30, 14)).toBeCloseTo(2.5, 10);
    expect(niceStep(0, 14)).toBe(1);
  });

  it("puts bin edges on multiples of the step so zero is an edge, and pads for evenly spaced labels", () => {
    const { bins, xTicks } = buildBins([-0.024, -0.001, 0, 0.004, 0.019], 0.01);
    expect(bins.map((bin) => [bin.x0, bin.x1, bin.count])).toEqual([[-0.03, -0.02, 1], [-0.02, -0.01, 0], [-0.01, 0, 1], [0, 0.01, 2], [0.01, 0.02, 1]]);
    expect(xTicks).toBe(5);
    const wide = buildBins(Array.from({ length: 15 }, (_, index) => index), 1);
    expect(wide.bins.length % 3).toBe(0);
    expect(wide.bins.length / wide.xTicks).toBe(3);
    expect(wide.bins.reduce((sum, bin) => sum + bin.count, 0)).toBe(15);
    expect(buildBins([], 1).bins).toEqual([]);
  });

  it("bins closed trades by return and leaves out open ones", () => {
    const model = buildReturnHistogram([
      trade({ return: -0.02 }), trade({ return: 0.01 }), trade({ return: 0.03 }), trade({ return: null }),
      trade({ status: "Open", return: 0.5 })
    ]);
    expect(model?.count).toBe(3);
    expect(model?.mean).toBeCloseTo(0.02 / 3, 10);
    expect(model?.bins.reduce((sum, bin) => sum + bin.count, 0)).toBe(3);
    expect(model?.bins.some((bin) => bin.x0 < 0 && bin.x1 > 0)).toBe(false);
    expect(model?.description).toContain("3 closed trades: returns from -2.00% to +3.00%");
    expect(buildReturnHistogram([trade({ status: "Open" })])).toBeNull();
    expect(buildReturnHistogram(null)).toBeNull();
  });

  it("bins closed trades by whole days held", () => {
    const model = buildHoldingDaysHistogram([trade({ holdingDays: 1 }), trade({ holdingDays: 1 }), trade({ holdingDays: 4 }), trade({ holdingDays: null })]);
    expect(model?.bins.map((bin) => [bin.x0, bin.count])).toEqual([[1, 2], [2, 0], [3, 0], [4, 1]]);
    expect(model?.mean).toBe(2);
    expect(model?.accessibleData.rows[0]).toEqual(["1", "2"]);
    const long = buildHoldingDaysHistogram([trade({ holdingDays: 0 }), trade({ holdingDays: 59 })]);
    expect(long?.bins[0]).toMatchObject({ x0: 0, x1: 3, count: 1 });
    expect(long?.accessibleData.rows[0]).toEqual(["0 to 2", "1"]);
  });

  it("accumulates closed-trade P&L in close order", () => {
    const model = buildCumulativePnl([
      trade({ closedDate: "2024-03-01", relativePnl: 30 }),
      trade({ closedDate: "2024-01-10", relativePnl: -50 }),
      trade({ closedDate: null, exitDate: "2024-02-01", relativePnl: 5 }),
      trade({ status: "Exiting", relativePnl: 999 })
    ]);
    expect(model?.labels).toEqual(["2024-01-10", "2024-02-01", "2024-03-01"]);
    expect(model?.points).toEqual([-50, -45, -15]);
    expect(model?.description).toContain("ends at -15.00, between -50.00 and -15.00");
    expect(model?.accessibleData.rows[2]).toEqual(["2024-03-01", "+30.00", "-15.00"]);
    expect(buildCumulativePnl([trade({})])).toBeNull();
  });

  it("orders exit reasons by P&L and keeps losses negative", () => {
    const model = buildExitReasonBars({
      byExitReason: [
        { reason: "stop_loss", trades: 5, wins: 0, relativePnl: -415.38, averageReturn: -0.02 },
        { reason: "", trades: 1, wins: 1, relativePnl: 3, averageReturn: 0.01 },
        { reason: "z_reverted", trades: 48, wins: 29, relativePnl: 2607.06, averageReturn: 0.002 }
      ]
    } as never);
    expect(model?.rows.map((row) => [row.label, row.values[0], row.valueLabels[0]])).toEqual([
      ["z_reverted", 2607.06, "+2,607.06"], ["No reason recorded", 3, "+3.00"], ["stop_loss", -415.38, "-415.38"]
    ]);
    expect(buildExitReasonBars({ byExitReason: [] } as never)).toBeNull();
    expect(buildExitReasonBars(null)).toBeNull();
  });
});

describe("blocked signals", () => {
  it("gives counts and shares of all signals, most frequent blocker first", () => {
    const [rule] = buildBlockedSignals([
      { rule: "into_a", entered: 26, blocked: [{ reason: "no_volume", count: 3 }, { reason: "window_warming_up", count: 6 }, { reason: "orders_working", count: 2 }] }
    ])!;
    expect(rule).toMatchObject({ rule: "into_a", total: 37, entered: 26, blocked: 11, topBlocker: null });
    expect(rule!.bars.map((bar) => [bar.label, bar.value, bar.valueLabel])).toEqual([
      ["Entered a trade", 26, "26 · 70.3%"], ["window_warming_up", 6, "6 · 16.2%"], ["no_volume", 3, "3 · 8.1%"], ["orders_working", 2, "2 · 5.4%"]
    ]);
    expect(rule!.accessibleData.rows[1]).toEqual(["Blocked: window_warming_up", "6", "16.2%"]);
  });

  it("names the top blocker when blocked signals outnumber entries", () => {
    const [rule] = buildBlockedSignals([
      { rule: "into_b", entered: 2, blocked: [{ reason: "deviation_too_low", count: 12 }, { reason: "no_volume", count: 6 }] }
    ])!;
    expect(rule!.topBlocker).toBe(
      "18 of this rule's 20 entry signals were blocked and 2 traded. The most frequent blocker was deviation_too_low: 12 signals, 60.0% of all."
    );
  });

  it("handles a rule with no signals and a response without a breakdown", () => {
    const [rule] = buildBlockedSignals([{ rule: "quiet", entered: 0, blocked: [] }])!;
    expect(rule).toMatchObject({ total: 0, topBlocker: null });
    expect(buildBlockedSignals(undefined)).toBeNull();
    expect(buildBlockedSignals(null)).toBeNull();
    expect(buildBlockedSignals([])).toEqual([]);
  });
});

describe("data coverage", () => {
  it("finds the longest run without a value", () => {
    expect(longestGap([1, null, null, 2, null, null, null, 3])).toEqual({ length: 3, start: 4 });
    expect(longestGap([1, 2])).toEqual({ length: 0, start: -1 });
  });

  it("draws a short run a day per cell", () => {
    const model = buildCoverageStrip({ dates: days(4), series: {}, closes: { A: [1, null, 3, 4] } }, [{ alias: "A", symbol: "AAA" }]);
    expect(model?.granularity).toBe("day");
    expect(model?.rows[0]).toMatchObject({ id: "A", label: "A · AAA" });
    expect(model?.rows[0]?.cells.map((cell) => [cell.covered, cell.total])).toEqual([[1, 1], [0, 1], [1, 1], [1, 1]]);
    expect(model?.accessibleData.rows[0]).toEqual(["A · AAA", "3", "1", "75.0%", "1 day from 2024-01-02"]);
  });

  it("aggregates a long run by month, with a year label at each January", () => {
    const dates = days(400, "2023-11-15");
    const closes = dates.map((date, index) => (date.startsWith("2024-02") ? null : date.startsWith("2024-03") && index % 2 === 0 ? null : 10));
    const model = buildCoverageStrip({ dates, series: {}, closes: { A: closes, B: dates.map(() => 5) } });
    expect(model?.granularity).toBe("month");
    const cells = model!.rows[0]!.cells;
    expect(cells.map((cell) => cell.label).slice(0, 4)).toEqual(["Nov 2023", "Dec 2023", "Jan 2024", "Feb 2024"]);
    expect(cells[0]).toMatchObject({ covered: 16, total: 16 });
    expect(cells[3]).toMatchObject({ covered: 0, total: 29 });
    expect(cells[4]!.covered).toBeGreaterThan(0);
    expect(cells[4]!.covered).toBeLessThan(cells[4]!.total);
    expect(cells.reduce((sum, cell) => sum + cell.total, 0)).toBe(400);
    expect(model?.rows[1]?.cells.every((cell) => cell.covered === cell.total)).toBe(true);
    // The run starts two cells before January, so only the January cells carry a year.
    expect(model?.ticks).toEqual([{ index: 2, label: "2024" }]);
    expect(model?.description).toContain("B: 400 of 400 trading days");
  });

  it("returns nothing without daily closes", () => {
    expect(buildCoverageStrip(null)).toBeNull();
    expect(buildCoverageStrip({ dates: days(3), series: {}, closes: {} })).toBeNull();
  });
});

describe("studies", () => {
  const grid: SweepGrid = {
    rowParameter: "window", columnParameter: "threshold", columnValues: [1, 1.5],
    rows: [
      { id: "window-10", value: 10, cells: [{ objective: 4200, best: true, failed: false, share: 1 }, { objective: -250, best: false, failed: false, share: 0 }] },
      { id: "window-20", value: 20, cells: [{ objective: null, best: false, failed: true, share: null }, null] }
    ]
  };

  it("shades a signed objective around zero and win rate from its lowest value", () => {
    expect(objectiveIsSigned("NetPnl")).toBe(true);
    expect(objectiveIsSigned("WinRate")).toBe(false);
    const model = buildSweepHeatmap(grid, "NetPnl");
    expect(model).toMatchObject({ scale: "diverging", rowLabels: ["10", "20"], columnLabels: ["1", "1.5"] });
    expect(model.cells[0]).toEqual([
      { value: 4200, text: "+4,200.00", emphasis: true, note: "best" },
      { value: -250, text: "-250.00", emphasis: false, note: undefined }
    ]);
    expect(model.cells[1]).toEqual([{ value: null, text: "Failed", problem: true }, null]);
    expect(buildSweepHeatmap(grid, "WinRate").scale).toBe("sequential");
  });

  it("pairs each window's training and test objective", () => {
    const row = (patch: Partial<WalkForwardRow>): WalkForwardRow => ({
      id: "window-0", position: 1, trainFrom: "2020-01-01", trainTo: "2021-12-31", testFrom: "2022-01-01", testTo: "2022-12-31",
      parameters: {}, trainObjective: 1000, testObjective: 100, testRuleContribution: 100, testTrades: 4, trainRunsFailed: 0, error: null, ...patch
    });
    const model = buildWalkForwardBars([
      row({}),
      row({ id: "window-1", position: 2, testFrom: "2023-01-01", testTo: "2023-12-31", trainObjective: 500, testObjective: null }),
      row({ id: "window-2", position: 3, trainObjective: null, testObjective: null })
    ], "RuleContribution");
    expect(model?.series?.map((series) => series.label)).toEqual(["Training (chosen with hindsight)", "Test (out of sample)"]);
    expect(model?.rows.map((entry) => [entry.label, entry.values, entry.valueLabels])).toEqual([
      ["Window 1 · from 2022-01-01", [1000, 100], ["+1,000.00", "+100.00"]],
      ["Window 2 · from 2023-01-01", [500, null], ["+500.00", "Not available"]]
    ]);
    expect(model?.description).toContain("The test figure was lower than training in 1 of them.");
    expect(buildWalkForwardBars([row({ trainObjective: null, testObjective: null })], "NetPnl")).toBeNull();
  });
});
