// @vitest-environment node
import { describe, expect, it } from "vitest";
import { buildWorkflowDisclosureSummary } from "@/app-shell.workflow-disclosure-summary";
import type { AppShellWorkflowContinuityStep } from "@/app-shell.workflow-continuity-types";

function step(overrides: Partial<AppShellWorkflowContinuityStep>): AppShellWorkflowContinuityStep {
  return {
    id: "step", label: "Step", description: "", href: "/", ariaLabel: "", statusLabel: "Ready",
    statusTone: "ready", active: false, next: false, ...overrides
  };
}

describe("buildWorkflowDisclosureSummary", () => {
  it("reads Workflow when every step is ready or there are no steps", () => {
    expect(buildWorkflowDisclosureSummary({ steps: [] })).toEqual({ label: "Workflow", state: null, tone: null });
    expect(buildWorkflowDisclosureSummary({ steps: [step({})] }).label).toBe("Workflow");
  });

  it("counts blockers first", () => {
    expect(buildWorkflowDisclosureSummary({
      steps: [step({ statusTone: "blocked" }), step({ statusTone: "blocked" }), step({ label: "Approve", statusTone: "review", active: true })]
    })).toEqual({ label: "Workflow · 2 blockers", state: "2 blockers", tone: "blocked" });
    expect(buildWorkflowDisclosureSummary({ steps: [step({ statusTone: "blocked" })] }).label).toBe("Workflow · 1 blocker");
  });

  it("reports a pending approval on the current or next step", () => {
    expect(buildWorkflowDisclosureSummary({ steps: [step({ label: "Approve report", statusTone: "pending", next: true })] }).label)
      .toBe("Workflow · Approval pending");
  });

  it("does not call a later approval step pending", () => {
    expect(buildWorkflowDisclosureSummary({ steps: [step({ label: "Approve report", statusTone: "pending" })] }).label)
      .toBe("Workflow");
  });

  it("counts steps awaiting review", () => {
    expect(buildWorkflowDisclosureSummary({ steps: [step({ statusTone: "review" })] }).label).toBe("Workflow · 1 to review");
  });
});
