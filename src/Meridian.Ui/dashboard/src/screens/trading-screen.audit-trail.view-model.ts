import { executionEventLabel, formatEnumLabel } from "@/lib/display-labels";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
/**
 * Presentation logic for the execution audit trail panel.
 *
 * The panel's job is to make a governed action trail readable *and* to make gaps
 * in it visible: the server chains each entry to the previous one, so a missing
 * link is a finding, not a rendering detail.
 */

import type { AuditTrailExplorerResult, AuditTrailTimelineEntry } from "@/types/execution-audit.types";

export type AuditTrailTone = "default" | "success" | "warning" | "danger";

export interface AuditTrailRowViewModel {
  auditId: string;
  occurredAt: string;
  objectLabel: string;
  actionLabel: string;
  outcome: string;
  outcomeTone: AuditTrailTone;
  actor: string;
  context: string;
  ledgerLabel: string;
  ledgerTone: AuditTrailTone;
  evidenceRoute: string | null;
  /**
   * The run and OMS client order id of an order event, so the row can open the decision that
   * placed the order. Null for an event that names no run or no order.
   */
  decisionTimeline: { runId: string; clientOrderId: string } | null;
  ariaLabel: string;
}

export interface AuditTrailPanelViewModel {
  rows: AuditTrailRowViewModel[];
  countLabel: string;
  truncated: boolean;
  truncationNotice: string | null;
  asOfLabel: string;
  emptyState: string;
}

/** Outcomes the execution audit trail records for a rejected or failed action. */
const FAILED_OUTCOMES = new Set(["failed", "rejected", "denied", "error", "blocked"]);
const WARNING_OUTCOMES = new Set(["partial", "warning", "retried", "cancelled", "canceled", "timedout"]);

export function buildAuditTrailPanelViewModel(
  result: AuditTrailExplorerResult | null,
  limit: number
): AuditTrailPanelViewModel {
  if (!result) {
    return {
      rows: [],
      countLabel: VALUE_STATE_LABELS.unavailable,
      truncated: false,
      truncationNotice: null,
      asOfLabel: "Not loaded",
      emptyState: "Audit trail has not loaded."
    };
  }

  const truncated = result.totalMatched > result.returned;
  return {
    rows: result.entries.map(buildAuditTrailRow),
    countLabel: `${result.returned} of ${result.totalMatched}`,
    truncated,
    truncationNotice: truncated
      ? `Showing the ${result.returned} most recent of ${result.totalMatched} matches. Narrow the filters or raise the limit above ${limit} to see the rest.`
      : null,
    asOfLabel: Number.isFinite(Date.parse(result.asOf)) ? formatTimestamp(result.asOf, { precision: "second" }) : result.asOf,
    emptyState: "No audit entries match these filters."
  };
}

export function buildAuditTrailRow(entry: AuditTrailTimelineEntry): AuditTrailRowViewModel {
  const outcomeTone = auditOutcomeTone(entry.outcome);
  const context = [entry.symbol, entry.runId, entry.correlationId, entry.reason]
    .filter((value): value is string => Boolean(value && value.trim()))
    .join(" · ");

  return {
    auditId: entry.auditId,
    occurredAt: entry.occurredAt,
    objectLabel: `${formatEnumLabel(entry.objectKind)} ${entry.objectId}`,
    actionLabel: `${formatEnumLabel(entry.category)} · ${executionEventLabel(entry.action)}`,
    outcome: executionEventLabel(entry.outcome),
    outcomeTone,
    actor: entry.actor ?? "System",
    context: context || entry.message || VALUE_STATE_LABELS.unavailable,
    ledgerLabel: auditLedgerLabel(entry),
    ledgerTone: auditLedgerTone(entry),
    evidenceRoute: entry.evidenceRoute ?? null,
    decisionTimeline: decisionTimelineTarget(entry),
    ariaLabel: `${entry.category} ${entry.action} on ${entry.objectKind} ${entry.objectId}, outcome ${entry.outcome}, by ${entry.actor ?? "system"}`
  };
}

/** An order event of a run links to the decision behind the order; anything else links nowhere. */
export function decisionTimelineTarget(entry: AuditTrailTimelineEntry): { runId: string; clientOrderId: string } | null {
  const runId = entry.runId?.trim();
  const clientOrderId = entry.orderId?.trim();
  return runId && clientOrderId ? { runId, clientOrderId } : null;
}

export function auditOutcomeTone(outcome: string): AuditTrailTone {
  const normalized = outcome.trim().toLowerCase();
  if (FAILED_OUTCOMES.has(normalized)) {
    return "danger";
  }
  if (WARNING_OUTCOMES.has(normalized)) {
    return "warning";
  }

  return normalized ? "success" : "default";
}

/**
 * An entry that carries no ledger hash is reported as unchained rather than as
 * verified: silence about the chain would read as a clean chain.
 */
export function auditLedgerLabel(entry: AuditTrailTimelineEntry): string {
  if (!entry.currentActionHash) {
    return "Unchained";
  }

  const sequence = entry.actionLedgerSequence === null || entry.actionLedgerSequence === undefined
    ? "no sequence"
    : `#${entry.actionLedgerSequence}`;

  if (entry.actionLedgerStatus === "WalRetainedPublicSummary") {
    return `Retained public summary ${sequence}`;
  }

  return `${executionEventLabel(entry.actionLedgerStatus, "Recorded")} ${sequence}`;
}

export function auditLedgerTone(entry: AuditTrailTimelineEntry): AuditTrailTone {
  if (!entry.currentActionHash) {
    return "warning";
  }

  const status = (entry.actionLedgerStatus ?? "").trim().toLowerCase();
  if (status === "walretainedpublicsummary") {
    return "default";
  }
  if (status === "broken" || status === "mismatch" || status === "tampered") {
    return "danger";
  }

  return "success";
}
