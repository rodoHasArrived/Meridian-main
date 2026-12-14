import { describe, expect, it } from "vitest";
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderEvidenceRecord,
  StrategyBuilderSourcePairEvidence,
  StrategyBuilderSourceRunEvidence,
  StrategyDefinition
} from "@/types";
import {
  buildRecordEvidenceRequest,
  createThesisForm,
  describeApplicability,
  describeCheck,
  describeOutcome,
  describeRequirementStatus,
  describeSuperseded,
  describeThesisHistory,
  describeUnreadable,
  DIRTY_RECORD_REASON,
  evidenceHeadline,
  noteError,
  planThesis,
  recordBlocker,
  shortRevision,
  TOLERANCE_RECORD_REASON,
  type StudyInputs
} from "./strategy-builder-evidence.view-model";
import { NOT_AVAILABLE } from "./strategy-builder-screen.view-model";

const backtest: StrategyBuilderBacktestRequest = {
  definition: { name: "Pair" } as StrategyDefinition, from: "2024-01-01", to: "2024-12-31", initialCash: 100000, slippageBasisPoints: 5
};

const inputs: StudyInputs = {
  ranges: [{ name: "window", values: [10, 20] }],
  sweepObjective: "NetPnl",
  priorTrials: 7,
  walkForwardSettings: { trainingDays: 120, testDays: 60, stepDays: 0, anchoredTraining: true },
  walkForwardObjective: "RuleContribution",
  slippageLevels: [0, 10, 20],
  priceToleranceBasisPoints: 2.5
};

const ran = (source: string): StrategyBuilderSourceRunEvidence =>
  ({ source, status: "Ran", netPnl: 100, totalReturn: 0.001, entries: 6, closedTrades: 6, ruleContribution: 40 });

function pair(patch: Partial<StrategyBuilderSourcePairEvidence> = {}): StrategyBuilderSourcePairEvidence {
  return {
    first: "ALPHA", second: "BETA", agreement: "Identical", sharedEntries: 6, onlyInFirst: 0, onlyInSecond: 0, exitDifferences: 0,
    netPnlDifference: 0, totalReturnDifference: 0, netPnlSignDiffers: false, ruleContributionSignDiffers: false,
    sharedDays: 250, disputedDays: 0, daysOnlyInFirst: 0, daysOnlyInSecond: 0, largestDifferenceBasisPoints: 0, ...patch
  };
}

function record(patch: Partial<StrategyBuilderEvidenceRecord>): StrategyBuilderEvidenceRecord {
  return {
    evidenceId: "ev-1", definitionId: "pair", definitionRevision: "0123456789abcdef", economicFingerprint: "f", kind: "Backtest",
    recordedAt: "2026-03-02T14:00:00Z", recordedBy: "operator", assumptions: { from: "2024-01-01", to: "2024-12-31" }, warnings: [], ...patch
  };
}

describe("recording evidence", () => {
  it("never sends a definition: the server uses the saved revision", () => {
    const request = buildRecordEvidenceRequest("Backtest", "rev-1", backtest, inputs, "  First look.  ");
    expect(request).toEqual({
      kind: "Backtest", expectedRevision: "rev-1", note: "First look.",
      backtest: { from: "2024-01-01", to: "2024-12-31", initialCash: 100000, slippageBasisPoints: 5 }
    });
    expect(JSON.stringify(request)).not.toContain("definition");
    expect(buildRecordEvidenceRequest("Backtest", "rev-1", backtest, inputs, " ")).not.toHaveProperty("note");
  });

  it("adds each study's own settings", () => {
    expect(buildRecordEvidenceRequest("Sweep", "rev-1", backtest, inputs, "")).toMatchObject({
      kind: "Sweep", parameters: inputs.ranges, objective: "NetPnl", priorTrials: 7
    });
    expect(buildRecordEvidenceRequest("Sweep", "rev-1", backtest, { ...inputs, priorTrials: 0 }, "")).not.toHaveProperty("priorTrials");
    expect(buildRecordEvidenceRequest("WalkForward", "rev-1", backtest, inputs, "")).toMatchObject({
      kind: "WalkForward", parameters: inputs.ranges, objective: "RuleContribution", trainingDays: 120, testDays: 60, stepDays: 0, anchoredTraining: true
    });
    expect(buildRecordEvidenceRequest("WalkForward", "rev-1", backtest, { ...inputs, walkForwardSettings: null }, "")).toBeNull();
    expect(buildRecordEvidenceRequest("CostSensitivity", "rev-1", backtest, inputs, "")).toMatchObject({ slippageBasisPoints: [0, 10, 20] });
  });

  it("sends a source comparison with the tolerance entered for that study, and nothing while it is unusable", () => {
    const request = buildRecordEvidenceRequest("SourceAgreement", "rev-1", backtest, inputs, "");
    expect(request).toEqual({
      kind: "SourceAgreement", expectedRevision: "rev-1", priceToleranceBasisPoints: 2.5,
      backtest: { from: "2024-01-01", to: "2024-12-31", initialCash: 100000, slippageBasisPoints: 5 }
    });
    expect(buildRecordEvidenceRequest("SourceAgreement", "rev-1", backtest, { ...inputs, priceToleranceBasisPoints: 0 }, ""))
      .toMatchObject({ priceToleranceBasisPoints: 0 });
    expect(buildRecordEvidenceRequest("SourceAgreement", "rev-1", backtest, { ...inputs, priceToleranceBasisPoints: null }, "")).toBeNull();
    expect(buildRecordEvidenceRequest("Backtest", "rev-1", backtest, inputs, "")).not.toHaveProperty("priceToleranceBasisPoints");
  });

  it("blocks on unsaved edits first, then on what the study's own Run button would say", () => {
    const clear = { dirty: false, sharedBlocker: null, sweepBlocker: null, walkForwardBlocker: null, slippageError: null, toleranceError: null, noteError: null };
    expect(recordBlocker("Backtest", clear)).toBeNull();
    expect(recordBlocker("Backtest", { ...clear, dirty: true, sharedBlocker: "A study is running." })).toBe(DIRTY_RECORD_REASON);
    expect(recordBlocker("Backtest", { ...clear, sharedBlocker: "The definition is not runnable. Fix its errors first." }))
      .toBe("The definition is not runnable. Fix its errors first.");
    const studies = { ...clear, sweepBlocker: "Choose at least one parameter to vary.", walkForwardBlocker: "Fix the walk-forward periods.", slippageError: "Enter at least one slippage level." };
    expect(recordBlocker("Backtest", studies)).toBeNull();
    expect(recordBlocker("Sweep", studies)).toBe("Choose at least one parameter to vary.");
    expect(recordBlocker("WalkForward", studies)).toBe("Fix the walk-forward periods.");
    expect(recordBlocker("CostSensitivity", studies)).toBe("Enter at least one slippage level.");
    expect(recordBlocker("SourceAgreement", studies)).toBeNull();
    const tolerance = { ...clear, toleranceError: "Enter the tolerance as a number of basis points." };
    expect(recordBlocker("SourceAgreement", tolerance)).toBe(TOLERANCE_RECORD_REASON);
    expect(recordBlocker("Backtest", tolerance)).toBeNull();
    expect(recordBlocker("SourceAgreement", { ...tolerance, dirty: true })).toBe(DIRTY_RECORD_REASON);
    expect(noteError("x".repeat(2000))).toBeNull();
    expect(noteError("x".repeat(2001))).toMatch(/at most 2000/);
  });
});

describe("thesis", () => {
  it("needs the rationale, the expected edge and the result that would disprove it", () => {
    expect(planThesis(createThesisForm())).toEqual({
      ok: false,
      errors: {
        rationale: "Say why the strategy should earn a return.",
        expectedEdge: "Say where the return is expected to come from.",
        falsificationCriterion: "Say what result would mean the idea is wrong."
      }
    });
    const plan = planThesis({ rationale: " Yields converge. ", expectedEdge: "The gap.", falsificationCriterion: "Rules add nothing.", benchmark: " ", horizon: "Weeks" });
    expect(plan).toEqual({
      ok: true, errors: {},
      thesis: { rationale: "Yields converge.", expectedEdge: "The gap.", falsificationCriterion: "Rules add nothing.", horizon: "Weeks" }
    });
  });

  it("prefills from the recorded thesis and counts earlier versions", () => {
    expect(createThesisForm({ rationale: "r", expectedEdge: "e", falsificationCriterion: "f", benchmark: null })).toEqual({
      rationale: "r", expectedEdge: "e", falsificationCriterion: "f", benchmark: "", horizon: ""
    });
    expect(describeThesisHistory(0)).toBeNull();
    expect(describeThesisHistory(1)).toBeNull();
    expect(describeThesisHistory(2)).toBe("1 earlier version is kept.");
    expect(describeThesisHistory(4)).toBe("3 earlier versions are kept.");
  });
});

describe("reading retained evidence", () => {
  it("summarises each kind, and never shows a missing figure as zero", () => {
    expect(evidenceHeadline({ record: record({
      backtest: { summary: { netPnl: 1250.5 } as never, attribution: { ruleContribution: -40 } as never, dataQualityWarnings: [], outcomeFingerprint: "x" }
    }) })).toBe("Net P&L +1,250.50; rules added -40.00");
    expect(evidenceHeadline({ record: record({
      backtest: { summary: { netPnl: 0 } as never, attribution: null, dataQualityWarnings: [], outcomeFingerprint: "x" }
    }) })).toBe(`Net P&L 0.00; rules added ${NOT_AVAILABLE}`);
    expect(evidenceHeadline({ record: record({
      kind: "WalkForward",
      walkForward: { windows: 3, windowsScored: 2, outOfSampleRuleContribution: 200, outOfSampleClosedTrades: 12 } as never
    }) })).toBe("Out of sample, 2 of 3 windows scored · Review coverage unknown");
    expect(evidenceHeadline({ record: record({
      kind: "WalkForward", walkForward: { windows: 1, windowsScored: 0, outOfSampleRuleContribution: null } as never
    }) })).toBe("Out of sample, 0 of 1 window scored · Review coverage unknown");
    expect(evidenceHeadline({ record: record({
      kind: "CostSensitivity", costSensitivity: { levels: [{ slippageBasisPoints: 0 }, { slippageBasisPoints: 20 }], breakevenSlippageBasisPoints: 12.5 }
    }) })).toBe("Break-even at 12.5 bp of slippage");
    expect(evidenceHeadline({ record: record({
      kind: "CostSensitivity", costSensitivity: { levels: [{ slippageBasisPoints: 0 }, { slippageBasisPoints: 20 }], breakevenSlippageBasisPoints: null }
    }) })).toBe("No break-even in range (2 levels tested)");
    expect(evidenceHeadline({ record: record({
      kind: "Sweep", sweep: { runs: 6, priorTrials: 3, selection: { status: "Computed", trials: 6, priorTrials: 3, deflatedSharpe: 0.84 } } as never
    }) })).toBe("9 variants tried; deflated Sharpe 0.84");
    expect(evidenceHeadline({ record: record({
      kind: "Sweep", sweep: { runs: 1, priorTrials: 0, selection: { status: "SingleTrial", trials: 1, priorTrials: 0 } } as never
    }) })).toBe(`1 variant tried; deflated Sharpe ${NOT_AVAILABLE}`);
    expect(evidenceHeadline({ record: record({ kind: "Sweep" }) })).toBe(NOT_AVAILABLE);
  });

  it("summarises a source comparison, and reads one source as a comparison that could not be made", () => {
    const headline = (sources: StrategyBuilderSourceRunEvidence[], comparisons: StrategyBuilderSourcePairEvidence[]) =>
      evidenceHeadline({ record: record({ kind: "SourceAgreement", sourceAgreement: { priceToleranceBasisPoints: 10, sources, comparisons } }) });

    expect(headline([ran("ALPHA"), ran("BETA")], [pair({ agreement: "SameTradesDifferentResult", disputedDays: 3, netPnlDifference: 12.5 })]))
      .toBe("2 sources · matching decisions · 3 of 250 instrument-days disputed");
    expect(headline([ran("ALPHA"), ran("BETA")], [pair()])).toBe("2 sources · matching decisions · 0 of 250 instrument-days disputed");
    expect(headline([ran("ALPHA")], [])).toBe("1 source · cannot be compared");
    expect(headline([ran("ALPHA"), { source: "BETA", status: "IncompleteCoverage" }], []))
      .toBe("1 source · cannot be compared · 1 not run");
    expect(headline([ran("ALPHA"), ran("BETA")], [pair({ agreement: "DifferentTrades", onlyInFirst: 1, disputedDays: 1, sharedDays: 1, netPnlSignDiffers: true })]))
      .toBe("2 sources · different decisions · 1 of 1 instrument-day disputed · result changes sign");
    expect(headline([ran("ALPHA"), ran("BETA")], [pair({ agreement: "SameTradesDifferentResult", ruleContributionSignDiffers: true })]))
      .toBe("2 sources · matching decisions · 0 of 250 instrument-days disputed · rules' contribution changes sign");
    expect(headline(
      [ran("ALPHA"), ran("BETA"), ran("GAMMA")],
      [pair({ disputedDays: 1 }), pair({ second: "GAMMA", disputedDays: 4 }), pair({ first: "BETA", second: "GAMMA", agreement: "DifferentTrades" })]
    )).toBe("3 sources · different decisions · up to 4 instrument-days disputed in a pair");
    expect(evidenceHeadline({ record: record({ kind: "SourceAgreement" }) })).toBe(NOT_AVAILABLE);
  });

  it("labels whether a record describes the saved revision", () => {
    expect(describeApplicability("Current")).toEqual({ label: "Current", status: "ready" });
    expect(describeApplicability("LabelOnlyDifference").label).toBe("Label change only");
    expect(describeApplicability("Superseded")).toEqual({ label: "Earlier revision", status: "action" });
    expect(describeApplicability("DefinitionMissing").label).toBe("Definition deleted");
    expect(shortRevision("0123456789abcdef")).toBe("01234567");
    expect(shortRevision(null)).toBe(NOT_AVAILABLE);
  });

  it("maps the review outcome and each requirement status", () => {
    expect(describeOutcome("EvidenceComplete")).toEqual({ label: "Evidence complete", status: "ready" });
    expect(describeOutcome("FindingsToReview")).toEqual({ label: "Findings to review", status: "review" });
    expect(describeOutcome("EvidenceIncomplete")).toEqual({ label: "Evidence incomplete", status: "action" });
    expect(describeOutcome("DefinitionMissing").status).toBe("info");
    expect(describeRequirementStatus("ReviewRequired").label).toBe("Review");
    expect(describeRequirementStatus("NotApplicable").label).toBe("Not applicable");
    expect(describeRequirementStatus("Stale")).toEqual({ label: "Stale", status: "action" });
    expect(describeRequirementStatus("Missing").label).toBe("Missing");
    expect(describeRequirementStatus("Satisfied").status).toBe("ready");
  });

  it("describes a re-run with what was recorded and what was observed", () => {
    expect(describeCheck(null)).toBeNull();
    const base = { checkId: "c", evidenceId: "ev-1", checkedAt: "2026-03-05T14:00:00Z", checkedBy: "operator", detail: "d" };
    expect(describeCheck({ ...base, outcome: "Reproduced" })).toMatchObject({ label: "Reproduced", status: "ready", figures: null });
    expect(describeCheck({ ...base, outcome: "Diverged", recordedNetPnl: 0, observedNetPnl: 3600 }))
      .toMatchObject({ label: "Diverged", figures: "Net P&L 0.00 then, +3,600.00 now." });
    expect(describeCheck({ ...base, outcome: "CouldNotRun", recordedNetPnl: 0, observedNetPnl: null })).toMatchObject({ label: "Could not run", figures: null });
  });

  it("counts superseded and unreadable records in words", () => {
    expect(describeSuperseded(0)).toBeNull();
    expect(describeSuperseded(1)).toBe("1 record was run on an earlier revision and does not count.");
    expect(describeSuperseded(3)).toBe("3 records were run on an earlier revision and do not count.");
    expect(describeUnreadable(0)).toBeNull();
    expect(describeUnreadable(2)).toBe("2 stored records could not be read and are not counted.");
  });
});
