import type { OperatorWorkItem, TradingAcceptanceGate } from "@/types";

/**
 * What each readiness gate is about, keyed by the title an older host sends whether or not the gate
 * passes. Current hosts already title a failing gate by its problem, and that title is kept.
 */
const PASS_TITLE_SUBJECT: Record<string, string> = {
  "Session active": "Paper session",
  "Replay verified": "Replay check",
  "Risk state explainable": "Risk evidence",
  "Risk rules healthy": "Risk rule check",
  "Promotion trace complete": "Promotion decision",
  "DK1 trust gate": "Provider trust check",
  "Report pack lineage": "Report pack evidence",
  "Reconciliation policy": "Reconciliation check",
  "Brokerage sync": "Brokerage sync",
  "Broker execution reconciliation": "Broker order check",
  "Broker portfolio synchronization": "Broker portfolio sync"
};

/** A gate's title. A gate that is not passing is never titled by the condition it should meet. */
export function gateLabel(gate: Pick<TradingAcceptanceGate, "label" | "status">): string {
  const subject = PASS_TITLE_SUBJECT[gate.label];
  if (gate.status === "Ready" || !subject) return gate.label;
  return gate.status === "Blocked" ? `${subject} blocked` : gate.status === "ReviewRequired" ? `${subject} needs review` : `${subject} not done`;
}

/** Readiness-console checkpoints that are not passing and have no gate to name the problem. */
const CHECKPOINT_NOT_MET: Record<string, string> = {
  "session-active": "Paper session not confirmed",
  "replay-verified": "Replay not confirmed",
  "risk-control-explainable": "Risk controls not confirmed",
  "promotion-trace-complete": "Promotion decision not confirmed",
  "live-operation-ready": "Not ready for live operation",
  "brokerage-sync": "Brokerage sync not confirmed",
  "broker-execution-reconciliation": "Broker orders not confirmed",
  "reconciliation-clear": "Reconciliation not clear",
  "report-pack-ready": "Report pack approval not ready",
  "operator-work-items": "Operator work items still open"
};

export function checkpointLabel(id: string, passLabel: string, passing: boolean, gate?: Pick<TradingAcceptanceGate, "label" | "status">): string {
  return passing ? passLabel : gate ? gateLabel(gate) : CHECKPOINT_NOT_MET[id] ?? passLabel;
}

/**
 * The server raises a work item from the same evaluation as each gate. These are the work item id
 * families that state the same cause, so the pair is one thing to do and is listed once.
 */
const GATE_WORK_ITEM_FAMILIES: Record<string, readonly string[]> = {
  session: ["paper-session-"],
  // With no session there is nothing to replay: the missing session is the cause of both.
  replay: ["paper-replay-", "paper-session-"],
  "audit-controls": ["execution-circuit-breaker-open", "execution-audit-empty", "execution-evidence-incomplete", "execution-manual-overrides-open"],
  "risk-rules": ["risk-rule-"],
  promotion: ["promotion-decision-missing", "promotion-trace-incomplete"],
  "dk1-trust": ["dk1-"],
  "report-pack": ["report-pack-lineage"],
  reconciliation: ["reconciliation-policy"],
  "brokerage-sync": ["brokerage-sync-"],
  "broker-execution-reconciliation": ["broker-execution-reconciliation"]
};

const TONE_FOR_STATUS: Record<TradingAcceptanceGate["status"], number> = { Ready: 0, Unknown: 1, ReviewRequired: 1, Blocked: 2 };
const TONE_RANK: Record<OperatorWorkItem["tone"], number> = { Success: 0, Info: 0, Warning: 1, Critical: 2 };

/** True when a listed work item already states this gate's problem at least as severely. */
export function gateCoveredByWorkItem(gate: TradingAcceptanceGate, workItems: readonly OperatorWorkItem[]): boolean {
  const families = GATE_WORK_ITEM_FAMILIES[gate.gateId] ?? [];
  return workItems.some((item) => TONE_RANK[item.tone] >= TONE_FOR_STATUS[gate.status]
    && families.some((family) => item.workItemId.startsWith(family)));
}
