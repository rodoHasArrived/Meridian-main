/**
 * The workstation's one attention list.
 *
 * Every surface that says "this many things need an operator" — the sidebar badges, the masthead
 * pill, and Today's queue and its Source filter — reads the list built here and counts it with
 * {@link needsAttention}. A surface may filter the list (one workspace, one source); none of them
 * counts with a rule of its own, so the numbers add up by construction.
 */
import type { AppShellOperatorFocusItem } from "@/app-shell.workflow-continuity-types";
import { attentionGroupForInboxItem, attentionGroupForSignal, type AttentionGroup } from "@/lib/attention-groups";
import { knownAmount, type KnownAmount } from "@/lib/reconciliation-break-headline";
import { isActiveTriageSnooze, routeForTriageItem, type OperatorTriageItem } from "@/lib/operator-inbox-triage";
import { reconciliationBreakKey } from "@/lib/reconciliation-break-links";
import { normalizeWorkspacePath, WORKSPACES } from "@/lib/workspace";
import type { WorkspaceKey } from "@/types";

/** Where an attention item comes from. */
export type AttentionItemSource = "workspace" | "inbox";

/**
 * `blocked` stops work, `action` needs an operator, `info` is visible but not yet a call to act
 * (still loading, or informational), `clear` is done.
 */
export type AttentionSeverity = "blocked" | "action" | "info" | "clear";

export interface AttentionItem {
  /** Unique across both sources; also the Today queue's row id. */
  key: string;
  /** The source's own id: the workspace signal id or the inbox work item id. */
  id: string;
  source: AttentionItemSource;
  sourceLabel: string;
  /** A merged case keeps its inbox identity for commands and its signal identity for evidence. */
  workspaceSignalId?: string;
  label: string;
  detail: string;
  severity: AttentionSeverity;
  /** The assigned operator. Workspace signals are not assignable, so theirs is always null. */
  owner: string | null;
  /** ISO due time, when the source tracks one. */
  dueAt: string | null;
  /** ISO time the item was observed, when known. */
  observedAt: string | null;
  /** True while an operator's snooze on the item is still running. */
  snoozed: boolean;
  workspaceKey: WorkspaceKey | null;
  workspaceLabel: string;
  /** Where the operator acts on the item. */
  route: string | null;
  /** What the item asks for: a decision, an approval, a repair, or optional setup. */
  group: AttentionGroup;
  /** Set on reconciliation breaks only. A null amount is not known; it is never zero. */
  breakFacts: { amount: KnownAmount | null; fundAccountId: string | null } | null;
  /** Set on single payments only. Null means the currency was not recorded, so the amount is not known. */
  paymentAmount?: KnownAmount | null;
}

/** One payment's work item id; the overflow, failed-read and unlisted rows name no payment. */
const SINGLE_PAYMENT_ID = /^payment-approval-[0-9a-f]{32}$/;

export const ATTENTION_SOURCE_LABELS: Record<AttentionItemSource, string> = {
  workspace: "Workspace signal",
  inbox: "Shared inbox"
};

/** The count rule, in the words every surface that explains its count uses. */
export const ATTENTION_COUNT_RULE = "blocked + action, excluding snoozed and setup not started";

/** The one count rule: blocked and action items, excluding snoozed ones and setup nobody has started. */
export function needsAttention(item: Pick<AttentionItem, "severity" | "snoozed" | "group">): boolean {
  return item.group !== "setup" && (item.severity === "blocked" || item.severity === "action") && !item.snoozed;
}

const SEVERITY_RANK: Record<AttentionSeverity, number> = { blocked: 0, action: 1, info: 2, clear: 3 };

/** 0 blocked, 1 action, 2 info, 3 clear. */
export function attentionSeverityRank(severity: AttentionSeverity): number {
  return SEVERITY_RANK[severity];
}

const WORKSPACE_SIGNAL_SEVERITY: Record<AppShellOperatorFocusItem["tone"], AttentionSeverity> = {
  blocked: "blocked",
  review: "action",
  pending: "info",
  ready: "clear"
};

const INBOX_SEVERITY: Record<OperatorTriageItem["tone"], AttentionSeverity> = {
  Critical: "blocked",
  Warning: "action",
  Info: "info",
  Success: "clear"
};

export function attentionItemKey(source: AttentionItemSource, id: string): string {
  return `${source}:${id}`;
}

export function attentionItemFromWorkspaceSignal(item: AppShellOperatorFocusItem): AttentionItem {
  return {
    key: attentionItemKey("workspace", item.id),
    id: item.id,
    source: "workspace",
    sourceLabel: item.reconciliationBreak
      ? item.reconciliationBreak.hasRunSummary ? "Casework · Run summary" : "Casework"
      : ATTENTION_SOURCE_LABELS.workspace,
    label: item.label,
    detail: item.detail,
    severity: WORKSPACE_SIGNAL_SEVERITY[item.tone],
    owner: null,
    dueAt: null,
    observedAt: item.reconciliationBreak?.detectedAt ?? item.reconciliationBreak?.evidence?.timestampIso ?? null,
    snoozed: false,
    workspaceKey: resolveWorkspaceKey(item.route, item.workspaceLabel),
    workspaceLabel: item.workspaceLabel,
    route: item.route,
    group: attentionGroupForSignal(item),
    breakFacts: item.reconciliationBreak
      ? { amount: item.reconciliationBreak.amount ?? null, fundAccountId: item.reconciliationBreak.fundAccountId ?? null }
      : null
  };
}

export function attentionItemFromInbox(item: OperatorTriageItem, now = Date.now()): AttentionItem {
  const route = routeForTriageItem(item);
  return {
    key: attentionItemKey("inbox", item.workItemId),
    id: item.workItemId,
    source: "inbox",
    sourceLabel: ATTENTION_SOURCE_LABELS.inbox,
    label: item.label,
    detail: item.detail,
    severity: INBOX_SEVERITY[item.tone],
    owner: item.ownerId,
    dueAt: item.dueAt,
    observedAt: item.createdAt,
    snoozed: isActiveTriageSnooze(item, now),
    workspaceKey: resolveWorkspaceKey(route, item.workspace),
    workspaceLabel: item.workspace ?? "Unspecified",
    route,
    group: attentionGroupForInboxItem(item),
    breakFacts: item.kind === "ReconciliationBreak" && item.breakId
      ? { amount: knownAmount(item.amount?.valueExact ?? item.amount?.value, item.amount?.currency), fundAccountId: item.fundAccountId ?? null }
      : null,
    ...(item.kind === "PaymentApproval" && SINGLE_PAYMENT_ID.test(item.workItemId)
      ? { paymentAmount: knownAmount(item.amount?.valueExact ?? item.amount?.value, item.amount?.currency) }
      : {})
  };
}

const WORK_ITEM_SIGNAL_PREFIX = "work-item:";

/**
 * Merge only exact identities. A reconciliation run can have many breaks, and the inbox's
 * normalized work item id cannot safely be reversed to recover a break id. Keep the inbox
 * item as the primary source for filtering, commands, assignment and personal snoozes.
 */
export function buildAttentionItems(
  workspaceSignals: readonly AppShellOperatorFocusItem[],
  inboxItems: readonly OperatorTriageItem[] | null | undefined,
  now = Date.now()
): AttentionItem[] {
  const signals = new Map(workspaceSignals.map((signal) => [signal.id, signal]));
  const inbox = (inboxItems ?? []).map((item) => {
    signals.delete(WORK_ITEM_SIGNAL_PREFIX + item.workItemId);
    const entry = attentionItemFromInbox(item, now);
    if (item.kind !== "ReconciliationBreak" || !item.runId || !item.breakId) return entry;

    const key = reconciliationBreakKey({ runId: item.runId, breakId: item.breakId });
    const signal = signals.get(key);
    if (!signal?.reconciliationBreak) return entry;
    const account = signal.reconciliationBreak.fundAccountId;
    if (account && item.fundAccountId && account.toLowerCase() !== item.fundAccountId.toLowerCase()) return entry;

    signals.delete(key);
    const workspace = attentionItemFromWorkspaceSignal(signal);
    const severity = attentionSeverityRank(workspace.severity) < attentionSeverityRank(entry.severity)
      ? workspace.severity : entry.severity;
    return {
      ...entry,
      workspaceSignalId: key,
      sourceLabel: `${workspace.sourceLabel} · ${entry.sourceLabel}`,
      label: workspace.label,
      detail: workspace.detail,
      workspaceKey: workspace.workspaceKey,
      workspaceLabel: workspace.workspaceLabel,
      route: account || !item.fundAccountId ? workspace.route : entry.route,
      breakFacts: {
        amount: workspace.breakFacts?.amount ?? entry.breakFacts?.amount ?? null,
        fundAccountId: account ?? item.fundAccountId ?? null
      },
      severity,
      snoozed: severity !== "blocked" && entry.snoozed
    };
  });
  return [...Array.from(signals.values(), attentionItemFromWorkspaceSignal), ...inbox];
}

export interface AttentionCounts {
  /** Every item that needs attention: the count beside Today and in the queue's "All" filter. */
  total: number;
  bySource: Record<AttentionItemSource, number>;
  /** The same items split by owning workspace. An item with no known workspace counts in `total` only. */
  byWorkspace: Partial<Record<WorkspaceKey, number>>;
  /** The worst severity among each workspace's counted items. */
  severityByWorkspace: Partial<Record<WorkspaceKey, "blocked" | "action">>;
}

/** Counts a list with the one rule. Pass a filtered list to count a filtered view. */
export function countAttention(items: readonly AttentionItem[]): AttentionCounts {
  const counts: AttentionCounts = {
    total: 0,
    bySource: { workspace: 0, inbox: 0 },
    byWorkspace: {},
    severityByWorkspace: {}
  };
  for (const item of items) {
    if (!needsAttention(item)) {
      continue;
    }
    counts.total += 1;
    counts.bySource[item.source] += 1;
    if (item.workspaceKey) {
      counts.byWorkspace[item.workspaceKey] = (counts.byWorkspace[item.workspaceKey] ?? 0) + 1;
      if (item.severity === "blocked" || !counts.severityByWorkspace[item.workspaceKey]) {
        counts.severityByWorkspace[item.workspaceKey] = item.severity === "blocked" ? "blocked" : "action";
      }
    }
  }
  return counts;
}

function resolveWorkspaceKey(route: string | null, workspaceLabel: string | null | undefined): WorkspaceKey | null {
  const pathname = (route ?? "").split(/[?#]/, 1)[0].replace(/^\/workstation(?=\/)/, "");
  const segment = pathname.split("/").filter(Boolean)[0];
  if (segment) {
    const key = normalizeWorkspacePath(pathname);
    // normalizeWorkspacePath falls back to Trading for an unknown root; only trust a real match.
    if (key !== "trading" || segment === "trading") {
      return key;
    }
  }
  const label = (workspaceLabel ?? "").trim().toLowerCase();
  return WORKSPACES.find((workspace) => workspace.label.toLowerCase() === label)?.key ?? null;
}
