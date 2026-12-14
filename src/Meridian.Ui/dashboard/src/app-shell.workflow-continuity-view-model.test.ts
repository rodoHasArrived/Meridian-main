// @vitest-environment node
import { describe, expect, it } from "vitest";
import { buildWorkflowContinuityViewModel } from "@/app-shell.workflow-continuity-view-model";
import type { AppShellWorkspacePayload } from "@/app-shell.view-model";
import { workspaceForPath } from "@/lib/workspace";

function buildViewModel(pathname: string, hash = "") {
  return buildWorkflowContinuityViewModel(
    pathname,
    "",
    hash,
    workspaceForPath(pathname)
  );
}

describe("workflow continuity view model route modes", () => {
  it.each([
    ["/accounting", "Accounting", "reconcile"],
    ["/reporting", "Reporting", "report"],
    ["/data", "Data", "import"],
    ["/settings", "Settings", null]
  ])(
    "builds a neutral task choice for the unmatched root %s",
    (pathname, workspaceLabel, activePrimaryStepId) => {
      const viewModel = buildViewModel(pathname);

      expect(viewModel).toMatchObject({
        mode: "choose-task",
        title: "Choose a task",
        contextValue: `${workspaceLabel} / Choose a task`,
        routeLabel: pathname,
        stepsLabel: `${workspaceLabel} task workflow steps`,
        nextActionLabel: "Choose a task",
        nextActionAriaLabel: `Choose a task in ${workspaceLabel}`,
        nextActionHref: pathname,
        steps: []
      });
      expect(viewModel.summary).toContain(`No continuity step is selected for ${workspaceLabel}.`);
      expect(viewModel.primaryOperatorFlowSteps.filter((step) => step.active).map((step) => step.id))
        .toEqual(activePrimaryStepId ? [activePrimaryStepId] : []);
    }
  );

  it("builds a hidden recovery model for an unknown route", () => {
    const viewModel = buildViewModel("/unknown");

    expect(viewModel).toMatchObject({
      mode: "hidden",
      title: "Choose a task",
      routeLabel: "/unknown",
      nextActionLabel: "Open Daily Control Tower",
      nextActionAriaLabel: "Open Daily Control Tower to choose a task",
      nextActionHref: "/",
      steps: []
    });
    expect(viewModel.primaryOperatorFlowSteps.some((step) => step.active)).toBe(false);
  });

  it("keeps the provider setup hash as the current route-specific step", () => {
    const viewModel = buildViewModel("/settings", "#alpaca-provider-setup");

    expect(viewModel).toMatchObject({
      mode: "matched",
      title: "Market Data To Paper",
      contextValue: "Settings / Provider setup",
      nextActionLabel: "Stay on Provider setup",
      nextActionHref: "/settings#alpaca-provider-setup"
    });
    expect(viewModel.steps.find((step) => step.id === "provider-setup")).toMatchObject({
      active: true,
      ariaLabel: "Provider setup, current workflow step, Waiting"
    });
  });

  it("keeps the Reporting report-pack route matched", () => {
    const viewModel = buildViewModel("/reporting/report-packs");

    expect(viewModel).toMatchObject({
      mode: "matched",
      title: "Daily Control Tower",
      contextValue: "Reporting / Reports",
      nextActionLabel: "Next: Evidence"
    });
    expect(viewModel.steps.find((step) => step.id === "reports")).toMatchObject({
      active: true,
      href: "/reporting/report-packs"
    });
  });
});

describe("decision evidence attribution", () => {
  function forPayload(payload: Partial<AppShellWorkspacePayload>) {
    return buildWorkflowContinuityViewModel("/", "", "", workspaceForPath("/"), {
      loading: false, error: null, workflowError: null, workspaceErrors: {},
      payload: {
        session: null, strategy: null, trading: null, data: null, accounting: null, reporting: null,
        workflowSummary: null, overview: null, portfolio: null, ...payload
      }
    });
  }

  const issue = {
    category: "Cash", runId: "run-a", breakId: "break-a", status: "Open", reason: "Investigate cash.", signoffStatus: "Pending",
    lastUpdatedAt: "2026-05-01T10:15:00Z"
  };
  const accounting = {
    breakQueue: [issue],
    reconciliationQueue: [{
      strategyName: "Hedge", status: "Completed", reconciliationStatus: "Open",
      runId: "review-b", openBreakCount: 1, breakCount: 2, lastUpdated: "2026-05-02T11:50:00Z"
    }]
  } as unknown as AppShellWorkspacePayload["accounting"];
  const overview = {
    recentEvents: Array.from({ length: 5 }, (_, index) => ({
      id: `fill-${index}`, type: "info", message: "Paper fill received", source: "Trading",
      timestamp: `2026-05-03T12:0${index}:00Z`
    }))
  } as unknown as AppShellWorkspacePayload["overview"];

  it("retains exact break, reconciliation and backfill proof outside the four most recent events", () => {
    const shell = forPayload({
      accounting, overview,
      data: {
        backfills: [{ jobId: "job:1", status: "Review", scope: "MSFT", provider: "Demo", updatedAt: "2026-05-01T08:05:00Z" }]
      } as unknown as AppShellWorkspacePayload["data"]
    });
    expect(shell.evidenceTimelineItems).toHaveLength(4);
    expect(shell.evidenceTimelineItems.every((item) => item.workspaceLabel === "Trading")).toBe(true);
    expect(shell.decisionBrief.evidenceLabel).toBe("Linked evidence: Accounting 2026-05-01 10:15 UTC");
    expect(shell.operatorFocusCommandItems[0].signoffStatus).toBe("Pending");
    expect(shell.operatorFocusCommandItems.map((item) => [item.id, item.proof?.id])).toEqual([
      ["break:run-a:break-a", "break:run-a:break-a"],
      ["reconciliation-run:review-b", "reconciliation-run:review-b"],
      ["backfill:job:1", "data-backfill:job:1"]
    ]);
  });

  it.each([issue.lastUpdatedAt, ""])("withholds proof for duplicate keys, including a missing timestamp (%s)", (lastUpdatedAt) => {
    const shell = forPayload({
      accounting: {
        ...accounting,
        breakQueue: [{ ...issue, lastUpdatedAt }, { ...issue, reason: "Unrelated record", lastUpdatedAt: "2026-05-02T12:00:00Z" }]
      } as unknown as AppShellWorkspacePayload["accounting"]
    });
    expect(shell.evidenceTimelineItems[0].detail).toBe("Unrelated record");
    expect(shell.decisionBrief.reason).toBe("Investigate cash.");
    expect(shell.decisionBrief.evidenceLabel).toBe("No evidence linked to this item");
    expect(shell.operatorFocusCommandItems[0].proof).toBeNull();
    expect(shell.operatorFocusCommandItems[0].signoffStatus).toBeNull();
  });

  it("treats a symbol inferred from fills as a suggestion without attributing unrelated evidence", () => {
    const shell = forPayload({
      overview,
      trading: { fills: [{ symbol: "MSFT", side: "Buy" }] } as unknown as AppShellWorkspacePayload["trading"]
    });
    expect(shell.subjectSymbol).toBeNull();
    expect(shell.operatingScope.hasScope).toBe(false);
    expect(shell.decisionBrief.summary).toContain("Suggested symbol MSFT");
    expect(shell.decisionBrief.evidenceLabel).toBe("No evidence linked to this context");
  });

  it("shows a global event when reviewing that event is the whole decision", () => {
    const shell = forPayload({ overview });
    expect(shell.decisionBrief.title).toBe("Review latest evidence");
    expect(shell.decisionBrief.evidenceLabel).toBe("Latest evidence: Trading 2026-05-03 12:04 UTC");
  });
});
