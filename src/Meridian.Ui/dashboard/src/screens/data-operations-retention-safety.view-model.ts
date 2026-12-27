/**
 * Presentation logic for the market-data retention safety panel on Data → Storage assurance.
 *
 * The host decides every disposal; nothing here changes an answer the host gave. These helpers
 * only label the host's decisions, say where the retention period came from, validate a hold
 * before it is sent, and turn blocking references into links where Meridian has a page for them.
 */

import { formatNumber } from "@/lib/format";
import { formatBytes, type MaintenanceTone } from "@/screens/data-operations-maintenance.view-model";
import type {
  MarketDataDispositionDecision,
  MarketDataDispositionItem,
  MarketDataDispositionPreview,
  MarketDataDispositionReceipt,
  MarketDataDispositionReceiptLog,
  MarketDataPreservationHold,
  MarketDataPreservationHoldRequest,
  MarketDataRetentionPolicyAuthority
} from "@/types/market-data-lifecycle.types";

export type RetentionTone = MaintenanceTone;

const DECISION_LABELS: Record<MarketDataDispositionDecision, string> = {
  Eligible: "Eligible for disposal",
  BlockedByPreservationHold: "Preserved by hold",
  BlockedByRetainedDependency: "Preserved for retained work",
  BlockedByIncompleteCoverage: "Preserved: dependents unknown",
  BlockedByUnreadableHoldRegister: "Preserved: hold register unreadable",
  BlockedByUnidentifiedScope: "Preserved: scope unidentified"
};

const AUTHORITY_LABELS: Record<MarketDataRetentionPolicyAuthority, string> = {
  HostConfiguration: "Host configuration",
  MaintenanceScheduleOverride: "Maintenance schedule override",
  ImplicitDefault: "Built-in fallback (not configured)",
  OperatorWhatIf: "What-if (not host policy)",
  OrphanCleanup: "Orphan cleanup (not a retention period)"
};

export function dispositionDecisionLabel(decision: string): string {
  return DECISION_LABELS[decision as MarketDataDispositionDecision] ?? `Unrecognised decision (${decision})`;
}

/** Eligible is the only decision that lets the sweep delete; anything unrecognised is treated as needing attention. */
export function dispositionDecisionTone(decision: string): RetentionTone {
  switch (decision) {
    case "Eligible":
      return "warning";
    case "BlockedByPreservationHold":
    case "BlockedByRetainedDependency":
      return "success";
    case "BlockedByIncompleteCoverage":
    case "BlockedByUnreadableHoldRegister":
    case "BlockedByUnidentifiedScope":
      return "danger";
    default:
      return "danger";
  }
}

export function retentionAuthorityLabel(authority: string): string {
  return AUTHORITY_LABELS[authority as MarketDataRetentionPolicyAuthority] ?? `Unrecognised authority (${authority})`;
}

export function isHostAttestedAuthority(authority: string): boolean {
  return authority === "HostConfiguration" || authority === "MaintenanceScheduleOverride";
}

export interface RetentionPreviewMetric {
  id: string;
  label: string;
  value: string;
  detail: string;
  tone: RetentionTone;
}

export function buildRetentionPreviewMetrics(preview: MarketDataDispositionPreview): RetentionPreviewMetric[] {
  const sourcesUnavailable = preview.coverage.filter((source) => source.status !== "Complete").length;
  const coverageDetail = preview.coverage.length === 0
    ? "No dependency source is registered on this host, so nothing can be shown to be unused."
    : sourcesUnavailable > 0
      ? `${sourcesUnavailable} of ${preview.coverage.length} dependency sources could not be read.`
      : `${preview.coverage.length} dependency source${preview.coverage.length === 1 ? "" : "s"} read completely.`;

  return [
    {
      id: "policy",
      label: "Retention period",
      value: `${preview.policy.retentionDays} days`,
      detail: retentionAuthorityLabel(preview.policy.authority),
      tone: isHostAttestedAuthority(preview.policy.authority) ? "default" : "warning"
    },
    {
      id: "eligible",
      label: "Eligible for disposal",
      value: String(preview.eligibleCount),
      detail: `${formatBytes(preview.eligibleBytes)} the next retention run may delete`,
      tone: preview.eligibleCount > 0 ? "warning" : "default"
    },
    {
      id: "preserved",
      label: "Preserved",
      value: String(preview.blockedCount),
      detail: `${formatBytes(preview.blockedBytes)} kept by holds, retained work or unknowns`,
      tone: "default"
    },
    {
      id: "coverage",
      label: "Dependency coverage",
      value: preview.dependencyCoverageComplete ? "Complete" : "Incomplete",
      detail: coverageDetail,
      tone: preview.dependencyCoverageComplete ? "success" : "danger"
    }
  ];
}

export interface DecisionCount {
  decision: string;
  label: string;
  count: number;
  tone: RetentionTone;
}

/** Counts per decision over the returned items, in the order the host declares them. */
export function countDispositionDecisions(items: readonly MarketDataDispositionItem[]): DecisionCount[] {
  const counts = new Map<string, number>();
  for (const item of items) {
    counts.set(item.decision, (counts.get(item.decision) ?? 0) + 1);
  }

  const declared = Object.keys(DECISION_LABELS);
  return [...counts.entries()]
    .sort(([left], [right]) => rank(declared, left) - rank(declared, right))
    .map(([decision, count]) => ({
      decision,
      label: dispositionDecisionLabel(decision),
      count,
      tone: dispositionDecisionTone(decision)
    }));
}

function rank(declared: readonly string[], decision: string): number {
  const index = declared.indexOf(decision);
  return index < 0 ? declared.length : index;
}

export function describePartitionScope(item: MarketDataDispositionItem): string {
  const symbol = item.scope.symbol ?? "Unknown symbol";
  const eventType = item.scope.eventType ? ` · ${item.scope.eventType}` : "";
  const period = item.scope.periodStart && item.scope.periodEnd
    ? item.scope.periodStart === item.scope.periodEnd
      ? item.scope.periodStart
      : `${item.scope.periodStart} – ${item.scope.periodEnd}`
    : "period unknown";
  return `${symbol}${eventType} · ${period}`;
}

export interface BlockingReferenceView {
  id: string;
  /** Display copy; the identifier itself stays in {@link id} (shown as a tooltip). */
  label: string;
  /** Workstation route that opens the referenced record, when Meridian has one. */
  href: string | null;
}

const STRATEGY_RUN_PREFIX = "strategy-run:";

/**
 * Retained-backtest dependents are reported as `strategy-run:{runId}`; those open the run.
 * Hold ids are listed in the hold register on the same panel. Any other reference is shown
 * verbatim, without a link, rather than guessed at.
 */
export function describeBlockingReference(reference: string, holds: readonly MarketDataPreservationHold[]): BlockingReferenceView {
  if (reference.startsWith(STRATEGY_RUN_PREFIX)) {
    const runId = reference.slice(STRATEGY_RUN_PREFIX.length);
    return { id: reference, label: "Retained backtest run", href: `/strategy/promotions?runId=${encodeURIComponent(runId)}` };
  }

  const hold = holds.find((candidate) => candidate.holdId === reference);
  if (hold) {
    return { id: reference, label: `Hold: ${hold.reason}`, href: null };
  }

  return { id: reference, label: "Other retained record", href: null };
}

export interface HoldFormInput {
  reason: string;
  symbols: string;
  from: string;
  to: string;
  eventTypes: string;
}

export const EMPTY_HOLD_FORM: HoldFormInput = { reason: "", symbols: "", from: "", to: "", eventTypes: "" };

export type HoldFormResult =
  | { ok: true; request: MarketDataPreservationHoldRequest; scopeSummary: string }
  | { ok: false; error: string };

const ISO_DATE = /^\d{4}-\d{2}-\d{2}$/;

export function splitList(value: string): string[] {
  const seen = new Set<string>();
  const result: string[] = [];
  for (const raw of value.split(/[\s,;]+/)) {
    const entry = raw.trim();
    if (entry && !seen.has(entry.toUpperCase())) {
      seen.add(entry.toUpperCase());
      result.push(entry);
    }
  }
  return result;
}

/**
 * Builds the place-hold request. The host validates again; this only catches the mistakes that
 * would otherwise produce a broader hold than the operator meant, or a request the host refuses.
 */
export function buildHoldRequest(input: HoldFormInput): HoldFormResult {
  const reason = input.reason.trim();
  if (!reason) {
    return { ok: false, error: "Give a reason. The host records it with the hold and it is required to release it later." };
  }

  const from = input.from.trim();
  const to = input.to.trim();
  if (from && !ISO_DATE.test(from)) {
    return { ok: false, error: "From must be a date (YYYY-MM-DD)." };
  }
  if (to && !ISO_DATE.test(to)) {
    return { ok: false, error: "To must be a date (YYYY-MM-DD)." };
  }
  if (from && to && from > to) {
    return { ok: false, error: "From must be on or before To." };
  }

  const symbols = splitList(input.symbols).map((symbol) => symbol.toUpperCase());
  const eventTypes = splitList(input.eventTypes);
  const request: MarketDataPreservationHoldRequest = {
    reason,
    symbols,
    from: from || null,
    to: to || null,
    eventTypes
  };
  return { ok: true, request, scopeSummary: describeHoldScope(request) };
}

export function describeHoldScope(hold: Pick<MarketDataPreservationHold, "symbols" | "from" | "to" | "eventTypes"> | MarketDataPreservationHoldRequest): string {
  const symbols = hold.symbols && hold.symbols.length > 0 ? hold.symbols.join(", ") : "every symbol";
  const eventTypes = hold.eventTypes && hold.eventTypes.length > 0 ? hold.eventTypes.join(", ") : "every event type";
  const from = hold.from ?? null;
  const to = hold.to ?? null;
  const period = from && to ? `${from} to ${to}` : from ? `from ${from} onward` : to ? `up to ${to}` : "all dates";
  return `${symbols} · ${eventTypes} · ${period}`;
}

export interface ReceiptRowView {
  receiptId: string;
  executionId: string;
  phase: string;
  recordedAtUtc: string;
  policyLabel: string;
  fileCount: number;
  deletedCount: number;
  deletedBytes: number;
  preservedCount: number;
  interrupted: boolean;
  note: string;
  files: MarketDataDispositionReceipt["files"];
}

export function buildReceiptRows(log: MarketDataDispositionReceiptLog): ReceiptRowView[] {
  const interrupted = new Set(log.interruptedReceiptIds);
  return log.receipts.map((receipt) => {
    const deleted = receipt.files.filter((file) => file.outcome === "Deleted");
    const limit = receipt.policy.maxTotalBytes;
    const rule = limit == null
      ? `${receipt.policy.retentionDays} days`
      : `Storage limit of ${formatNumber(limit)} bytes`;
    return {
      receiptId: receipt.receiptId,
      executionId: receipt.executionId,
      phase: receipt.phase,
      recordedAtUtc: receipt.recordedAtUtc,
      policyLabel: `${rule} · ${retentionAuthorityLabel(receipt.policy.authority)}`,
      fileCount: receipt.files.length,
      deletedCount: deleted.length,
      deletedBytes: deleted.reduce((total, file) => total + file.sizeBytes, 0),
      preservedCount: receipt.preservedCount,
      interrupted: receipt.phase === "Intent" && interrupted.has(receipt.receiptId),
      note: receipt.note,
      files: receipt.files
    };
  });
}

/** Parses a what-if period: blank means "use the host's policy"; anything else must be a whole number of days ≥ 1. */
export function parseWhatIfDays(value: string): { ok: true; days: number | undefined } | { ok: false; error: string } {
  const trimmed = value.trim();
  if (!trimmed) {
    return { ok: true, days: undefined };
  }
  if (!/^\d+$/.test(trimmed) || Number(trimmed) < 1) {
    return { ok: false, error: "A what-if period must be a whole number of days, at least 1." };
  }
  return { ok: true, days: Number(trimmed) };
}
