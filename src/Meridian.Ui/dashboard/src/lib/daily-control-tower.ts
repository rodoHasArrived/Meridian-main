import type {
  AppShellDecisionBrief,
  AppShellEvidenceTimelineItem,
  AppShellOperatorFocusItem,
  AppShellTrustStripItem,
  AppShellTrustStripState,
  AppShellWorkflowContinuityStatusTone,
  AppShellWorkflowContinuityViewModel
} from "@/app-shell.view-model";
import { describeTodayQueueRank, isTodayRowOverdue, rankTodayRows } from "@/lib/today-queue-order";
import { latestInstant, type SinceLastVisitTimes } from "@/lib/since-last-visit";
import {
  ATTENTION_SOURCE_LABELS, attentionItemKey,
  buildAttentionItems, countAttention,
  type AttentionCounts, type AttentionItem, type AttentionItemSource
} from "@/lib/attention-items";
import type { OperatorTriageItem } from "@/lib/operator-inbox-triage";
import { summarizeStatusSignals } from "@/lib/status-signals";

export type DailyControlTowerBadgeVariant = "outline" | "success" | "warning" | "danger";

export interface DailyControlTowerProofPassportItem {
  id: string;
  label: string;
  value: string;
  detail: string;
}

export interface DailyControlTowerFocusRow {
  item: AppShellOperatorFocusItem;
  statusLabel: string;
  outputLabel: string;
  badgeVariant: DailyControlTowerBadgeVariant;
  proof: AppShellEvidenceTimelineItem | null;
  proofPassportItems: DailyControlTowerProofPassportItem[];
  proofPassportSummary: string;
}

export interface DailyControlTowerModel {
  decision: AppShellDecisionBrief;
  statusLabel: string;
  statusTone: AppShellWorkflowContinuityStatusTone;
  statusBadgeVariant: DailyControlTowerBadgeVariant;
  ownerLabel: string;
  outputLabel: string;
  nextActionLabel: string;
  nextActionHref: string;
  nextActionAriaLabel: string;
  evidenceLabel: string;
  queueRows: DailyControlTowerFocusRow[];
  /** The row for the decision the headline names; its evidence is shown until a row is chosen. */
  leadingRow: DailyControlTowerFocusRow | null;
  trustItems: AppShellTrustStripItem[];
  emptyQueueText: string;
}

const proofPassportLabels = [
  "Source",
  "Freshness",
  "Reconciliation",
  "Approvals",
  "Report Usage",
  "Blockers",
  "Evidence Packet",
  "Audit Trail"
] as const;

/**
 * The decision queue the Daily Control Tower lists: every ranked focus candidate, or the visible
 * focus items when no ranked list exists. The one selection both the Control Tower and the
 * sidebar attention counts read, so the two can never disagree about what needs an operator.
 */
export function selectDailyControlTowerQueueItems(viewModel: AppShellWorkflowContinuityViewModel): AppShellOperatorFocusItem[] {
  return viewModel.operatorFocusCommandItems.length > 0
    ? viewModel.operatorFocusCommandItems
    : viewModel.operatorFocusItems;
}

/**
 * The queued item every status surface leads with: the one the view model ranked worst, or the
 * first of the worst tone when the view model names none. The masthead attention pill and the
 * Control Tower's headline both read this, so they name the same decision on every route.
 */
export function selectLeadingDecisionItem(viewModel: AppShellWorkflowContinuityViewModel): AppShellOperatorFocusItem | null {
  // Setup nobody has started is never the decision a status surface leads with.
  const queue = selectDailyControlTowerQueueItems(viewModel).filter((item) => !item.setupNotStarted);
  const worst = summarizeStatusSignals(queue).worst ?? queue[0] ?? null;
  if (!worst) {
    return null;
  }
  const named = queue.find((item) => item.id === viewModel.leadingOperatorFocusItemId);
  return named && named.tone === worst.tone ? named : worst;
}

/** The sidebar's counts: the attention list counted by the one rule, in total and per workspace. */
export type WorkspaceAttentionCounts = Pick<AttentionCounts, "total" | "byWorkspace"> & Partial<AttentionCounts>;

/**
 * Sidebar counts of the attention list: the Control Tower queue's workspace signals plus the
 * shared inbox, counted by the one rule. Pass null while the inbox is loading or unavailable.
 */
export function buildWorkspaceAttentionCounts(
  viewModel: AppShellWorkflowContinuityViewModel,
  inboxItems: readonly OperatorTriageItem[] | null = null
): AttentionCounts {
  return countAttention(buildAttentionItems(selectDailyControlTowerQueueItems(viewModel), inboxItems));
}

export function buildDailyControlTowerModel(
  viewModel: AppShellWorkflowContinuityViewModel,
  trustStrip: AppShellTrustStripState
): DailyControlTowerModel {
  const focusItems = selectDailyControlTowerQueueItems(viewModel);
  const queueRows = focusItems.map(buildFocusRow);
  const leadingItemId = selectLeadingDecisionItem(viewModel)?.id ?? null;
  const leadingRow = queueRows.find((row) => row.item.id === leadingItemId) ?? queueRows[0] ?? null;
  const decision = viewModel.decisionBrief;

  return {
    decision,
    statusLabel: decision.statusLabel,
    statusTone: decision.statusTone,
    statusBadgeVariant: badgeVariantForTone(decision.statusTone),
    ownerLabel: leadingRow?.item.workspaceLabel ?? "Current workstation",
    outputLabel: leadingRow?.outputLabel ?? outputLabelForRoute(decision.actionHref, "Workstation"),
    nextActionLabel: decision.actionLabel,
    nextActionHref: decision.actionHref,
    nextActionAriaLabel: decision.actionAriaLabel,
    evidenceLabel: decision.evidenceLabel ?? "No evidence linked",
    queueRows,
    leadingRow,
    trustItems: trustStrip.items,
    emptyQueueText: viewModel.operatorFocusEmptyText
  };
}

/** Where a Today queue row comes from (UX consolidation P1). */
export type TodayQueueRowSource = AttentionItemSource;

export const TODAY_QUEUE_SOURCE_LABELS = ATTENTION_SOURCE_LABELS;

/**
 * One row of Today's single queue grid: an attention item plus its source's detail. Workspace
 * signals keep their evidence passport and next action; shared-inbox rows keep the full triage
 * item so assignment and snooze stay available.
 */
export type TodayQueueRow =
  | (AttentionItem & { source: "workspace"; focus: DailyControlTowerFocusRow })
  | (AttentionItem & { source: "inbox"; item: OperatorTriageItem; focus?: DailyControlTowerFocusRow });

export const todayQueueRowKey = attentionItemKey;

/**
 * Interleaves workspace signals and shared-inbox items into one queue, in the order
 * `rankTodayRows` defines; on a tie each source keeps its own ranking, workspace signals first.
 *
 * A workspace signal that is also a shared-inbox item is one work item and gets one row, the
 * inbox one. `loadedInboxItems` is the whole loaded inbox, which decides that even when
 * `inboxItems` has been narrowed by the inbox filters.
 */
export function buildTodayQueueRows(
  focusRows: readonly DailyControlTowerFocusRow[],
  inboxItems: readonly OperatorTriageItem[],
  loadedInboxItems: readonly OperatorTriageItem[] | null = inboxItems,
  nowMs: number = Date.now()
): TodayQueueRow[] {
  const focusById = new Map(focusRows.map((focus) => [focus.item.id, focus]));
  const inboxById = new Map(inboxItems.map((item) => [item.workItemId, item]));
  const rows: TodayQueueRow[] = [];
  for (const entry of buildAttentionItems(focusRows.map((focus) => focus.item), loadedInboxItems ?? inboxItems, nowMs)) {
    if (entry.source === "workspace") {
      const focus = focusById.get(entry.id)!;
      rows.push({ ...entry, source: "workspace", observedAt: focus.item.reconciliationBreak?.detectedAt ?? focus.proof?.timestampIso ?? null, focus });
    } else {
      const item = inboxById.get(entry.id);
      if (item) rows.push({ ...entry, source: "inbox", item, focus: entry.workspaceSignalId ? focusById.get(entry.workspaceSignalId) : undefined });
    }
  }
  return rankTodayRows(rows, nowMs);
}

/**
 * The times a Today row is compared on for "new since you last looked": an inbox item appeared
 * when it was created and changed with its newest activity; a workspace signal appeared when its
 * evidence was observed.
 */
export function todayRowVisitTimes(row: TodayQueueRow): SinceLastVisitTimes {
  return row.source === "inbox"
    ? { detectedAt: row.item.createdAt, lastUpdatedAt: latestInstant(row.item.activity.map((entry) => entry.occurredAt)) }
    : { detectedAt: row.observedAt, lastUpdatedAt: null };
}

export { describeTodayQueueRank, isTodayRowOverdue };

export function dailyControlTowerProofPassportLabels(): string[] {
  return [...proofPassportLabels];
}

function buildFocusRow(item: AppShellOperatorFocusItem): DailyControlTowerFocusRow {
  const proof = item.proof ?? null;
  const outputLabel = outputLabelForRoute(item.route, item.workspaceLabel);
  const statusLabel = statusLabelForTone(item.tone);
  const proofPassportItems = buildProofPassportItems({
    item,
    proof,
    outputLabel
  });

  return {
    item,
    statusLabel,
    outputLabel,
    badgeVariant: badgeVariantForTone(item.tone),
    proof,
    proofPassportItems,
    proofPassportSummary: describeFocus(item.label, item.tone, outputLabel, proof?.timestampLabel ?? null)
  };
}

/**
 * One readable sentence for the selected item, e.g. "Cash variance needs review. It is blocked and
 * affects the accounting record or close evidence. No timestamped evidence is linked yet."
 * The parts are written into a sentence, never comma-joined labels.
 */
export function describeFocus(label: string, tone: AppShellWorkflowContinuityStatusTone, outputLabel: string, evidenceTimestamp: string | null): string {
  const lowerFirst = (text: string) => /^[A-Z][a-z]/.test(text) ? text.charAt(0).toLowerCase() + text.slice(1) : text;
  const headline = label.trim().replace(/[.:]+$/, "");
  const evidence = evidenceTimestamp ? `Latest evidence: ${evidenceTimestamp}.` : "No timestamped evidence is linked yet.";
  const status = { blocked: "is blocked", review: "needs review", pending: "is pending", ready: "is ready" }[tone];
  return `${headline}. It ${status} and affects the ${lowerFirst(outputLabel.trim())}. ${evidence}`;
}

function buildProofPassportItems({
  item,
  proof,
  outputLabel
}: {
  item: AppShellOperatorFocusItem;
  proof: AppShellEvidenceTimelineItem | null;
  outputLabel: string;
}): DailyControlTowerProofPassportItem[] {
  const source = proof?.workspaceLabel ?? item.workspaceLabel;
  const freshness = proof?.timestampLabel ?? "No timestamped evidence";
  const reconciliation = proof?.id.startsWith("accounting-break:") || proof?.id.startsWith("accounting-reconciliation:")
    ? proof : null;
  const evidencePacket = proof?.label ?? "No evidence packet linked";
  const auditTrail = proof?.timestampIso ?? "Audit timestamp unavailable";

  return [
    {
      id: "source",
      label: "Source",
      value: source,
      detail: `Primary source workspace for ${item.label}.`
    },
    {
      id: "freshness",
      label: "Freshness",
      value: freshness,
      detail: proof ? proof.detail : "No timestamped evidence event is linked to this item."
    },
    {
      id: "reconciliation",
      label: "Reconciliation",
      value: reconciliation?.label ?? "No reconciliation linked",
      detail: reconciliation?.detail ?? "No reconciliation record is linked to this item."
    },
    {
      id: "approvals",
      label: "Approvals",
      value: item.signoffStatus?.trim() || "Approval evidence unavailable",
      detail: item.actionLabel
    },
    {
      id: "report-usage",
      label: "Report Usage",
      value: outputLabel,
      detail: `Downstream output affected by ${item.label}.`
    },
    {
      id: "blockers",
      label: "Blockers",
      value: item.detail,
      detail: item.ariaLabel
    },
    {
      id: "evidence-packet",
      label: "Evidence Packet",
      value: evidencePacket,
      detail: proof?.ariaLabel ?? "No correlated evidence packet is linked to this queue item."
    },
    {
      id: "audit-trail",
      label: "Audit Trail",
      value: auditTrail,
      detail: proof?.route ?? item.route
    }
  ];
}

function routeFingerprint(route: string): string {
  return route.split(/[?#]/, 1)[0] || "/";
}

function statusLabelForTone(tone: AppShellWorkflowContinuityStatusTone): string {
  switch (tone) {
    case "blocked":
      return "Blocked";
    case "review":
      return "Review";
    case "pending":
      return "Pending";
    case "ready":
      return "Ready";
  }
}

function badgeVariantForTone(tone: AppShellWorkflowContinuityStatusTone): DailyControlTowerBadgeVariant {
  switch (tone) {
    case "blocked":
      return "danger";
    case "review":
      return "warning";
    case "ready":
      return "success";
    case "pending":
      return "outline";
  }
}

function outputLabelForRoute(route: string, workspaceLabel: string): string {
  const pathname = routeFingerprint(route);
  if (pathname.startsWith("/reporting")) {
    return "Reporting package or evidence";
  }

  if (pathname.startsWith("/accounting")) {
    return "Accounting record or close evidence";
  }

  if (pathname.startsWith("/portfolio")) {
    return "Portfolio exposure or brokerage sync";
  }

  if (pathname.startsWith("/trading")) {
    return "Trading readiness or paper session";
  }

  if (pathname.startsWith("/data")) {
    return "Data health or provider review";
  }

  if (pathname.startsWith("/settings")) {
    return "Provider connections or diagnostics";
  }

  if (pathname.startsWith("/strategy")) {
    return "Strategy run or research evidence";
  }

  return `${workspaceLabel} output`;
}
