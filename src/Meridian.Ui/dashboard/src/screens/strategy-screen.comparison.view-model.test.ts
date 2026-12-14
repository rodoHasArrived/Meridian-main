import { describe, expect, it } from "vitest";
import { buildRunComparisonOverlay, describeRunSelectionRefusal, RUN_OVERLAY_MAX_POINTS, type RunCurveInput } from "./strategy-screen.comparison.view-model";
import type { EquityCurvePoint } from "@/types";

function points(entries: Array<[string, number]>): EquityCurvePoint[] {
  return entries.map(([date, totalEquity]) => ({ date: `${date}T00:00:00Z`, totalEquity, cash: 0, dailyReturn: 0, drawdownFromPeak: 0, drawdownFromPeakPercent: 0 }));
}
const run = (runId: string, entries: Array<[string, number]> | null, error: string | null = null): RunCurveInput =>
  ({ runId, label: `Run ${runId}`, points: entries ? points(entries) : null, error });

describe("buildRunComparisonOverlay", () => {
  it("draws only the dates every run shares, carrying each run's last value forward, rebased to 100", () => {
    const overlay = buildRunComparisonOverlay([
      run("a", [["2026-01-01", 200], ["2026-01-03", 220], ["2026-01-05", 210]]),
      run("b", [["2026-01-02", 50], ["2026-01-04", 60], ["2026-01-06", 40]])
    ]);
    if ("unavailable" in overlay) throw new Error(overlay.unavailable);
    expect(overlay.window).toEqual({ start: "2026-01-02", end: "2026-01-05" });
    expect(overlay.labels).toEqual(["2026-01-02", "2026-01-03", "2026-01-04", "2026-01-05"]);
    // Run a on 01-02 is its 01-01 value (200), carried forward.
    const rounded = (values: number[]) => values.map((value) => Math.round(value * 1e9) / 1e9);
    expect(rounded(overlay.equity[0]!.points)).toEqual([100, 110, 110, 105]);
    expect(rounded(overlay.equity[1]!.points)).toEqual([100, 100, 120, 120]);
  });

  it("measures drawdown from each run's peak within the window, in percent", () => {
    const overlay = buildRunComparisonOverlay([
      run("a", [["2026-01-01", 100], ["2026-01-02", 120], ["2026-01-03", 90]]),
      run("b", [["2026-01-01", 100], ["2026-01-02", 100], ["2026-01-03", 100]])
    ]);
    if ("unavailable" in overlay) throw new Error(overlay.unavailable);
    expect(overlay.drawdown[0]!.points.map((value) => Number(value.toFixed(2)))).toEqual([0, 0, -25]);
    expect(overlay.drawdown[1]!.points).toEqual([0, 0, 0]);
    expect(overlay.equityTable.columns).toEqual(["Date", "Run a", "Run b"]);
    expect(overlay.equityTable.rows[2]).toEqual(["2026-01-03", 90, 100]);
  });

  it("names runs it cannot draw and still draws the others", () => {
    const overlay = buildRunComparisonOverlay([
      run("a", [["2026-01-01", 100], ["2026-01-02", 101]]),
      run("b", [["2026-01-01", 100], ["2026-01-02", 99]]),
      run("c", null, "Not found"),
      run("d", [["2026-01-01", 100]])
    ]);
    if ("unavailable" in overlay) throw new Error(overlay.unavailable);
    expect(overlay.equity.map((series) => series.runId)).toEqual(["a", "b"]);
    expect(overlay.omitted).toEqual(["Run c: equity curve unavailable", "Run d: fewer than two equity points"]);
  });

  it("explains when nothing can be overlaid", () => {
    expect(buildRunComparisonOverlay([run("a", [["2026-01-01", 1], ["2026-01-02", 2]]), run("b", null, "boom")]))
      .toMatchObject({ unavailable: expect.stringMatching(/at least two runs/) });
    expect(buildRunComparisonOverlay([run("a", [["2026-01-01", 1], ["2026-01-02", 2]]), run("b", [["2026-02-01", 1], ["2026-02-02", 2]])]))
      .toMatchObject({ unavailable: "The selected runs share no dates, so their curves cannot be overlaid." });
  });

  it("samples a long window evenly, keeping both ends", () => {
    const days = Array.from({ length: 400 }, (_, index) => [new Date(Date.UTC(2025, 0, 1 + index)).toISOString().slice(0, 10), 100 + index] as [string, number]);
    const overlay = buildRunComparisonOverlay([run("a", days), run("b", days)]);
    if ("unavailable" in overlay) throw new Error(overlay.unavailable);
    expect(overlay.labels).toHaveLength(RUN_OVERLAY_MAX_POINTS);
    expect(overlay.labels[0]).toBe(days[0]![0]);
    expect(overlay.labels.at(-1)).toBe(days.at(-1)![0]);
  });
});

describe("describeRunSelectionRefusal", () => {
  it("explains a refused fifth run and is silent otherwise", () => {
    expect(describeRunSelectionRefusal(["a", "b", "c", "d"], "e", "Carry Alpha")).toBe("Compare holds 4 runs. Remove one from the selection to add Carry Alpha.");
    expect(describeRunSelectionRefusal(["a", "b", "c", "d"], "a", "Run a")).toBeNull();
    expect(describeRunSelectionRefusal(["a"], "b", "Run b")).toBeNull();
  });
});

describe("retained window evidence", () => {
  const daily = (n: number, value: (i: number) => number) => Array.from({ length: n }, (_, i): [string, number] =>
    [new Date(Date.UTC(2025, 0, i + 1)).toISOString().slice(0, 10), value(i)]);
  const control = run("control", daily(239, () => 100));
  function compare(...runs: RunCurveInput[]) {
    const overlay = buildRunComparisonOverlay(runs);
    if ("unavailable" in overlay) throw new Error(overlay.unavailable);
    return overlay;
  }

  it("retains the previously skipped peak and uses it for every later drawdown", () => {
    const overlay = compare(run("a", daily(239, (i) => i === 1 ? 200 : 100)), control);
    expect(overlay.labels).toHaveLength(120);
    expect(overlay.labels.slice(0, 3)).toEqual(["2025-01-01", "2025-01-02", "2025-01-03"]);
    expect(overlay.paths[0]?.decline).toEqual({ peak: 1, trough: 2, recovery: null });
    expect(overlay.paths[0]?.values).toHaveLength(239);
    expect(overlay.drawdown[0]?.points.slice(2)).toEqual(Array(118).fill(-50));
    expect(overlay.paths[1]?.decline).toBeNull();
  });

  it("retains each peer's worst episode, equal-high recovery and first tied trough at large scale", () => {
    const overlay = compare(...[1, 3001, 6001, 9001].map((start) => run(String(start),
      daily(10000, (i) => i === start || i === start + 1 ? 30 : 40))));
    expect(new Set(overlay.plotted).size).toBe(120);
    expect(overlay.plotted).toEqual([...overlay.plotted].sort((a, b) => a - b));
    for (const path of overlay.paths) {
      const trough = Number(path.runId);
      expect(path.decline).toEqual({ peak: trough - 1, trough, recovery: trough + 2 });
      expect(overlay.plotted).toEqual(expect.arrayContaining([trough - 1, trough, trough + 2]));
      expect(path.values[trough]?.drawdown).toBe(-25);
    }
  });

  it("rebases a carried opening, ignores pre-window highs and distinguishes real zero and negative equity", () => {
    const overlay = compare(run("a", [
      ["2025-01-05", -10], ["2025-01-01", 500], ["2025-01-02", 50], ["2025-01-04", 0], ["2025-01-06", 50]
    ]), run("b", [["2025-01-03", 1], ["2025-01-06", 2]]));
    expect(overlay.paths[0]?.decline).toEqual({ peak: 0, trough: 2, recovery: 3 });
    expect(overlay.drawdown[0]?.points).toEqual([0, -100, -120, 0]);
    expect(overlay.equityTable.rows[0]).toEqual(["2025-01-03", "100 carried from 2025-01-02", 100]);
    expect(overlay.paths[1]?.carries).toBe(2);
  });

  it("removes an unusable narrow curve from the alignment calendar", () => {
    const overlay = compare(control, run("b", daily(239, () => 60)),
      run("bad", [["2025-02-01", 0], ["2025-02-02", 90]]));
    expect(overlay.omitted).toEqual(["Run bad: equity at the window start is not positive"]);
    expect(overlay.days).toHaveLength(239);
  });

  it.each([
    ["2025-02-29", 55, "invalid observation date"],
    ["2025-01-01", 55, "duplicate observation date"],
    ["2025-01-02", NaN, "missing or invalid equity"]
  ] as const)("refuses ambiguous curves (%s, %s) instead of interpolating across them", (date, value, reason) => {
    const bad = run("x", [["2025-01-01", 1], [date, value], ["2025-03-01", 20]]);
    expect(buildRunComparisonOverlay([bad, control])).toMatchObject({ omitted: [`Run x: ${reason}`] });
  });

  it("keeps the first of equal fractional losses with different decimal peaks", () => {
    const path = compare(run("tie", daily(4, (i) => [100.10, 90.09, 120, 108][i]!)), control).paths[0]!;
    expect(path.decline).toEqual({ peak: 0, trough: 1, recovery: 2 });
  });

  it("does not present an entirely carried peer as a flat series", () => {
    const short = run("a", [["2025-01-10", 10], ["2025-01-20", 12]]);
    const sparse = run("b", [["2025-01-01", 15], ["2025-02-01", 20]]);
    const overlay = compare(short, sparse, control);
    expect(overlay.omitted).toEqual(["Run b: no observations inside the shared window"]);
    expect(overlay.equity.map((series) => series.slot)).toEqual([0, 2]);
  });

  it("declines single-day comparisons instead of implying flat performance", () => {
    expect(buildRunComparisonOverlay([control, run("a", [["2025-08-27", 1], ["2025-08-28", 2]])]))
      .toMatchObject({ unavailable: expect.stringContaining("Only one shared date") });
  });
});
