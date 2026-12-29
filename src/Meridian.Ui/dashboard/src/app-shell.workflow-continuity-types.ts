import type { AppShellLinkedContextItem } from "@/app-shell.linked-context";
import type { AppShellOperatingScopeState } from "@/app-shell.operating-scope";
import type { PrimaryOperatorWorkflowStepId } from "@/app-shell.workflow-continuity";
import type { KnownAmount } from "@/lib/reconciliation-break-headline";
import type { OperatorWorkItemKind } from "@/types";

export type AppShellWorkflowContinuityMode = "matched" | "choose-task" | "hidden";

export interface AppShellWorkflowContinuityStep {
  id: string;
  label: string;
  description: string;
  href: string;
  ariaLabel: string;
  statusLabel: string;
  statusTone: AppShellWorkflowContinuityStatusTone;
  active: boolean;
  next: boolean;
}

export type AppShellWorkflowContinuityStatusTone = "ready" | "review" | "blocked" | "pending";

export interface AppShellPrimaryOperatorWorkflowStep {
  id: PrimaryOperatorWorkflowStepId;
  label: string;
  description: string;
  href: string;
  active: boolean;
  statusLabel: string;
  statusTone: AppShellWorkflowContinuityStatusTone;
  ariaLabel: string;
}

export interface AppShellDecisionBrief {
  label: string;
  title: string;
  summary: string;
  reasonLabel: string;
  reason: string;
  statusLabel: string;
  statusTone: AppShellWorkflowContinuityStatusTone;
  evidenceLabel: string | null;
  actionLabel: string;
  actionHref: string;
  actionAriaLabel: string;
}

export interface AppShellWorkflowContinuityViewModel {
  mode: AppShellWorkflowContinuityMode;
  title: string;
  summary: string;
  primaryOperatorFlowLabel: string;
  primaryOperatorFlowSummary: string;
  primaryOperatorFlowStepsLabel: string;
  primaryOperatorFlowSteps: AppShellPrimaryOperatorWorkflowStep[];
  contextLabel: string;
  contextValue: string;
  subjectSymbol: string | null;
  clearSubjectAriaLabel: string | null;
  operatingScope: AppShellOperatingScopeState;
  routeLabel: string;
  stepsLabel: string;
  nextActionLabel: string;
  nextActionAriaLabel: string;
  nextActionHref: string;
  decisionBrief: AppShellDecisionBrief;
  steps: AppShellWorkflowContinuityStep[];
  disclosure: AppShellWorkflowContinuityDisclosureState;
  operatorFocusLabel: string;
  operatorFocusSummary: string;
  operatorFocusEmptyText: string;
  operatorFocusItemsLabel: string;
  operatorFocusOverflowLabel: string | null;
  operatorFocusItems: AppShellOperatorFocusItem[];
  operatorFocusCommandItems: AppShellOperatorFocusItem[];
  /**
   * The queued item the decision brief names: the worst by tone, independent of the order the
   * queue is listed in. Absent or null when nothing is queued.
   */
  leadingOperatorFocusItemId?: string | null;
  evidenceTimelineLabel: string;
  evidenceTimelineSummary: string;
  evidenceTimelineEmptyText: string;
  evidenceTimelineItemsLabel: string;
  evidenceTimelineOverflowLabel: string | null;
  evidenceTimelineItems: AppShellEvidenceTimelineItem[];
  linkedContextLabel: string;
  linkedContextSummary: string;
  linkedContextPostureLabel: string;
  linkedContextPostureTone: AppShellWorkflowContinuityStatusTone;
  linkedContextPrimaryActionLabel: string | null;
  linkedContextPrimaryActionHref: string | null;
  linkedContextPrimaryActionAriaLabel: string | null;
  linkedContextEmptyText: string;
  linkedContextItemsLabel: string;
  linkedContextItems: AppShellLinkedContextItem[];
}

export type AppShellWorkflowContinuityDisclosurePanelId = "linked-context" | "operator-focus" | "evidence-timeline";

export interface AppShellWorkflowContinuityDisclosurePanel {
  id: AppShellWorkflowContinuityDisclosurePanelId;
  label: string;
  summary: string;
  ariaLabel: string;
  defaultExpanded: boolean;
}

export interface AppShellWorkflowContinuityDisclosureState {
  label: string;
  summary: string;
  panels: AppShellWorkflowContinuityDisclosurePanel[];
}

export interface AppShellOperatorFocusItem {
  /** Only queue-backed cases have this identity. Never correlate work on a run or title alone. */
  reconciliationBreak?: {
    fundAccountId?: string | null;
    hasRunSummary: boolean;
    evidence: AppShellEvidenceTimelineItem | null;
    /** The difference in one declared currency; null when it is not known, which is not zero. */
    amount?: KnownAmount | null;
    detectedAt?: string | null;
  };
  /** The kind of the work item a `work-item:` signal restates. */
  workItemKind?: OperatorWorkItemKind;
  /** An integration nobody has set up. Listed apart and never counted as needing attention. */
  setupNotStarted?: boolean;
  id: string;
  /** Resolved against the complete scoped timeline, before limiting the recent-events list. */
  proof?: AppShellEvidenceTimelineItem | null;
  signoffStatus?: string | null;
  label: string;
  detail: string;
  route: string;
  workspaceLabel: string;
  actionLabel: string;
  tone: AppShellWorkflowContinuityStatusTone;
  ariaLabel: string;
}

export interface AppShellEvidenceTimelineItem {
  id: string;
  label: string;
  detail: string;
  route: string;
  workspaceLabel: string;
  timestampLabel: string;
  timestampIso: string;
  tone: AppShellWorkflowContinuityStatusTone;
  ariaLabel: string;
}
