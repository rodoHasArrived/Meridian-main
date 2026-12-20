import { describe, expect, it } from "vitest";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { PromotionEvaluationResult } from "@/types";
import {
  buildWalkForwardEvidencePanelState,
  buildWalkForwardEvidenceRequest,
  emptyWalkForwardEvidenceForm
} from "./trading-screen.walk-forward-evidence";

const filled = {
  outOfSampleSharpe: "0.8",
  outOfSampleMaxDrawdownPercent: "12.5",
  degradationRatio: "0.7",
  windowCount: "6",
  sourceReference: "  reports/wf.json "
};

function evaluation(overrides: Partial<PromotionEvaluationResult> = {}): PromotionEvaluationResult {
  return {
    runId: "paper-1", strategyId: "s", strategyName: "S", sourceMode: "Paper", targetMode: "Live",
    isEligible: false, sharpeRatio: 1, maxDrawdownPercent: 0.05, totalReturn: 0.1, reason: "Blocked",
    found: true, ready: true, requiresWalkForwardEvidence: true, walkForwardEvidence: null,
    ...overrides
  };
}

describe("buildWalkForwardEvidenceRequest", () => {
  it("converts percent drawdown entry to the fraction the policy compares and trims the report reference", () => {
    expect(buildWalkForwardEvidenceRequest(filled)).toEqual({
      request: {
        outOfSampleSharpeRatio: 0.8,
        outOfSampleMaxDrawdownPercent: 0.125,
        degradationRatio: 0.7,
        windowCount: 6,
        sourceReference: "reports/wf.json"
      },
      error: null
    });
  });

  it("keeps failing figures recordable so the policy, not the form, judges them", () => {
    const result = buildWalkForwardEvidenceRequest({ ...filled, outOfSampleSharpe: "-0.4", degradationRatio: "0.1" });
    expect(result.error).toBeNull();
    expect(result.request?.outOfSampleSharpeRatio).toBe(-0.4);
  });

  it.each([
    [{ outOfSampleSharpe: "" }, "out-of-sample Sharpe"],
    [{ outOfSampleSharpe: "abc" }, "out-of-sample Sharpe"],
    [{ outOfSampleMaxDrawdownPercent: "-3" }, "non-negative percentage"],
    [{ degradationRatio: "Infinity" }, "degradation ratio"],
    [{ windowCount: "0" }, "at least one"],
    [{ windowCount: "2.5" }, "at least one"],
    [{ sourceReference: "   " }, "retained walk-forward report"]
  ])("refuses incomplete input %o", (patch, message) => {
    const result = buildWalkForwardEvidenceRequest({ ...filled, ...patch });
    expect(result.request).toBeNull();
    expect(result.error).toContain(message);
  });

  it("refuses an empty form", () => {
    expect(buildWalkForwardEvidenceRequest(emptyWalkForwardEvidenceForm).request).toBeNull();
  });
});

describe("buildWalkForwardEvidencePanelState", () => {
  it("is hidden before evaluation and for promotions that neither need nor carry evidence", () => {
    expect(buildWalkForwardEvidencePanelState(null).visible).toBe(false);
    expect(buildWalkForwardEvidencePanelState(evaluation({ targetMode: "Paper", requiresWalkForwardEvidence: false })).visible).toBe(false);
    expect(buildWalkForwardEvidencePanelState(evaluation({ found: false })).visible).toBe(false);
  });

  it("explains the live block when no evidence is recorded", () => {
    const state = buildWalkForwardEvidencePanelState(evaluation());
    expect(state.visible).toBe(true);
    expect(state.statusTone).toBe("danger");
    expect(state.recordedRows).toEqual([]);
    expect(state.submitLabel).toBe("Record evidence and re-evaluate");
  });

  it("shows recorded figures with provenance and flags evidence the policy still rejects", () => {
    const state = buildWalkForwardEvidencePanelState(evaluation({
      blockingReasons: ["Out-of-sample Sharpe 0.20 is below required 0.50."],
      walkForwardEvidence: {
        outOfSampleSharpeRatio: 0.2, outOfSampleMaxDrawdownPercent: 0.11, degradationRatio: 0.4,
        windowCount: 5, recordedAt: "2026-12-20T10:00:00Z", sourceReference: "reports/wf-weak.json"
      }
    }));
    expect(state.statusTone).toBe("warning");
    expect(state.submitLabel).toBe("Replace evidence and re-evaluate");
    expect(Object.fromEntries(state.recordedRows.map((row) => [row.id, row.value]))).toMatchObject({
      "oos-sharpe": "0.20",
      "oos-drawdown": "11.0%",
      degradation: "0.40",
      windows: "5",
      source: "reports/wf-weak.json"
    });
  });

  it("stays visible for a paper target that already carries evidence", () => {
    const state = buildWalkForwardEvidencePanelState(evaluation({
      targetMode: "Paper",
      requiresWalkForwardEvidence: false,
      walkForwardEvidence: {
        outOfSampleSharpeRatio: 1, outOfSampleMaxDrawdownPercent: 0.05, degradationRatio: 0.9,
        windowCount: 4, recordedAt: "2026-12-20T10:00:00Z", sourceReference: null
      }
    }));
    expect(state.visible).toBe(true);
    expect(state.statusTone).toBe("success");
    expect(state.recordedRows.find((row) => row.id === "source")?.value).toBe(VALUE_STATE_LABELS.unavailable);
  });
});
