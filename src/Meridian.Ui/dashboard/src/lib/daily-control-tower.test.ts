// @vitest-environment node
import { accountingPayload } from "@/scenarios/accounting-payload";
import { describe, expect, it } from "vitest";
import { buildAppShellViewState, type AppShellWorkspacePayload } from "@/app-shell.view-model";
import {
  buildDailyControlTowerModel,
  buildTodayQueueRows,
  describeTodayQueueRank,
  buildWorkspaceAttentionCounts,
  dailyControlTowerProofPassportLabels,
  selectDailyControlTowerQueueItems,
  type DailyControlTowerFocusRow,
  describeFocus
} from "@/lib/daily-control-tower";
import type { OperatorTriageItem } from "@/lib/operator-inbox-triage";
import { normalizeWorkspacePath } from "@/lib/workspace";
import type { DataWorkspaceResponse, TradingWorkspaceResponse } from "@/types";

const payload: AppShellWorkspacePayload = {
  session: {
    displayName: "Ops Desk",
    role: "Operator",
    environment: "paper",
    activeWorkspace: "trading",
    commandCount: 7
  },
  overview: null,
  strategy: null,
  trading: {
    readiness: {
      asOf: "2026-05-14T21:30:00Z",
      overallStatus: "Blocked",
      readyForPaperOperation: false,
      acceptanceGates: [],
      activeSession: null,
      sessions: [],
      replay: null,
      controls: {
        circuitBreakerOpen: false
      },
      promotion: null,
      trustGate: null,
      brokerageSync: null,
      workItems: [
        {
          workItemId: "brokerage-sync",
          kind: "BrokerageSync",
          label: "Brokerage sync failed",
          detail: "Account sync failed after the last provider heartbeat.",
          tone: "Critical",
          createdAt: "2026-05-14T20:00:00Z",
          runId: null,
          fundAccountId: "fund-1",
          auditReference: "audit-1",
          workspace: "portfolio",
          targetRoute: "/portfolio/brokerage-sync",
          targetPageTag: "BrokerageSync"
        },
        {
          workItemId: "report-pack",
          signoffStatus: "Awaiting second sign-off",
          kind: "ReportPackApproval",
          label: "Report pack approval waiting",
          detail: "Monthly board pack still needs an operator sign-off.",
          tone: "Warning",
          createdAt: "2026-05-14T21:00:00Z",
          runId: "run-1",
          fundAccountId: null,
          auditReference: "audit-2",
          workspace: "reporting",
          targetRoute: "/reporting/report-packs",
          targetPageTag: "ReportPackApproval"
        }
      ],
      warnings: []
    }
  } as unknown as TradingWorkspaceResponse,
  portfolio: null,
  data: {
    providers: [
      {
        provider: "Alpaca",
        status: "Warning",
        capability: "paper",
        latency: "120ms",
        note: "Paper endpoint returned intermittent quote gaps.",
        recommendedAction: "Review paper provider posture."
      }
    ],
    backfills: [],
    exports: []
  } as unknown as DataWorkspaceResponse,
  accounting: null,
  reporting: null,
  workflowSummary: null
};

describe("daily control tower model", () => {
  it("leads with the worst queued decision while listing the queue finance-first", () => {
    const shell = buildAppShellViewState({
      pathname: "/",
      loading: false,
      error: null,
      workspaceErrors: {},
      payload
    });

    const model = buildDailyControlTowerModel(shell.workflowContinuity, shell.trustStrip);

    expect(shell.workflowContinuity.title).toBe("Daily Control Tower");
    // The blocked Portfolio item leads even though the finance-first list puts a Reporting
    // review item on top: the headline must name the same decision as the masthead pill.
    expect(model.decision.title).toBe("Brokerage sync failed");
    expect(model.statusLabel).toBe("Blocked");
    expect(model.leadingRow?.item.label).toBe("Brokerage sync failed");
    expect(model.ownerLabel).toBe(model.leadingRow?.item.workspaceLabel);
    expect(model.nextActionHref).toBe(model.leadingRow?.item.route);
    // Phase 1 (B7): the model carries only what Today renders.
    expect(model).not.toHaveProperty("driverItems");
    expect(model).not.toHaveProperty("linkedContextItems");
    expect(model).not.toHaveProperty("evidenceTimelineItems");
    expect(model.queueRows.map((row) => row.item.label)).toEqual([
      "Report pack approval waiting",
      "Alpaca provider warning",
      "Brokerage sync failed"
    ]);
  });

  it("builds the required evidence summary facts from linked evidence", () => {
    const shell = buildAppShellViewState({
      pathname: "/",
      loading: false,
      error: null,
      workspaceErrors: {},
      payload
    });

    const model = buildDailyControlTowerModel(shell.workflowContinuity, shell.trustStrip);
    const row = model.queueRows[0];

    expect(row?.proof?.label).toBe("Report pack approval waiting");
    // The hero names the event correlated with the leading row, so it agrees with that row's
    // Freshness fact rather than quoting whichever event is newest in the workstation.
    const leadingFreshness = model.leadingRow?.proofPassportItems.find((item) => item.label === "Freshness")?.value;
    expect(model.leadingRow?.proof?.label).toBe("Brokerage sync failed");
    expect(model.evidenceLabel).toBe(`Linked evidence: ${model.leadingRow?.proof?.workspaceLabel} ${leadingFreshness}`);
    expect(row?.proofPassportItems.map((item) => item.label)).toEqual(dailyControlTowerProofPassportLabels());
    expect(row?.proofPassportItems.find((item) => item.label === "Source")?.value).toBe("Reporting");
    expect(row?.proofPassportItems.find((item) => item.label === "Freshness")?.value).toBe("2026-05-14 21:00 UTC");
    expect(row?.proofPassportItems.find((item) => item.label === "Approvals")?.value).toBe("Awaiting second sign-off");
    expect(row?.proofPassportItems.find((item) => item.label === "Report Usage")?.value).toBe("Reporting package or evidence");
    expect(row?.proofPassportItems.find((item) => item.label === "Audit Trail")?.value).toBe("2026-05-14T21:00:00.000Z");
  });

  it("withholds proof and aggregate workspace posture when an issue has no timestamp", () => {
    const trading = payload.trading!;
    const readiness = trading.readiness!;
    const shell = buildAppShellViewState({
      pathname: "/",
      search: "?symbol=MSFT",
      loading: false,
      error: null,
      workspaceErrors: {},
      payload: {
        ...payload,
        trading: {
          ...trading,
          readiness: {
            ...readiness,
            workItems: readiness.workItems.map((item) => item.workItemId === "brokerage-sync"
              ? { ...item, createdAt: "" } : item)
          }
        }
      }
    });
    const viewModel = shell.workflowContinuity;
    const model = buildDailyControlTowerModel(viewModel, shell.trustStrip);
    const row = model.leadingRow;

    expect(row?.item.id).toBe("work-item:brokerage-sync");
    expect(row?.proof).toBeNull();
    expect(viewModel.evidenceTimelineItems.length).toBeGreaterThan(0);
    expect(model.evidenceLabel).toBe("No evidence linked to this item");
    expect(model.decision.evidenceLabel).toBe(model.evidenceLabel);
    expect(row?.proofPassportItems.find((item) => item.label === "Freshness")?.value)
      .toBe("No timestamped evidence");
    expect(row?.proofPassportItems.find((item) => item.label === "Evidence Packet")?.value)
      .toBe("No evidence packet linked");
    expect(row?.proofPassportItems.find((item) => item.label === "Reconciliation")?.value)
      .toBe("No reconciliation linked");
    expect(row?.proofPassportItems.find((item) => item.label === "Approvals")?.value)
      .toBe("Approval evidence unavailable");
    expect(buildTodayQueueRows(model.queueRows, []).find((item) => item.id === row?.item.id)?.observedAt).toBeNull();
  });

  it("derives sidebar attention counts from the exact queue the Control Tower lists", () => {
    const shell = buildAppShellViewState({
      pathname: "/",
      loading: false,
      error: null,
      workspaceErrors: {},
      payload
    });

    const model = buildDailyControlTowerModel(shell.workflowContinuity, shell.trustStrip);
    const attention = buildWorkspaceAttentionCounts(shell.workflowContinuity);

    expect(model.queueRows.length).toBeGreaterThan(0);
    expect(attention.total).toBe(model.queueRows.length);
    const expected: Record<string, number> = {};
    for (const row of model.queueRows) {
      const key = normalizeWorkspacePath(row.item.route.split(/[?#]/, 1)[0]);
      expected[key] = (expected[key] ?? 0) + 1;
    }
    expect(attention.byWorkspace).toEqual(expected);
    expect(selectDailyControlTowerQueueItems(shell.workflowContinuity).map((item) => item.id))
      .toEqual(model.queueRows.map((row) => row.item.id));
  });

  it("falls back to the item's workspace label when its route has no workspace root", () => {
    const shell = buildAppShellViewState({ pathname: "/", loading: false, error: null, workspaceErrors: {}, payload });
    const item = { ...shell.workflowContinuity.operatorFocusCommandItems[0]!, route: "/?focus=1", workspaceLabel: "Accounting" };
    const attention = buildWorkspaceAttentionCounts({
      ...shell.workflowContinuity,
      operatorFocusCommandItems: [item],
      operatorFocusItems: []
    });

    expect(attention).toMatchObject({ total: 1, byWorkspace: { accounting: 1 } });
  });
});

it("keeps the case's own timestamp when the shell timeline shows only newer events", () => {
  const shell = buildAppShellViewState({ pathname: "/today", loading: false, error: null, workspaceErrors: {},
    payload: { ...payload, accounting: accountingPayload } });
  const model = buildDailyControlTowerModel({ ...shell.workflowContinuity, evidenceTimelineItems: [] }, shell.trustStrip);
  const row = model.queueRows.find((item) => item.item.reconciliationBreak);
  expect(row?.proof).toMatchObject({ id: row?.item.id, timestampLabel: "2026-01-01 00:00 UTC", tone: "review" });
  expect(row?.proofPassportSummary).toContain("Latest evidence: 2026-01-01 00:00 UTC");
});

describe("buildTodayQueueRows", () => {
  const focus = (id: string, tone: DailyControlTowerFocusRow["item"]["tone"], timestampIso: string | null): DailyControlTowerFocusRow => ({
    item: { id, label: id, detail: `${id} detail`, route: "/accounting", workspaceLabel: "Accounting", actionLabel: "Open", tone, ariaLabel: id },
    statusLabel: tone,
    outputLabel: "Accounting record or close evidence",
    badgeVariant: "outline",
    proof: timestampIso ? { id, label: id, detail: "", route: "/accounting", workspaceLabel: "Accounting", timestampLabel: "", timestampIso, tone, ariaLabel: id } : null,
    proofPassportItems: [],
    proofPassportSummary: ""
  });
  const inbox = (workItemId: string, tone: OperatorTriageItem["tone"], createdAt: string): OperatorTriageItem => ({
    workItemId, label: workItemId, detail: "", workspace: null, targetRoute: null, tone, createdAt, ownerId: null, dueAt: null,
    version: 1, sourceVersion: null, acknowledgedAt: null, snoozedUntil: null,
    capabilities: { canAssign: true, canAcknowledge: true, canSnooze: true, canUnsnooze: false, disabledReason: null }, activity: []
  });

  it("orders by severity, then oldest first, then source rank with workspace signals first", () => {
    const rows = buildTodayQueueRows(
      [focus("ws-review-undated", "review", null), focus("ws-blocked", "blocked", "2026-05-14T20:00:00Z"), focus("ws-review-old", "review", "2026-05-14T10:00:00Z")],
      [inbox("in-warning", "Warning", "2026-05-14T12:00:00Z"), inbox("in-critical", "Critical", "2026-05-14T21:00:00Z"), inbox("in-info", "Info", "2026-05-14T09:00:00Z"), inbox("in-tie", "Warning", "2026-05-14T10:00:00Z")]
    );
    expect(rows.map((row) => row.key)).toEqual([
      "workspace:ws-blocked",
      "inbox:in-critical",
      "workspace:ws-review-old",
      "inbox:in-tie",
      "inbox:in-warning",
      "workspace:ws-review-undated",
      "inbox:in-info"
    ]);
    expect(rows.find((row) => row.id === "in-info")).toMatchObject({ source: "inbox", sourceLabel: "Shared inbox", workspaceLabel: "Unspecified" });
    expect(rows.find((row) => row.id === "ws-blocked")).toMatchObject({ source: "workspace", sourceLabel: "Workspace signal", observedAt: "2026-05-14T20:00:00Z" });
  });

  it("says why each row is ranked where it is, by the same keys the queue sorts on", () => {
    const rows = buildTodayQueueRows(
      [focus("ws-review-undated", "review", null), focus("ws-blocked", "blocked", "2026-05-14T20:00:00Z"), focus("ws-review-old", "review", "2026-05-14T10:00:00Z")],
      [inbox("in-warning", "Warning", "2026-05-14T12:00:00Z"), inbox("in-critical", "Critical", "2026-05-14T21:00:00Z"), inbox("in-tie", "Warning", "2026-05-14T10:00:00Z")]
    );
    expect(describeTodayQueueRank(rows, "workspace:ws-blocked")).toBe("Ranked 1 of 6 in Decide. Sorted by severity (blocked), then oldest first: the oldest of 2 blocked items.");
    expect(describeTodayQueueRank(rows, "inbox:in-critical")).toBe("Ranked 2 of 6 in Decide. Sorted by severity (blocked), then oldest first: 2nd oldest of 2 blocked items.");
    expect(describeTodayQueueRank(rows, "workspace:ws-review-undated")).toBe("Ranked 6 of 6 in Decide. Sorted by severity (needs action), then oldest first: no observed time, so it follows timed items in its source's order.");
    expect(describeTodayQueueRank(rows, "inbox:missing")).toBeNull();
  });

  it("ranks overdue items first, then severity and age within each group (frozen clock)", () => {
    const now = Date.parse("2026-05-20T12:00:00Z");
    const overdueInfo = { ...inbox("in-info-late", "Info", "2026-05-14T09:00:00Z"), dueAt: "2026-05-17" };
    const dueLater = { ...inbox("in-critical-later", "Critical", "2026-05-14T08:00:00Z"), dueAt: "2026-05-28" };
    const rows = buildTodayQueueRows([focus("ws-blocked", "blocked", "2026-05-14T20:00:00Z")], [overdueInfo, dueLater], undefined, now);
    expect(rows.map((row) => row.key)).toEqual(["inbox:in-info-late", "inbox:in-critical-later", "workspace:ws-blocked"]);
    expect(describeTodayQueueRank(rows, "inbox:in-info-late", now)).toBe("Ranked 1 of 3 in Decide. Overdue 3 days; overdue items rank first, then by severity (informational), then oldest first: the only informational item.");
    expect(describeTodayQueueRank(rows, "workspace:ws-blocked", now)).toBe("Ranked 3 of 3 in Decide. After the overdue items, sorted by severity (blocked), then oldest first: 2nd oldest of 2 blocked items.");
  });

  it("writes the selected item's summary as a sentence, not comma-joined labels", () => {
    expect(describeFocus("Cash variance needs review", "blocked", "Accounting record or close evidence", null)).toBe(
      "Cash variance needs review. It is blocked and affects the accounting record or close evidence. No timestamped evidence is linked yet."
    );
    expect(describeFocus("NAV pack", "ready", "Reporting package or evidence", "Jun 1, 2026, 12:00 UTC")).toBe(
      "NAV pack. It is ready and affects the reporting package or evidence. Latest evidence: Jun 1, 2026, 12:00 UTC."
    );
  });
});
