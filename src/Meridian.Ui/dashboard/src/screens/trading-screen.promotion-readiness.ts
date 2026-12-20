import type { ApprovePromotionRequest } from "@/lib/api";
import type {
  PromotionApprovalReadiness,
  PromotionEvaluationResult,
  PromotionReadinessEvidenceState
} from "@/types";
import {
  buildPromotionApprovalRequest,
  livePromotionApprovalChecklist,
  type PromotionGateForm
} from "@/screens/trading-screen.promotion-evidence";

/**
 * Pure presentation of the server's approval readiness read. The server owns which items a
 * promotion requires and what makes a reference acceptable; this module only words its answer.
 */

const ITEM_LABELS: Record<string, string> = {
  DK1_TRUST_PACKET_REVIEWED: "DK1 data trust",
  RUN_LINEAGE_REVIEWED: "Run lineage",
  PORTFOLIO_LEDGER_CONTINUITY_REVIEWED: "Portfolio/Ledger continuity",
  RISK_CONTROLS_REVIEWED: "Risk controls",
  PAPER_VALIDATION_REVIEWED: "Paper validation",
  RECONCILIATION_EVIDENCE_REVIEWED: "Reconciliation evidence",
  BROKER_EXECUTION_RECONCILIATION_REVIEWED: "Broker order parity",
  ACCOUNTING_RECORDS_REVIEWED: "Accounting records",
  GOVERNED_REPORTING_REVIEWED: "Reporting",
  GOVERNANCE_SIGNOFF_REVIEWED: "Governance sign-off",
  EXCEPTION_HANDLING_REVIEWED: "Exception handling",
  ROLLBACK_KILL_SWITCH_REVIEWED: "Rollback/kill-switch",
  AUDIT_RETENTION_REVIEWED: "Audit retention",
  LIVE_OVERRIDE_REVIEWED: "Live override",
  PAPER_EXECUTION_MODEL_REVIEWED: "Paper execution model"
};

const EVIDENCE_LABELS: Record<PromotionReadinessEvidenceState, string> = {
  Missing: "No reference",
  Invalid: "Refused",
  Accepted: "Accepted"
};

export type PromotionReadinessTone = "success" | "warning" | "danger" | "info";

export interface PromotionReadinessGateRow {
  code: string;
  label: string;
  blocked: boolean;
  statusLabel: string;
  reasons: string[];
}

export interface PromotionReadinessItemRow {
  item: string;
  label: string;
  ready: boolean;
  evidence: PromotionReadinessEvidenceState;
  evidenceLabel: string;
  /** What to do about the item, or null when nothing is outstanding. */
  detail: string | null;
  reference: string | null;
}

export interface PromotionReadinessPanelModel {
  phase: "idle" | "checking" | "error" | "stale" | "ready" | "blocked";
  tone: PromotionReadinessTone;
  title: string;
  detail: string;
  canCheck: boolean;
  checkLabel: string;
  checkDisabledReason: string | null;
  gates: PromotionReadinessGateRow[];
  items: PromotionReadinessItemRow[];
  outstandingCount: number;
  unusedEvidenceReferences: string[];
  /** When the shown answer was computed, or null when no answer is shown. */
  checkedAt: string | null;
}

/**
 * The draft the server checks: what Confirm promote would send now. The browser acknowledges
 * every checklist item when the reviewer confirms, so the draft acknowledges them all and the
 * read reports the evidence under each. Extra acknowledgements are ignored for a paper target.
 */
export function buildPromotionReadinessDraft(
  form: PromotionGateForm,
  evaluation: PromotionEvaluationResult | null
): ApprovePromotionRequest {
  return {
    ...buildPromotionApprovalRequest(form, evaluation),
    approvalChecklist: [...livePromotionApprovalChecklist]
  };
}

export function promotionReadinessDraftKey(draft: ApprovePromotionRequest): string {
  return JSON.stringify(draft);
}

export function humanizePromotionItem(item: string): string {
  const known = ITEM_LABELS[item];
  if (known) return known;
  const words = item.replace(/_REVIEWED$/u, "").split("_").filter(Boolean).join(" ").toLowerCase();
  return words ? words.charAt(0).toUpperCase() + words.slice(1) : item;
}

/** A server answer missing its lists is treated as no answer, never as "nothing outstanding". */
export function isPromotionApprovalReadiness(value: unknown): value is PromotionApprovalReadiness {
  const candidate = value as Partial<PromotionApprovalReadiness> | null | undefined;
  return Boolean(candidate) && typeof candidate?.runId === "string" && typeof candidate.canApprove === "boolean"
    && Array.isArray(candidate.gates) && Array.isArray(candidate.items);
}

export function buildPromotionReadinessPanel({
  runId,
  readiness,
  checkedKey,
  currentKey,
  busy,
  errorText
}: {
  runId: string;
  readiness: PromotionApprovalReadiness | null;
  /** Key of the draft the retained answer was computed for. */
  checkedKey: string | null;
  currentKey: string;
  busy: boolean;
  errorText: string | null;
}): PromotionReadinessPanelModel {
  const trimmedRunId = runId.trim();
  const canCheck = !busy && Boolean(trimmedRunId);
  const base = {
    canCheck,
    checkLabel: busy ? "Checking…" : "Check this approval",
    checkDisabledReason: busy ? "The approval check is running." : trimmedRunId ? null : "Enter a run id to check its approval."
  };
  const current = readiness && readiness.runId === trimmedRunId ? readiness : null;
  const gates = (current?.gates ?? []).map((gate) => ({
    code: gate.code,
    label: gate.label,
    blocked: gate.status === "Blocked",
    statusLabel: gate.status === "Blocked" ? "Blocked" : "Passed",
    reasons: gate.reasons ?? []
  }));
  const items = (current?.items ?? []).map((item): PromotionReadinessItemRow => ({
    item: item.item,
    label: humanizePromotionItem(item.item),
    ready: item.ready,
    evidence: item.evidence,
    evidenceLabel: EVIDENCE_LABELS[item.evidence] ?? item.evidence,
    detail: item.evidence === "Missing"
      ? `Add ${item.item}:<retained reference> to the evidence references.`
      : item.problems.length > 0
        ? item.problems.join("; ")
        : item.acknowledged ? null : "Not acknowledged in this draft.",
    reference: item.evidenceReference
  }));
  const outstandingCount = items.filter((item) => !item.ready).length + gates.filter((gate) => gate.blocked).length;
  const lists = { gates, items, outstandingCount, unusedEvidenceReferences: current?.unusedEvidenceReferences ?? [], checkedAt: current?.checkedAt ?? null };

  if (busy) {
    return { ...base, ...lists, phase: "checking", tone: "info", title: "Checking this approval", detail: "The server is running the approval checks over the draft. Nothing is being decided." };
  }
  if (errorText) {
    return { ...base, gates: [], items: [], outstandingCount: 0, unusedEvidenceReferences: [], checkedAt: null, phase: "error", tone: "danger", title: "Approval check unavailable", detail: `${errorText} No approval readiness is known; an earlier answer is not shown.` };
  }
  if (!current) {
    return {
      ...base, ...lists, phase: "idle", tone: "info", title: "Approval not checked",
      detail: "Check this approval to see every item the server would refuse, before writing a decision. Checking decides nothing and records nothing."
    };
  }
  if (checkedKey !== currentKey) {
    return {
      ...base, ...lists, phase: "stale", tone: "warning", title: "The draft changed after this check",
      detail: "The answer below is for an earlier draft. Check again before relying on it."
    };
  }
  if (current.canApprove) {
    return {
      ...base, ...lists, phase: "ready", tone: "success", title: "Nothing would refuse this approval",
      detail: "Every gate passed and every item has accepted evidence when this was checked. An override, a circuit breaker or trust evidence can change afterwards. This is not an approval: Confirm promote runs the checks again and records the decision."
    };
  }
  return {
    ...base, ...lists, phase: "blocked", tone: "danger",
    title: outstandingCount === 1 ? "1 thing would refuse this approval" : `${outstandingCount} things would refuse this approval`,
    detail: current.firstBlocker ? `First refusal: ${current.firstBlocker}` : "The server reported a refusal without a reason."
  };
}
