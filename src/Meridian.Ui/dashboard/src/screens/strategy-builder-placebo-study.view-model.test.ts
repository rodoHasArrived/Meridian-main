import { describe, expect, it } from "vitest";
import type { StrategyBuilderPlaceboResult } from "@/types";
import {
  buildPlaceboHistogram,
  buildPlaceboRows,
  formatPlaceboReturn,
  formatPValue,
  parsePlaceboDraws,
  parsePlaceboSeed,
  placeboHeadline,
  pValueFloorNote
} from "./strategy-builder-placebo-study.view-model";

const validation = { isRunnable: true, diagnostics: [] };

function result(overrides: Partial<StrategyBuilderPlaceboResult> = {}): StrategyBuilderPlaceboResult {
  return {
    tradesCompared: 24, excludedTrades: 0, sessions: 250, draws: 1000, seed: 20261220,
    actualMeanReturn: 0.0125, realizedNetMeanReturn: 0.0091,
    placeboMeanReturn: 0.002, placeboMedian: 0.0019, placeboP05: -0.004, placeboP95: 0.008, placeboStandardDeviation: 0.0036,
    timingContribution: 0.0105, drawsAtOrAboveActual: 3, drawsAtOrBelowActual: 997, pValue: 4 / 1001, lowerTailPValue: 998 / 1001,
    histogram: [{ lower: -0.01, upper: 0, count: 300 }, { lower: 0, upper: 0.01, count: 650 }, { lower: 0.01, upper: 0.02, count: 50 }],
    actualPosition: "WithinRange", actualBin: 2, reading: "BeatsRandomTiming",
    reason: "The 24 trades returned 1.25% each on average from close to close.",
    ...overrides
  };
}

describe("placebo study inputs", () => {
  it("takes a whole number of draws between 100 and 5,000", () => {
    expect(parsePlaceboDraws("1000")).toEqual({ value: 1000, error: null });
    expect(parsePlaceboDraws(" 100 ")).toEqual({ value: 100, error: null });
    expect(parsePlaceboDraws("5000").value).toBe(5000);
    for (const text of ["99", "5001", "", "abc", "250.5", "1e3"]) {
      expect(parsePlaceboDraws(text)).toEqual({ value: null, error: "Enter a whole number of draws between 100 and 5,000." });
    }
  });

  it("takes any 32-bit whole number as the seed", () => {
    expect(parsePlaceboSeed("20261220")).toEqual({ value: 20261220, error: null });
    expect(parsePlaceboSeed("-7").value).toBe(-7);
    expect(parsePlaceboSeed("0").value).toBe(0);
    expect(parsePlaceboSeed("2147483647").value).toBe(2147483647);
    expect(parsePlaceboSeed("2147483648").value).toBeNull();
    expect(parsePlaceboSeed("1.5").error).toBe("Enter the seed as a whole number that fits in 32 bits.");
    expect(parsePlaceboSeed("").value).toBeNull();
  });
});

describe("placebo study formatting", () => {
  it("writes returns as signed percentages and a missing one as unavailable, never zero", () => {
    expect(formatPlaceboReturn(0.0125)).toBe("+1.25%");
    expect(formatPlaceboReturn(-0.004)).toBe("-0.40%");
    expect(formatPlaceboReturn(null)).not.toMatch(/0/);
    expect(formatPlaceboReturn(undefined)).toBe(formatPlaceboReturn(null));
  });

  it("writes the p-value to four places with the floor its draws allow", () => {
    expect(formatPValue(4 / 1001)).toBe("0.0040");
    expect(formatPValue(1)).toBe("1.0000");
    expect(pValueFloorNote(1000)).toBe("With 1,000 draws it cannot be lower than 1 in 1,001 (0.0010).");
    expect(pValueFloorNote(100)).toBe("With 100 draws it cannot be lower than 1 in 101 (0.0099).");
  });

  it("titles each reading as evidence about this sample and quotes the service's reason", () => {
    expect(placeboHeadline({ validation, result: result() })).toEqual({
      tone: "success",
      title: "In this sample, the entry dates did better than random ones",
      text: "The 24 trades returned 1.25% each on average from close to close."
    });
    expect(placeboHeadline({ validation, result: result({ reading: "Inconclusive" }) })).toMatchObject({
      tone: "info", title: "The entry dates cannot be told apart from random ones"
    });
    expect(placeboHeadline({ validation, result: result({ reading: "WorseThanRandomTiming" }) })).toMatchObject({
      tone: "warning", title: "In this sample, the entry dates did worse than random ones"
    });
    expect(placeboHeadline({ validation, error: "A placebo comparison needs at least 10 closed trades; this run closed 3." })).toBeNull();
    expect(placeboHeadline({ validation, result: null })).toBeNull();
  });

  it("lists the figures in reading order", () => {
    const rows = buildPlaceboRows(result());
    expect(rows.map((row) => [row.id, row.value])).toEqual([
      ["actual", "+1.25%"],
      ["placebo", "+0.20%"],
      ["range", "-0.40% to +0.80%"],
      ["timing", "+1.05%"],
      ["pValue", "0.0040"],
      ["trades", "24"],
      ["realized", "+0.91%"]
    ]);
    expect(rows[2]!.note).toBe("Nearest rank; the median is +0.19% and the standard deviation 0.36%.");
    expect(rows[4]!.note).toBe("3 of 1,000 draws did at least as well. With 1,000 draws it cannot be lower than 1 in 1,001 (0.0010).");
    expect(rows[5]!.note).toBe("No closed trade was left out. Random entries fall on 250 sessions.");
    expect(rows[6]!.note).toContain("not part of the comparison");
  });

  it("says how many trades were left out, and shows a missing realized figure as unavailable", () => {
    const rows = buildPlaceboRows(result({ excludedTrades: 2, realizedNetMeanReturn: null }));
    expect(rows[5]!.note).toBe("2 closed trades were left out because they could not be priced close to close. They are not counted as a zero return.");
    expect(rows[6]!.value).toBe(formatPlaceboReturn(null));
    expect(buildPlaceboRows(result({ excludedTrades: 1 }))[5]!.note)
      .toBe("1 closed trade was left out because it could not be priced close to close. It is not counted as a zero return.");
  });
});

describe("placebo study histogram", () => {
  it("keeps the service's bins and marks the actual inside them", () => {
    const chart = buildPlaceboHistogram(result())!;
    expect(chart.bins).toEqual([{ x0: -0.01, x1: 0, count: 300 }, { x0: 0, x1: 0.01, count: 650 }, { x0: 0.01, x1: 0.02, count: 50 }]);
    expect(chart.mean).toBe(0.002);
    expect(chart.reference).toEqual({ value: 0.0125, label: "Actual +1.25%" });
    expect(chart.description).toBe(
      "1,000 random-timing draws, from -1.00% to +2.00% per trade with a mean of +0.20%. The actual +1.25% lies inside the range of the draws."
    );
    expect(chart.accessibleData.rows).toEqual([
      ["-1.00%", "0.00%", "300", "No"],
      ["0.00%", "+1.00%", "650", "No"],
      ["+1.00%", "+2.00%", "50", "Yes"]
    ]);
  });

  it("widens the axis with an empty bin when the actual lies outside every draw", () => {
    const above = buildPlaceboHistogram(result({ actualMeanReturn: 0.05, actualPosition: "AboveRange", actualBin: null }))!;
    expect(above.bins).toHaveLength(4);
    expect(above.bins[3]).toMatchObject({ x0: 0.02, count: 0 });
    expect(above.bins[3]!.x1).toBeGreaterThan(0.05);
    expect(above.bins.reduce((sum, bin) => sum + bin.count, 0)).toBe(1000);
    expect(above.description).toContain("The actual +5.00% lies above every draw.");
    expect(above.accessibleData.rows.every((row) => row[3] === "No")).toBe(true);

    const below = buildPlaceboHistogram(result({ actualMeanReturn: -0.03, actualPosition: "BelowRange", actualBin: null }))!;
    expect(below.bins[0]).toMatchObject({ x1: -0.01, count: 0 });
    expect(below.bins[0]!.x0).toBeLessThan(-0.03);
    expect(below.description).toContain("lies below every draw");
  });

  it("gives a single bin of identical draws a width, and returns nothing without bins", () => {
    const flat = buildPlaceboHistogram(result({
      actualMeanReturn: 0.01, placeboMeanReturn: 0.01, histogram: [{ lower: 0.01, upper: 0.01, count: 1000 }], actualBin: 0
    }))!;
    expect(flat.bins).toHaveLength(1);
    expect(flat.bins[0]!.x1).toBeGreaterThan(flat.bins[0]!.x0);
    expect(flat.bins[0]!.count).toBe(1000);
    expect(buildPlaceboHistogram(result({ histogram: [] }))).toBeNull();
  });
});
