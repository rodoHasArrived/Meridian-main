// @vitest-environment node
import { describe, expect, it } from "vitest";
import { buildTradingOperatorFocusItems } from "@/screens/trading-screen.operator-focus";
import type { OperatorWorkItem, TradingAcceptanceGate, TradingWorkspaceResponse } from "@/types";

const gate = (gateId: string, label: string, status: TradingAcceptanceGate["status"] = "Blocked"): TradingAcceptanceGate =>
  ({ gateId, label, status, detail: `${gateId} detail`, sessionId: null, runId: null, auditReference: null });
const work = (workItemId: string, kind: OperatorWorkItem["kind"], tone: OperatorWorkItem["tone"] = "Critical"): OperatorWorkItem =>
  ({ workItemId, kind, label: workItemId, detail: "", tone, createdAt: "2026-05-14T00:00:00Z", runId: null, fundAccountId: null, auditReference: null });
const ids = (gates: TradingAcceptanceGate[], workItems: OperatorWorkItem[]) => buildTradingOperatorFocusItems({
  readiness: { acceptanceGates: gates, workItems, controls: { circuitBreakerOpen: false } }
} as unknown as TradingWorkspaceResponse).map((item) => item.id);

describe("trading focus items", () => {
  it("lists a gate and the work item raised from the same check once", () => {
    expect(ids(
      [gate("broker-execution-reconciliation", "Broker execution reconciliation"), gate("reconciliation", "Reconciliation policy", "ReviewRequired")],
      [work("broker-execution-reconciliation-alpaca", "BrokerExecutionReconciliation"), work("reconciliation-policy", "ReconciliationBreak", "Warning")]
    )).toEqual(["work-item:broker-execution-reconciliation-alpaca", "work-item:reconciliation-policy"]);
  });

  it("keeps a gate no work item states, or that is worse than the one that does", () => {
    expect(ids([gate("risk-rules", "Risk rules healthy")], [work("paper-session-missing", "PaperReplay")]))
      .toEqual(["work-item:paper-session-missing", "trading-gate:risk-rules"]);
    expect(ids([gate("promotion", "Promotion trace complete")], [work("promotion-decision-missing", "PromotionReview", "Warning")]))
      .toEqual(["work-item:promotion-decision-missing", "trading-gate:promotion"]);
  });

  it("never lets a snoozable warning stand in for a blocked signal", () => {
    const sync = (health: string) => buildTradingOperatorFocusItems({ readiness: { acceptanceGates: [], controls: null,
      workItems: [{ ...work("brokerage-sync-attention-a1", "BrokerageSync", "Warning"), fundAccountId: "a1" }],
      brokerageSync: { fundAccountId: "a1", health, warnings: [], lastError: null, positionCount: 0, openOrderCount: 0, securityMissingCount: 0 }
    } } as unknown as TradingWorkspaceResponse).map((item) => item.id);
    expect(sync("Stale")).toEqual(["work-item:brokerage-sync-attention-a1"]);
    expect(sync("Failed")).toContain("brokerage-sync:a1");
  });

  it("titles a failing gate by its problem even when an older host sends the condition it should meet", () => {
    const [blocked, review, unknown, current] = buildTradingOperatorFocusItems({ readiness: { workItems: [], controls: null, acceptanceGates: [
      gate("session", "Session active"), gate("risk-rules", "Risk rules healthy", "ReviewRequired"),
      gate("replay", "Replay verified", "Unknown"), gate("promotion", "Promotion evidence incomplete")
    ] } } as unknown as TradingWorkspaceResponse);
    expect([blocked, review, unknown, current].map((item) => item!.label))
      .toEqual(["Paper session blocked", "Risk rule check needs review", "Replay check not done", "Promotion evidence incomplete"]);
    expect(blocked!.id).toBe("trading-gate:session");
  });
});
