import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { MemoryRouter } from "react-router-dom";
import { WorkflowContextDisclosure } from "@/components/meridian/workflow-context-disclosure";
import type { AppShellWorkflowContinuityViewModel } from "@/app-shell.view-model";

const workflowViewModel: AppShellWorkflowContinuityViewModel = {
  mode: "matched",
  title: "Market Data To Paper",
  summary: "Continue quote validation before paper trading.",
  primaryOperatorFlowLabel: "Primary operator workflow",
  primaryOperatorFlowSummary: "Import → Validate → Reconcile → Investigate → Approve → Report",
  primaryOperatorFlowStepsLabel: "Primary operator workflow steps",
  primaryOperatorFlowSteps: [
    {
      id: "validate",
      label: "Validate",
      description: "Current validation step",
      href: "/data/backfills?symbol=MSFT",
      active: true,
      statusLabel: "Current",
      statusTone: "review",
      ariaLabel: "Validate, current primary operator workflow step, Current"
    },
    {
      id: "reconcile",
      label: "Reconcile",
      description: "Next reconciliation step",
      href: "/accounting/reconciliation?symbol=MSFT",
      active: false,
      statusLabel: "Next",
      statusTone: "pending",
      ariaLabel: "Reconcile, primary operator workflow step, Next"
    }
  ],
  contextLabel: "Operating context",
  contextValue: "Data / MSFT",
  subjectSymbol: "MSFT",
  clearSubjectAriaLabel: null,
  operatingScope: {
    label: "Operating scope",
    summary: "Subject: MSFT",
    subjectSymbol: "MSFT",
    fundAccountId: null,
    runId: null,
    provider: null,
    hasScope: true,
    clearAriaLabel: null,
    items: [
      {
        id: "subject",
        label: "Subject",
        value: "MSFT",
        ariaLabel: "Subject MSFT"
      }
    ],
    queryParams: [
      {
        key: "symbol",
        value: "MSFT",
        scopeKey: "symbol"
      }
    ]
  },
  routeLabel: "/data/quotes?symbol=MSFT",
  stepsLabel: "Market Data To Paper workflow steps",
  nextActionLabel: "Price alerts",
  nextActionAriaLabel: "Continue workflow to Price alerts",
  nextActionHref: "/data/alerts?symbol=MSFT",
  decisionBrief: {
    label: "Decision brief",
    title: "Review provider posture",
    summary: "Provider warning affects paper trading readiness.",
    reasonLabel: "Why now",
    reason: "Provider degraded before a paper workflow.",
    statusLabel: "Review",
    statusTone: "review",
    evidenceLabel: "Provider warning",
    actionLabel: "Open provider posture",
    actionHref: "/data/providers?symbol=MSFT",
    actionAriaLabel: "Open provider posture"
  },
  steps: [
    {
      id: "quotes",
      label: "Live quotes",
      description: "Current workflow step",
      href: "/data/quotes?symbol=MSFT",
      ariaLabel: "Live quotes, current workflow step, Waiting",
      statusLabel: "Waiting",
      statusTone: "pending",
      active: true,
      next: false
    },
    {
      id: "alerts",
      label: "Price alerts",
      description: "Next workflow step",
      href: "/data/alerts?symbol=MSFT",
      ariaLabel: "Price alerts, next workflow step, Waiting",
      statusLabel: "Waiting",
      statusTone: "pending",
      active: false,
      next: true
    }
  ],
  disclosure: {
    label: "Workflow context",
    summary: "Supporting workflow context",
    panels: []
  },
  operatorFocusLabel: "Operator focus",
  operatorFocusSummary: "",
  operatorFocusEmptyText: "",
  operatorFocusItemsLabel: "Operator focus items",
  operatorFocusOverflowLabel: null,
  operatorFocusItems: [],
  operatorFocusCommandItems: [],
  evidenceTimelineLabel: "Evidence timeline",
  evidenceTimelineSummary: "",
  evidenceTimelineEmptyText: "",
  evidenceTimelineItemsLabel: "Evidence timeline items",
  evidenceTimelineOverflowLabel: null,
  evidenceTimelineItems: [],
  linkedContextLabel: "Linked context",
  linkedContextSummary: "",
  linkedContextPostureLabel: "Review",
  linkedContextPostureTone: "review",
  linkedContextPrimaryActionLabel: null,
  linkedContextPrimaryActionHref: null,
  linkedContextPrimaryActionAriaLabel: null,
  linkedContextEmptyText: "",
  linkedContextItemsLabel: "Linked context items",
  linkedContextItems: []
};

describe("WorkflowContextDisclosure", () => {
  it("keeps workflow detail collapsed until asked for", async () => {
    const user = userEvent.setup();

    render(
      <MemoryRouter>
        <WorkflowContextDisclosure viewModel={workflowViewModel} />
      </MemoryRouter>
    );

    expect(screen.queryByRole("navigation", { name: "Market Data To Paper workflow steps" })).not.toBeInTheDocument();
    expect(screen.queryByText("Import → Validate → Reconcile → Investigate → Approve → Report")).not.toBeInTheDocument();
    // The decision brief renders as the masthead status pill, not here.
    expect(screen.queryByRole("link", { name: "Open provider posture" })).not.toBeInTheDocument();

    await user.tab();
    expect(screen.getByText("Workflow", { selector: ".workflow-continuity-flow-label" }).closest("summary")).toHaveFocus();

    await user.keyboard("{Enter}");
    expect(screen.getByText("Primary operator workflow")).toBeInTheDocument();
    expect(screen.getByText("Current workflow")).toBeInTheDocument();
    expect(screen.getByText("Import → Validate → Reconcile → Investigate → Approve → Report")).toBeInTheDocument();
    expect(screen.getByRole("navigation", { name: "Market Data To Paper workflow steps" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Price alerts, next workflow step, Waiting" })).toHaveAttribute(
      "href",
      "/data/alerts?symbol=MSFT"
    );
  });

  it("names the workflow state in the closed summary and stays collapsed", () => {
    const blocked = {
      ...workflowViewModel,
      steps: workflowViewModel.steps.map((step) => ({ ...step, statusTone: "blocked" as const, statusLabel: "Blocked" }))
    };
    const { container } = render(
      <MemoryRouter>
        <WorkflowContextDisclosure viewModel={blocked} />
      </MemoryRouter>
    );

    const summary = container.querySelector("summary")!;
    expect(summary).toHaveTextContent(/^Workflow · 2 blockers/);
    expect(container.querySelector("details")).not.toHaveAttribute("open");
    expect(screen.queryByText("Current workflow")).not.toBeInTheDocument();
  });

  it("reads just Workflow when no state is known", () => {
    const { container } = render(
      <MemoryRouter>
        <WorkflowContextDisclosure viewModel={workflowViewModel} />
      </MemoryRouter>
    );
    expect(container.querySelector(".workflow-continuity-flow-label")).toHaveTextContent(/^Workflow$/);
    expect(container.querySelector(".workflow-continuity-flow-state")).toBeNull();
  });
});
