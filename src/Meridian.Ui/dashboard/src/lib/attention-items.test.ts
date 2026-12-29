// @vitest-environment node
import { accountingPayload } from "@/scenarios/accounting-payload";
import { buildAccountingOperatorFocusItems } from "@/screens/accounting-screen.operator-focus";
import { describe, expect, it } from "vitest";
import type { AppShellOperatorFocusItem } from "@/app-shell.workflow-continuity-types";
import {
  ATTENTION_COUNT_RULE, attentionItemFromInbox, buildAttentionItems, countAttention, needsAttention
} from "@/lib/attention-items";
import type { OperatorTriageItem } from "@/lib/operator-inbox-triage";

const NOW = Date.parse("2026-05-14T12:00:00Z");

const signal = (id: string, tone: AppShellOperatorFocusItem["tone"], route = "/accounting/reconciliation"): AppShellOperatorFocusItem => ({
  id, label: id, detail: `${id} detail`, route, workspaceLabel: "Accounting", actionLabel: "Open", tone, ariaLabel: id
});

const inbox = (workItemId: string, overrides: Partial<OperatorTriageItem> = {}): OperatorTriageItem => ({
  workItemId, label: workItemId, detail: `${workItemId} detail`, workspace: "Data", targetRoute: "/data/providers", kind: null,
  tone: "Warning", createdAt: "2026-05-14T09:00:00Z", ownerId: null, dueAt: null, version: 1, sourceVersion: 1,
  acknowledgedAt: null, snoozedUntil: null,
  capabilities: { canAssign: true, canAcknowledge: true, canSnooze: true, canUnsnooze: true, disabledReason: null },
  activity: [],
  ...overrides
});

describe("attention items", () => {
  it("states the count rule and applies it: blocked and action items, excluding snoozed and unstarted setup", () => {
    expect(ATTENTION_COUNT_RULE).toBe("blocked + action, excluding snoozed and setup not started");
    expect(needsAttention({ severity: "blocked", snoozed: false, group: "setup" })).toBe(false);
    expect(needsAttention({ severity: "blocked", snoozed: false, group: "notWorking" })).toBe(true);
    expect(needsAttention({ severity: "action", snoozed: false, group: "notWorking" })).toBe(true);
    expect(needsAttention({ severity: "action", snoozed: true, group: "notWorking" })).toBe(false);
    expect(needsAttention({ severity: "info", snoozed: false, group: "notWorking" })).toBe(false);
    expect(needsAttention({ severity: "clear", snoozed: false, group: "notWorking" })).toBe(false);
  });

  it("gives every item a source, severity, owner and due date from either source", () => {
    const items = buildAttentionItems(
      [signal("break", "blocked")],
      [inbox("stale-feed", { ownerId: "operator-1", dueAt: "2026-05-15T00:00:00Z" })],
      NOW
    );
    expect(items.map(({ key, source, severity, owner, dueAt, workspaceKey }) => ({ key, source, severity, owner, dueAt, workspaceKey }))).toEqual([
      { key: "workspace:break", source: "workspace", severity: "blocked", owner: null, dueAt: null, workspaceKey: "accounting" },
      { key: "inbox:stale-feed", source: "inbox", severity: "action", owner: "operator-1", dueAt: "2026-05-15T00:00:00Z", workspaceKey: "data" }
    ]);
  });

  it("treats a running snooze as snoozed, and never snoozes a blocked inbox item", () => {
    const later = "2026-05-14T18:00:00Z";
    expect(attentionItemFromInbox(inbox("a", { snoozedUntil: later }), NOW).snoozed).toBe(true);
    expect(attentionItemFromInbox(inbox("b", { snoozedUntil: "2026-05-14T10:00:00Z" }), NOW).snoozed).toBe(false);
    expect(attentionItemFromInbox(inbox("c", { tone: "Critical", snoozedUntil: later }), NOW).snoozed).toBe(false);
  });

  it("counts one total whose per-source and per-workspace views add up to it", () => {
    const counts = countAttention(buildAttentionItems(
      [signal("break", "blocked"), signal("review", "review"), signal("loading", "pending"), signal("done", "ready"),
        signal("provider", "review", "/data/providers")],
      [inbox("stale-feed"), inbox("snoozed", { snoozedUntil: "2026-05-14T18:00:00Z" }), inbox("note", { tone: "Info" }),
        inbox("cash", { tone: "Critical", workspace: "Accounting", targetRoute: "/accounting/reconciliation" })],
      NOW
    ));

    expect(counts.total).toBe(5);
    expect(counts.bySource).toEqual({ workspace: 3, inbox: 2 });
    expect(counts.byWorkspace).toEqual({ accounting: 3, data: 2 });
    expect(counts.bySource.workspace + counts.bySource.inbox).toBe(counts.total);
    expect(Object.values(counts.byWorkspace).reduce((sum, count) => sum + count, 0)).toBe(counts.total);
    expect(counts.severityByWorkspace).toEqual({ accounting: "blocked", data: "action" });
  });

  it("is the workspace signals alone while the shared inbox is loading or unavailable", () => {
    expect(countAttention(buildAttentionItems([signal("break", "blocked")], null)).total).toBe(1);
  });
});

describe("pending payments", () => {
  const id = "payment-approval-9c2e4b7a1d3f4a588b6c0e5f7a9d1c24";
  const payment = (workItemId: string, overrides: Partial<OperatorTriageItem> = {}) => attentionItemFromInbox(inbox(workItemId, {
    kind: "PaymentApproval", workspace: "Accounting", targetRoute: "/accounting/approvals?entityId=9c2e4b7a-1d3f-4a58-8b6c-0e5f7a9d1c24", ...overrides
  }), NOW);

  it("wait for approval, link to their entity, and state their amount", () => {
    const item = payment(id, { amount: { value: 2500, valueExact: "2500", currency: "USD" } });
    expect(item).toMatchObject({ group: "approval", severity: "action", workspaceKey: "accounting", breakFacts: null,
      route: "/accounting/approvals?entityId=9c2e4b7a-1d3f-4a58-8b6c-0e5f7a9d1c24", paymentAmount: { value: "2500", currency: "USD" } });
    expect(needsAttention(item)).toBe(true);
  });

  it("without a currency have an unknown amount, never zero", () => {
    expect(payment(id, { amount: null }).paymentAmount).toBeNull();
  });

  it("started by the viewer, or not listed, are information and are not counted", () => {
    expect(needsAttention(payment(id, { tone: "Info" }))).toBe(false);
    const unlisted = payment("payment-approval-unattributed", { tone: "Info" });
    expect(needsAttention(unlisted)).toBe(false);
    expect(unlisted.paymentAmount).toBeUndefined();
  });

  it("that could not be read are not working, and are counted", () => {
    const failed = payment("payment-approval-unavailable");
    expect(failed.group).toBe("notWorking");
    expect(needsAttention(failed)).toBe(true);
    expect(failed.paymentAmount).toBeUndefined();
  });
});

describe("one work item in both sources", () => {
  it("is listed and counted once, as the inbox item that carries its owner and snooze", () => {
    const items = buildAttentionItems(
      [signal("work-item:brokerage-sync", "review"), signal("break", "blocked")],
      [inbox("brokerage-sync", { ownerId: "operator-1" })],
      NOW
    );
    expect(items.map((item) => item.key)).toEqual(["workspace:break", "inbox:brokerage-sync"]);
    expect(countAttention(items).total).toBe(2);
  });

  it("keeps the workspace signal while the inbox is not loaded", () => {
    expect(buildAttentionItems([signal("work-item:brokerage-sync", "review")], null).map((item) => item.key))
      .toEqual(["workspace:work-item:brokerage-sync"]);
  });
});

describe("reconciliation attention identity", () => {
  const cash = { ...accountingPayload.breakQueue[0], fundAccountId: "fund-a" };
  const fees = { ...cash, breakId: "run-42:fees" };
  const run = { ...accountingPayload.reconciliationQueue[0], openBreakCount: 2 };
  const workspace = (openBreakCount: number) => buildAccountingOperatorFocusItems({
    accounting: { ...accountingPayload, breakQueue: [cash, fees], reconciliationQueue: [{ ...run, openBreakCount }],
      cashFlow: { ...accountingPayload.cashFlow!, tone: "success" } }, workflowSummary: null
  });
  const cashInbox = inbox("cash", { kind: "ReconciliationBreak", runId: cash.runId, breakId: cash.breakId,
    fundAccountId: cash.fundAccountId, workspace: "Accounting", targetRoute: "/accounting/reconciliation" });

  it("retains sibling cases and incomplete run summaries, merging only the matching case", () => {
    expect(workspace(3)).toHaveLength(3);
    const items = buildAttentionItems(workspace(2), [{ ...cashInbox, tone: "Critical" }], NOW);
    expect(items).toHaveLength(2);
    expect(items[0].route).toContain("reconciliationBreak=run-42%3Afees");
    expect(items[1]).toMatchObject({ id: "cash", source: "inbox", severity: "blocked" });
    expect(items[1].route).toContain("fundAccountId=fund-a");
    expect(countAttention(items).severityByWorkspace.accounting).toBe("blocked");
    expect(countAttention(buildAttentionItems(workspace(2), [{ ...cashInbox, snoozedUntil: "2026-05-15T00:00:00Z" }], NOW)).total).toBe(1);
  });

  it("never merges across accounts, runs, or an unidentifiable break", () => {
    for (const mismatch of [{ fundAccountId: "fund-b" }, { runId: "run-43" }, { breakId: null }]) {
      expect(buildAttentionItems(workspace(2), [{ ...cashInbox, ...mismatch }], NOW)).toHaveLength(3);
    }
  });
});
