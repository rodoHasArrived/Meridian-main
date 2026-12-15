import { pluralizeCount } from "@/lib/format";
import type { AppShellWorkflowContinuityStatusTone, AppShellWorkflowContinuityStep } from "@/app-shell.workflow-continuity-types";

/** The closed workflow disclosure's visible summary: `Workflow`, with a state when one is known. */
export interface WorkflowDisclosureSummary {
  /** Visible text: `Workflow`, `Workflow · 2 blockers`, `Workflow · Approval pending`, or `Workflow · 1 to review`. */
  label: string;
  /** The state after `Workflow`, or null when there is none to report. */
  state: string | null;
  tone: AppShellWorkflowContinuityStatusTone | null;
}

const APPROVAL_STEP = /approv/i;

/**
 * Reads the workflow's own steps, not the cross-workspace decision brief (the masthead owns
 * that). Blockers outrank a pending approval, which outranks other steps awaiting review.
 */
export function buildWorkflowDisclosureSummary(
  viewModel: { steps: readonly Pick<AppShellWorkflowContinuityStep, "label" | "statusLabel" | "statusTone" | "active" | "next">[] }
): WorkflowDisclosureSummary {
  const blockers = viewModel.steps.filter((step) => step.statusTone === "blocked").length;
  if (blockers > 0) {
    const state = pluralizeCount(blockers, "blocker");
    return { label: `Workflow · ${state}`, state, tone: "blocked" };
  }
  // Only the step the operator is on, or the one after it: a later approval is not pending yet.
  const current = viewModel.steps.filter((step) => (step.active || step.next)
    && (step.statusTone === "review" || step.statusTone === "pending"));
  if (current.some((step) => APPROVAL_STEP.test(step.label) || APPROVAL_STEP.test(step.statusLabel))) {
    return { label: "Workflow · Approval pending", state: "Approval pending", tone: "review" };
  }
  const reviews = viewModel.steps.filter((step) => step.statusTone === "review").length;
  if (reviews > 0) {
    const state = `${reviews} to review`;
    return { label: `Workflow · ${state}`, state, tone: "review" };
  }
  return { label: "Workflow", state: null, tone: null };
}
