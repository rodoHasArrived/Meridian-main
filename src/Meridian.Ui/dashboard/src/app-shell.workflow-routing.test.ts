// @vitest-environment node
import { attentionGroupForWorkItem } from "@/lib/attention-groups";
import { describe, expect, it } from "vitest";
import { actionLabelForOperatorWorkItem, routeForOperatorWorkItem } from "@/app-shell.workflow-routing";
import { appendOperatingScopeToRoute, buildOperatingScopeFromSearch, carryOperatingScopeIntoSearch } from "@/app-shell.operating-scope";
import type { OperatorWorkItem } from "@/types";

function workItem(overrides: Partial<OperatorWorkItem> = {}): OperatorWorkItem {
  return {
    workItemId: "work-1", kind: "ReconciliationBreak", label: "Review cash variance", detail: "Review retained evidence.",
    tone: "Warning", createdAt: "2026-11-23T12:00:00Z", runId: null, fundAccountId: null, auditReference: null,
    ...overrides
  };
}

describe("operator attention routes", () => {
  it("lists a failed restore check under Not working and opens diagnostics", () => {
    const item = workItem({ kind: "BackupRecovery", workItemId: "restore-check:failed", targetRoute: "/settings/diagnostics", fundAccountId: null });
    expect(attentionGroupForWorkItem(item.workItemId, item.kind)).toBe("notWorking");
    expect(routeForOperatorWorkItem(item)).toBe("/settings/diagnostics");
    expect(actionLabelForOperatorWorkItem(item)).toBe("Open diagnostics");
  });

  it("sends a parked order to the approvals panel and never decides it from the row", () => {
    const item = workItem({ kind: "RiskEscalationApproval", targetRoute: "/trading/risk", fundAccountId: null });
    expect(routeForOperatorWorkItem(item)).toBe("/trading/risk#risk-approvals");
    expect(actionLabelForOperatorWorkItem(item)).toBe("Open Trading approvals");
  });

  it("opens a pending payment on the approvals page with its own entity, whatever scope is remembered", () => {
    const entityId = "9c2e4b7a-1d3f-4a58-8b6c-0e5f7a9d1c24";
    const item = workItem({ workItemId: "payment-approval-1", kind: "PaymentApproval", workspace: "Accounting",
      targetRoute: `/accounting/approvals?entityId=${entityId}`, targetPageTag: "AccountingShell" });
    const route = routeForOperatorWorkItem(item);
    expect(route).toBe(`/accounting/approvals?entityId=${entityId}`);
    expect(actionLabelForOperatorWorkItem(item)).toBe("Review payment");

    const target = new URL(route, "http://workstation.test");
    const carried = carryOperatingScopeIntoSearch(target.pathname, target.search, { entityId: "entity-a", fundId: "fund-a" });
    expect(new URLSearchParams(carried).get("entityId")).toBe(entityId);

    const unlisted = workItem({ kind: "PaymentApproval", targetRoute: "/accounting/approvals" });
    expect(routeForOperatorWorkItem(unlisted)).toBe("/accounting/approvals");
    expect(actionLabelForOperatorWorkItem(unlisted)).toBe("Open payment approvals");
    expect(routeForOperatorWorkItem(workItem({ kind: "PaymentApproval" }))).toBe("/accounting/approvals");
  });

  it("retains record context and uses the source account instead of conflicting target or remembered scope", () => {
    const route = routeForOperatorWorkItem(workItem({
      fundAccountId: "account-b",
      targetRoute: "/accounting/reconciliation?fundAccountId=account-a&runId=run-b&breakId=break-b&periodId=2026-11#case-evidence"
    }));
    const target = new URL(route, "http://workstation.test");
    expect(target.pathname).toBe("/accounting/reconciliation");
    expect(target.searchParams.get("fundAccountId")).toBe("account-b");
    expect(target.searchParams.get("recordScope")).toBe("1");
    expect(target.searchParams.get("runId")).toBe("run-b");
    expect(target.searchParams.get("breakId")).toBe("break-b");
    expect(target.searchParams.get("periodId")).toBe("2026-11");
    expect(target.hash).toBe("#case-evidence");

    const remembered = { entityId: "entity-a", fundId: "fund-a", fundAccountId: "account-a", runId: "run-a" };
    expect(appendOperatingScopeToRoute(route, buildOperatingScopeFromSearch("", remembered))).toBe(route);
    expect(carryOperatingScopeIntoSearch(target.pathname, target.search, remembered)).toBe(target.search);
  });

  it("opens the run review dialog for a missing source", () => {
    const route = routeForOperatorWorkItem(workItem({
      kind: "RunEvidenceGap", runId: "paper-1", targetRoute: "/api/workstation/runs/paper-1/fills"
    }));
    expect(route).toBe("/strategy/promotions?runId=paper-1");
  });

  it("opens a changed discovery screen in the Strategy Builder's saved screens, not its API route", () => {
    const route = routeForOperatorWorkItem(workItem({
      kind: "DiscoveryMembershipChange", auditReference: "0123456789abcdef",
      targetRoute: "/api/workstation/strategy/builder/discovery/saved-screens"
    }));
    expect(route).toBe("/strategy/builder#discovery-saved-screens");
    expect(actionLabelForOperatorWorkItem(workItem({ kind: "DiscoveryMembershipChange" }))).toBe("Review discovery screen");
  });

  it("opens a changed bond study in Security Master's saved studies", () => {
    const item = workItem({ kind: "DiscoveryMembershipChange", workspace: "Accounting", targetRoute: "/api/reference-data/bonds/opportunities/studies" });
    expect(routeForOperatorWorkItem(item)).toBe("/accounting/security-master#saved-bond-studies");
    expect(actionLabelForOperatorWorkItem(item)).toBe("Review bond study");
  });

  it("opens an undecided exercise notice on its security's cash-flow scenarios", () => {
    const securityId = "a5216409-4871-4df4-90e2-5188d155c329";
    const notice = workItem({ workItemId: "exercise-notice-1", kind: "SecurityMasterCoverage", auditReference: "notice-1", workspace: "Accounting",
      targetRoute: `/portfolio/asset-detail?securityId=${securityId}&tab=cash-flow-scenarios`, targetPageTag: "SecurityMaster" });
    expect(routeForOperatorWorkItem(notice)).toBe(`/portfolio/asset-detail?securityId=${securityId}&tab=cash-flow-scenarios`);
    expect(actionLabelForOperatorWorkItem(notice)).toBe("Review exercise notice");
    expect(actionLabelForOperatorWorkItem(workItem({ kind: "SecurityMasterCoverage" }))).toBe("Open Security Master");
  });

  it("opens a run that needs a reviewer in its detail, and the queue itself when the item names no run", () => {
    const named = workItem({ kind: "StrategyRunReview", runId: "paper-1", targetRoute: "/api/workstation/runs/paper-1/reviews" });
    expect(routeForOperatorWorkItem(named)).toBe("/strategy/promotions?runId=paper-1");
    expect(actionLabelForOperatorWorkItem(named)).toBe("Open run review");

    const unnamed = workItem({ kind: "StrategyRunReview", runId: null, targetRoute: "/api/workstation/run-reviews/queue" });
    expect(routeForOperatorWorkItem(unnamed)).toBe("/strategy/promotions#run-review-queue");
    expect(actionLabelForOperatorWorkItem(unnamed)).toBe("Open review queue");
  });

  it("opens a failed restore check in diagnostics", () => {
    const item = workItem({ kind: "BackupRecovery", workspace: "Settings", targetRoute: "/settings/diagnostics", targetPageTag: "Diagnostics" });
    expect(routeForOperatorWorkItem(item)).toBe("/settings/diagnostics");
    expect(actionLabelForOperatorWorkItem(item)).toBe("Open diagnostics");
  });

  it("requires the brokerage gap target to match its retained account", () => {
    const account = "10000000-0000-0000-0000-000000000001";
    for (const targetRoute of ["/api/fund-accounts/10000000-0000-0000-0000-000000000002/brokerage-sync/status", "/api/workstation/runs/paper-1/fills"]) {
      const route = routeForOperatorWorkItem(workItem({ kind: "RunEvidenceGap", runId: "paper-1", fundAccountId: account, targetRoute }));
      expect(new URLSearchParams(route.split("?")[1]).has("brokerageEvidenceAccountId")).toBe(false);
    }
  });

  it.each([
    ["PaperReplay", "/trading#session-replay-panel"],
    ["PromotionReview", "/trading#promotion-gate-panel"],
    ["ExecutionControl", "/trading/risk"],
    ["BrokerExecutionReconciliation", "/trading#brokerage-recovery"]
  ] as const)("opens the actual %s task when no target is supplied", (kind, expected) => {
    expect(routeForOperatorWorkItem(workItem({ kind }))).toBe(expected);
  });

  it.each(["/trading", "/trading/", "/trading/readiness"])("repairs a generic or retired target %s without dropping record parameters", (target) => {
    const route = routeForOperatorWorkItem(workItem({
      kind: "PromotionReview", fundAccountId: "account-b", targetRoute: `${target}?runId=run-b&provider=Alpaca`
    }));
    const resolved = new URL(route, "http://workstation.test");
    expect(resolved.pathname).toBe("/trading");
    expect(resolved.hash).toBe("#promotion-gate-panel");
    expect(resolved.searchParams.get("runId")).toBe("run-b");
    expect(resolved.searchParams.get("provider")).toBe("Alpaca");
    expect(resolved.searchParams.get("fundAccountId")).toBe("account-b");
  });

  it("routes shared TradingShell metadata to the task's own view", () => {
    expect(routeForOperatorWorkItem(workItem({ kind: "ExecutionControl", targetPageTag: "TradingShell", workspace: "trading" })))
      .toBe("/trading/risk");
    expect(routeForOperatorWorkItem(workItem({ kind: "PaperReplay", targetPageTag: "TradingReadiness" })))
      .toBe("/trading#session-replay-panel");
  });

  it("preserves specific local targets and evidence anchors", () => {
    const targetRoute = "/trading/orders?orderId=order-b#order-evidence";
    expect(routeForOperatorWorkItem(workItem({ kind: "BrokerExecutionReconciliation", targetRoute }))).toBe(targetRoute);
    expect(routeForOperatorWorkItem(workItem({ kind: "PromotionReview", targetRoute: "/trading/readiness?runId=run-b#promotion-gate-panel" })))
      .toBe("/trading?runId=run-b#promotion-gate-panel");
    expect(routeForOperatorWorkItem(workItem({ kind: "PaperReplay", targetRoute: "/trading/readiness?runId=run-b#provider" })))
      .toBe("/trading?runId=run-b#session-replay-panel");
  });

  it("scopes provider setup links and URL-encodes source account values", () => {
    const route = routeForOperatorWorkItem(workItem({ kind: "BrokerageSync", fundAccountId: "account&view=other" }));
    const target = new URL(route, "http://workstation.test");
    expect(target.pathname).toBe("/settings");
    expect(target.hash).toBe("#alpaca-provider-setup");
    expect(target.searchParams.get("fundAccountId")).toBe("account&view=other");
    expect(target.searchParams.has("view")).toBe(false);
  });

  it("keeps absent source scope unset and rejects external or API destinations", () => {
    for (const targetRoute of ["https://outside.example/trading", "//outside.example/trading", "/api/workstation/inbox"]) {
      expect(routeForOperatorWorkItem(workItem({ targetRoute }))).toBe("/accounting/reconciliation");
    }
    expect(routeForOperatorWorkItem(workItem({ fundAccountId: "  " }))).toBe("/accounting/reconciliation");
  });
});
