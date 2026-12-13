import { describe, expect, it } from "vitest";
import type { StrategyBuilderProviderComparison, StrategyBuilderProviderRun, StrategyBuilderProviderSensitivityResponse } from "@/types";
import {
  agreementSummary,
  describeRunStatus,
  parsePriceTolerance,
  planSources,
  priceFindings,
  sourceStudyHeadline
} from "@/screens/strategy-builder-source-study.view-model";

const validation = { isRunnable: true, diagnostics: [] };

function comparison(patch: Partial<StrategyBuilderProviderComparison> = {}): StrategyBuilderProviderComparison {
  return {
    first: "ALPHA", second: "BETA", agreement: "Identical", sharedEntries: 3, onlyInFirst: 0, onlyInSecond: 0, exitDifferences: 0,
    netPnlDifference: 0, totalReturnDifference: 0, netPnlSignDiffers: false, ruleContributionSignDiffers: false,
    prices: [{ alias: "X", symbol: "DIP", sharedDays: 30, disputedDays: 0, onlyInFirst: 0, onlyInSecond: 0 }], entryDifferences: [],
    impact: {
      firstRepeatedSessions: false, secondRepeatedSessions: false, sharedDates: 30, firstOnlyDates: 0, secondOnlyDates: 0, ambiguousDates: 0, differentDates: 0,
      firstDifference: null, widestDifference: null, lastShared: { date: "2025-01-03", firstEquity: 100, secondEquity: 100, difference: 0 },
      firstMaxDrawdown: 0, secondMaxDrawdown: 0, firstFillCount: 6, secondFillCount: 6, differentFillDates: 0,
      firstFillDifference: null, commissionDifference: 0, beforeCommissionDifference: 0, incomplete: false, needsReview: false
    }, ...patch
  };
}

function run(source: string, patch: Partial<StrategyBuilderProviderRun> = {}): StrategyBuilderProviderRun {
  return { source, status: "Ran", coverage: [{ symbol: "DIP", source, bars: 30 }], missingSymbols: [], ...patch };
}

function response(patch: Partial<StrategyBuilderProviderSensitivityResponse>): StrategyBuilderProviderSensitivityResponse {
  return { validation, priceToleranceBasisPoints: 10, runs: [], comparisons: [], ...patch };
}

describe("source selection and coverage", () => {
  it("only omits the restriction in all-source mode", () => {
    expect(planSources(null)).toEqual({ error: null });
    expect(planSources(" Alpha Feed \r\n\nBETA ")).toEqual({ sources: ["Alpha Feed", "BETA"], error: null });
    expect(planSources("A\nB\nC\nD\nE\nF").error).toBeNull();
    for (const input of ["", "A", "A\n a ", "A\nB\nC\nD\nE\nF\nG"]) {
      expect(planSources(input).error).toBeTruthy();
    }
  });

  it("does not treat matching decisions as evidence of matching closes", () => {
    const price = comparison().prices[0]!;
    for (const prices of [[], [{ ...price, sharedDays: 0 }], [{ ...price, onlyInSecond: 1 }], [{ ...price, disputedDays: 1 }]]) {
      const pair = comparison({ prices, netPnlDifference: 0.009 });
      expect(sourceStudyHeadline(response({ runs: [run("ALPHA"), run("BETA")], comparisons: [pair] })))
        .toMatchObject({ tone: "warning", title: "Matching decisions, check the price evidence" });
      expect(priceFindings(pair).disputed).toBe(prices[0]?.disputedDays === 1);
    }
  });
});

describe("parsePriceTolerance", () => {
  it("accepts zero and the upper bound and refuses text and values outside them", () => {
    expect(parsePriceTolerance(" 10 ")).toEqual({ basisPoints: 10, error: null });
    expect(parsePriceTolerance("0")).toEqual({ basisPoints: 0, error: null });
    expect(parsePriceTolerance("10000").basisPoints).toBe(10000);
    expect(parsePriceTolerance("").basisPoints).toBeNull();
    expect(parsePriceTolerance("ten").error).toMatch(/number of basis points/);
    expect(parsePriceTolerance("-1").error).toMatch(/between 0 and 10000/);
    expect(parsePriceTolerance("10001").error).toMatch(/between 0 and 10000/);
  });
});

describe("describeRunStatus", () => {
  it("names the instruments a source lacks and repeats a refusal's reason", () => {
    expect(describeRunStatus(run("ALPHA"))).toBe("Ran");
    expect(describeRunStatus(run("BETA", { status: "IncompleteCoverage", missingSymbols: ["HOLD", "TLT"] })))
      .toBe("Not run: no bars for HOLD, TLT");
    expect(describeRunStatus(run("GAMMA", { status: "Failed", error: "No stored daily bars." }))).toBe("Refused: No stored daily bars.");
  });
});

describe("agreementSummary", () => {
  it("states the decision match and the engine threshold", () => {
    const summary = agreementSummary(comparison());
    expect(summary).toMatchObject({ label: "Matching decisions, similar P&L", tone: "success" });
    expect(summary.detail).toContain("the same 3 trades");
    expect(summary.detail).toContain("less than 0.01");
  });

  it("calls out opposite signs even when entry and exit decisions match", () => {
    const pair = comparison({ ruleContributionSignDiffers: true });
    expect(agreementSummary(pair).tone).toBe("danger");
    expect(agreementSummary(pair).detail).toContain("The rules added value");
    expect(agreementSummary({ ...pair, agreement: "SameTradesDifferentResult", netPnlSignDiffers: true }).detail)
      .toContain("One run made money");
  });

  it("states the difference as the second source against the first", () => {
    const summary = agreementSummary(comparison({ agreement: "SameTradesDifferentResult", netPnlDifference: -12.5 }));
    expect(summary.tone).toBe("warning");
    expect(summary.detail).toContain("BETA's net P&L is -12.50 against ALPHA's.");
  });

  it("counts one-sided trades per source and flags a change of sign as the worst case", () => {
    const differing = comparison({ agreement: "DifferentTrades", sharedEntries: 4, onlyInFirst: 1, onlyInSecond: 2, exitDifferences: 1, netPnlDifference: 2345.5 });
    expect(agreementSummary(differing)).toMatchObject({ label: "Different trades", tone: "warning" });
    expect(agreementSummary(differing).detail).toContain("4 entered by both, 1 only on ALPHA, 2 only on BETA, 1 shared but exited differently");
    expect(agreementSummary(differing).detail).toContain("+2,345.50");

    const flipped = agreementSummary({ ...differing, netPnlSignDiffers: true });
    expect(flipped.tone).toBe("danger");
    expect(flipped.detail).toContain("One run made money and the other lost it.");
    const contribution = agreementSummary({ ...differing, ruleContributionSignDiffers: true });
    expect(contribution.tone).toBe("danger");
    expect(contribution.detail).toContain("The rules added value on one source and cost it on the other.");
  });
});

describe("sourceStudyHeadline", () => {
  it("does not read one source, or one complete source, as agreement", () => {
    expect(sourceStudyHeadline(response({ runs: [run("ALPHA")] }))).toMatchObject({ tone: "info", title: "Nothing to compare" });
    const partial = sourceStudyHeadline(response({ runs: [run("ALPHA"), run("BETA", { status: "IncompleteCoverage", missingSymbols: ["HOLD"] })] }));
    expect(partial.title).toBe("Nothing to compare");
    expect(partial.detail).toContain("1 of 2 source runs completed");
    expect(sourceStudyHeadline(response({ runs: [run("BETA", { status: "Failed" })] })).detail).toContain("0 of 1");
    expect(sourceStudyHeadline(response({ runs: [] })).detail).toContain("0 of 0");
  });

  it("ranks a change of sign above different trades above different prices above agreement", () => {
    const identical = comparison();
    const prices = comparison({ agreement: "SameTradesDifferentResult" });
    const trades = comparison({ agreement: "DifferentTrades" });
    const contribution = comparison({ agreement: "DifferentTrades", ruleContributionSignDiffers: true });
    const sign = comparison({ agreement: "DifferentTrades", netPnlSignDiffers: true });
    const title = (comparisons: StrategyBuilderProviderComparison[]) => sourceStudyHeadline(response({ runs: [run("ALPHA"), run("BETA")], comparisons })).title;

    expect(title([identical])).toBe("The measured outcomes agree");
    expect(title([comparison({ impact: null })])).toBe("Limited comparison");
    expect(title([comparison({ sharedEntries: 0 })])).toBe("Limited comparison");
    expect(title([comparison({ impact: { ...identical.impact!, needsReview: true, differentFillDates: 2 } })])).toBe("Similar ending P&L needs a closer look");
    expect(title([identical, prices])).toBe("Same decisions, different P&L");
    expect(title([prices, trades])).toBe("The sources trade differently");
    expect(title([trades, contribution])).toBe("Whether the rules add value depends on the source");
    expect(title([contribution, sign, identical])).toBe("The result changes sign with the source");
    expect(sourceStudyHeadline(response({ runs: [run("ALPHA"), run("BETA")], comparisons: [identical] })).detail)
      .toContain("Agreement does not make either source right.");
  });
});
