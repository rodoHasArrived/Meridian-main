/**
 * What an attention item asks of the operator. Today lists its queue in this order, and the count
 * rule in {@link file://./attention-items.ts} leaves `setup` out: an integration nobody has set up
 * is not a problem. Groups come from ids and kinds, never from the wording of a title.
 */
import type { AppShellOperatorFocusItem } from "@/app-shell.workflow-continuity-types";
import type { OperatorTriageItem } from "@/lib/operator-inbox-triage";
import type { OperatorWorkItemKind } from "@/types";

export type AttentionGroup = "decide" | "approval" | "notWorking" | "setup";

export const ATTENTION_GROUPS: readonly AttentionGroup[] = ["decide", "approval", "notWorking", "setup"];

export const ATTENTION_GROUP_LABELS: Record<AttentionGroup, string> = {
  decide: "Decide",
  approval: "Waiting for approval",
  notWorking: "Not working",
  setup: "Setup you have not started"
};

export function attentionGroupRank(group: AttentionGroup): number {
  return ATTENTION_GROUPS.indexOf(group);
}

const KIND_GROUP: Record<OperatorWorkItemKind, AttentionGroup> = {
  ReconciliationBreak: "decide",
  SecurityMasterCoverage: "decide",
  DiscoveryMembershipChange: "decide",
  StrategyRunReview: "decide",
  PromotionReview: "approval",
  ReportPackApproval: "approval",
  LedgerPeriodClose: "approval",
  RiskEscalationApproval: "approval",
  BackupRecovery: "notWorking",
  PaperReplay: "notWorking",
  BrokerageSync: "notWorking",
  ProviderTrustGate: "notWorking",
  ExecutionControl: "notWorking",
  BrokerExecutionReconciliation: "notWorking",
  RunEvidenceGap: "notWorking",
  BackupRecovery: "notWorking"
};

/** Items of a decision kind that report a failed read or check, so there is nothing to decide yet. */
const FAILED_CHECK_ID = /^reconciliation-policy(-|$)|-unavailable$/;
const TRUST_SIGNOFF_ID = "dk1-operator-signoff-pending";

export function attentionGroupForWorkItem(workItemId: string, kind: OperatorWorkItemKind | null | undefined): AttentionGroup {
  if (workItemId === TRUST_SIGNOFF_ID) return "approval";
  if (FAILED_CHECK_ID.test(workItemId)) return "notWorking";
  return (kind && KIND_GROUP[kind]) || "decide";
}

export function attentionGroupForInboxItem(item: Pick<OperatorTriageItem, "workItemId" | "kind">): AttentionGroup {
  return attentionGroupForWorkItem(item.workItemId, item.kind);
}

const NOT_WORKING_SIGNAL = /^(provider|workspace-error|trading-gate|trading-replay|trading-control|brokerage-sync|backfill|data-export):/;
const APPROVAL_GATE = /^trading-gate:(promotion|report-pack)/;
const WORK_ITEM_SIGNAL = /^work-item:/;

export function attentionGroupForSignal(item: Pick<AppShellOperatorFocusItem, "id" | "setupNotStarted" | "workItemKind">): AttentionGroup {
  if (item.setupNotStarted) return "setup";
  if (WORK_ITEM_SIGNAL.test(item.id)) return attentionGroupForWorkItem(item.id.replace(WORK_ITEM_SIGNAL, ""), item.workItemKind);
  if (APPROVAL_GATE.test(item.id)) return "approval";
  return NOT_WORKING_SIGNAL.test(item.id) ? "notWorking" : "decide";
}
