import { formatEnumLabel } from "@/lib/display-labels";
import { buildOperatorFocusCandidate, type OperatorFocusCandidate } from "@/app-shell.operator-focus";
import { pluralizeCount } from "@/lib/format";
import {
  appendRouteQuery,
  WORKSTATION_ROUTE_CATALOG,
  workflowTargetPath
} from "@/lib/workspace";
import type {
  AccountingWorkspaceResponse,
  OperatorWorkflowHomeSummary,
  ReconciliationBreakQueueItem,
  WorkspaceWorkflowSummary
} from "@/types";
import { reconciliationBreakHref, reconciliationBreakKey } from "@/lib/reconciliation-break-links";
import { buildAccountingBreakEvidence } from "./accounting-screen.evidence-timeline";
import { knownBreakDifference, reconciliationBreakTitle } from "@/lib/reconciliation-break-headline";

export interface AccountingOperatorFocusInput {
  accounting: AccountingWorkspaceResponse | null;
  workflowSummary: OperatorWorkflowHomeSummary | null;
}

export function buildAccountingOperatorFocusItems({
  accounting,
  workflowSummary
}: AccountingOperatorFocusInput): OperatorFocusCandidate[] {
  const workflowSummaryItem = buildAccountingWorkflowSummaryFocusItem(workflowSummary);
  const reviewedAutomationItem = buildReviewedAutomationFocusItem(workflowSummary);
  const openCases = (accounting?.breakQueue ?? []).filter((item) => item.status === "Open" || item.status === "InReview");
  const caseIdsByRun = new Map<string, Set<string>>();
  for (const item of openCases) {
    const ids = caseIdsByRun.get(item.runId) ?? new Set<string>();
    ids.add(item.breakId);
    caseIdsByRun.set(item.runId, ids);
  }
  // A run summary adds no work when every outstanding case is already listed. Keep a
  // separate signal for incomplete coverage or for an independent security blocker.
  const coveredRuns = new Set((accounting?.reconciliationQueue ?? [])
    .filter((row) => row.openBreakCount > 0 && row.openBreakCount === caseIdsByRun.get(row.runId)?.size
      && row.reconciliationStatus !== "SecurityCoverageOpen")
    .map((row) => row.runId));

  return [
    workflowSummaryItem,
    reviewedAutomationItem,
    ...openCases.map((item, index) => buildOperatorFocusCandidateFromBreak(item, index, coveredRuns.has(item.runId))),
    ...((accounting?.reconciliationQueue ?? [])
      .filter((row) => row.openBreakCount > 0 && !coveredRuns.has(row.runId))
      .map((row, index) => buildOperatorFocusCandidate({
        id: `reconciliation-run:${row.runId}`,
        label: `${row.strategyName} reconciliation open`,
        detail: `${formatAccountingFocusCount(row.openBreakCount, "open break")} across ${formatAccountingFocusCount(row.breakCount, "total break")}. Status: ${formatEnumLabel(row.reconciliationStatus).toLowerCase()}.`,
        route: appendRouteQuery(WORKSTATION_ROUTE_CATALOG.accountingReconciliation, { reconciliationRun: row.runId }),
        workspaceLabel: "Accounting",
        actionLabel: "Open reconciliation",
        tone: row.reconciliationStatus === "SecurityCoverageOpen" ? "blocked" : "review",
        sourcePriority: 13,
        sourceIndex: index
      }))),
    accounting?.cashFlow?.tone === "danger" || accounting?.cashFlow?.tone === "warning"
      ? buildOperatorFocusCandidate({
          id: "cash-flow-variance",
          label: "Cash-flow variance open",
          detail: accounting.cashFlow.summary,
          route: WORKSTATION_ROUTE_CATALOG.accounting,
          workspaceLabel: "Accounting",
          actionLabel: "Open ledger",
          tone: accounting.cashFlow.tone === "danger" ? "blocked" : "review",
          sourcePriority: 14,
          sourceIndex: 0
        })
      : null
  ].filter((item): item is OperatorFocusCandidate => Boolean(item));
}

function buildAccountingWorkflowSummaryFocusItem(workflowSummary: OperatorWorkflowHomeSummary | null): OperatorFocusCandidate | null {
  const summary = getAccountingWorkflowSummary(workflowSummary);
  if (!summary || !isFinancialOperationsWorkflowSummary(summary) || !summary.primaryBlocker?.isBlocking) {
    return null;
  }

  return buildOperatorFocusCandidate({
    id: `financial-operations:${summary.primaryBlocker.code}`,
    label: summary.primaryBlocker.label,
    detail: summary.primaryBlocker.detail || summary.statusDetail,
    route: workflowTargetPath(summary.nextAction?.targetPageTag, summary.workspaceId) ?? WORKSTATION_ROUTE_CATALOG.accounting,
    workspaceLabel: summary.workspaceTitle || "Accounting",
    actionLabel: summary.nextAction?.label || "Open Accounting",
    tone: workflowSummaryToneToOperatorFocusTone(summary.statusTone, summary.primaryBlocker),
    sourcePriority: 11,
    sourceIndex: 0
  });
}

function buildReviewedAutomationFocusItem(workflowSummary: OperatorWorkflowHomeSummary | null): OperatorFocusCandidate | null {
  const summary = getAccountingWorkflowSummary(workflowSummary);
  if (!summary || !isFinancialOperationsWorkflowSummary(summary) || summary.primaryBlocker?.isBlocking) {
    return null;
  }

  const automation = summary.evidence?.find((badge) => normalizeWorkflowText(badge.label) === "reviewed automation");
  if (!automation || !isReviewTone(automation.tone)) {
    return null;
  }

  return buildOperatorFocusCandidate({
    id: "financial-operations:reviewed-automation",
    label: "Reviewed automation requires operator review",
    detail: `${automation.value}; automation can suggest, classify, extract, match, summarize, draft, and flag, but cannot approve, post, publish, release payments, or erase evidence.`,
    route: workflowTargetPath(summary.nextAction?.targetPageTag, summary.workspaceId) ?? WORKSTATION_ROUTE_CATALOG.accounting,
    workspaceLabel: summary.workspaceTitle || "Accounting",
    actionLabel: summary.nextAction?.label || "Review automation",
    tone: "review",
    sourcePriority: 12,
    sourceIndex: 0
  });
}

function buildOperatorFocusCandidateFromBreak(
  item: ReconciliationBreakQueueItem,
  index: number,
  hasRunSummary: boolean
): OperatorFocusCandidate {
  return buildOperatorFocusCandidate({
    id: reconciliationBreakKey(item),
    reconciliationBreak: {
      fundAccountId: item.fundAccountId,
      hasRunSummary,
      amount: knownBreakDifference(item),
      detectedAt: item.detectedAt,
      // Keep the case timestamp even when it falls outside the shell's four recent events.
      evidence: buildAccountingBreakEvidence(item, index)
    },
    signoffStatus: item.signoffStatus,
    label: reconciliationBreakTitle(item),
    detail: item.recommendedAction ?? item.explainabilitySummary ?? item.reason,
    route: reconciliationBreakHref(item),
    workspaceLabel: "Accounting",
    actionLabel: "Open break queue",
    tone: item.severity === "Critical" ? "blocked" : "review",
    sourcePriority: 12,
    sourceIndex: index
  });
}

function getAccountingWorkflowSummary(summary: OperatorWorkflowHomeSummary | null | undefined): WorkspaceWorkflowSummary | null {
  return summary?.workspaces?.find((workspace) => workspace.workspaceId.toLowerCase() === "accounting") ?? null;
}

function isFinancialOperationsWorkflowSummary(summary: WorkspaceWorkflowSummary): boolean {
  const sourceText = [
    summary.statusLabel,
    summary.statusDetail,
    summary.nextAction?.label,
    summary.primaryBlocker?.code,
    summary.primaryBlocker?.label,
    ...((summary.evidence ?? []).map((badge) => `${badge.label} ${badge.value}`))
  ].join(" ").toLowerCase();

  return sourceText.includes("financial operations") || sourceText.includes("core flow");
}

function workflowSummaryToneToOperatorFocusTone(
  statusTone: string | null | undefined,
  blocker: WorkspaceWorkflowSummary["primaryBlocker"]
): OperatorFocusCandidate["tone"] {
  const normalizedTone = normalizeWorkflowText(statusTone);
  if (normalizedTone.includes("success")) return "ready";
  if (normalizedTone.includes("danger") || normalizedTone.includes("error")) return "blocked";
  if (blocker?.isBlocking && normalizedTone.includes("warning")) return "review";
  if (normalizedTone.includes("warning") || normalizedTone.includes("info")) return "review";
  return blocker?.isBlocking ? "review" : "pending";
}

function isReviewTone(tone: string | null | undefined): boolean {
  const normalized = normalizeWorkflowText(tone);
  return normalized === "warning" || normalized === "review" || normalized === "reviewrequired";
}

function normalizeWorkflowText(value: string | null | undefined): string {
  return value?.trim().toLowerCase() ?? "";
}

function formatAccountingFocusCount(count: number, singular: string, plural = `${singular}s`): string {
  return pluralizeCount(count, singular, { plural });
}
