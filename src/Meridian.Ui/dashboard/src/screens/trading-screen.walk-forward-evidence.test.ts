import { describe, expect, it } from "vitest";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { PromotionEvaluationResult } from "@/types";
import {
  buildWalkForwardEvidencePanelState,
  buildWalkForwardReportRequest,
  emptyWalkForwardWindow
} from "./trading-screen.walk-forward-evidence";

const candidates = [
  { runId: "train", from: "2025-01-01", to: "2025-06-30", sharpeRatio: 1.4 },
  { runId: "test", from: "2025-07-01", to: "2025-09-30", sharpeRatio: 0.9 }
];

function evaluation(overrides: Partial<PromotionEvaluationResult> = {}): PromotionEvaluationResult {
  return {
    runId: "paper-1", strategyId: "s", strategyName: "S", sourceMode: "Paper", targetMode: "Live",
    isEligible: false, sharpeRatio: 1, maxDrawdownPercent: 0.05, totalReturn: 0.1, reason: "Blocked",
    found: true, ready: true, requiresWalkForwardEvidence: true, walkForwardEvidence: null,
    ...overrides
  };
}

describe("buildWalkForwardReportRequest", () => {
  it("sends only run ids, so every figure comes from the server", () => {
    expect(buildWalkForwardReportRequest([{ trainingRunId: "train", testRunId: "test" }], candidates)).toEqual({
      request: { windows: [{ trainingRunId: "train", testRunId: "test" }] },
      error: null
    });
  });

  it.each([
    [emptyWalkForwardWindow, "Choose a training and a test backtest for window 1"],
    [{ trainingRunId: "train", testRunId: "unknown" }, "Choose a training and a test backtest for window 1"],
    [{ trainingRunId: "test", testRunId: "train" }, "must end before the test backtest starts"],
    [{ trainingRunId: "train", testRunId: "train" }, "must end before the test backtest starts"]
  ])("refuses window %o", (window, message) => {
    const result = buildWalkForwardReportRequest([window], candidates);
    expect(result.request).toBeNull();
    expect(result.error).toContain(message);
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
    expect(state.submitLabel).toBe("Derive report and re-evaluate");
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
    expect(state.submitLabel).toBe("Derive a new report and re-evaluate");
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
