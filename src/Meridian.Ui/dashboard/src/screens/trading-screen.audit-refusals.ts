import { formatEnumLabel } from "@/lib/display-labels";
import { refusingRules } from "@/screens/execution-journey.risk-checks";
import type { AuditTrailExplorerResult, AuditTrailTimelineEntry } from "@/types/execution-audit.types";

export interface RefusalCount { rule: string; label: string; orders: number }

export interface RefusalSummary {
  counts: RefusalCount[];
  /** Orders with at least one refusing rule recorded. An order several rules stopped counts once here. */
  orders: number;
  /** Refused orders whose entry names no rule: another control stopped them, or the broker did. */
  withoutRule: number;
  /** Oldest and newest entry counted; null when nothing was. */
  from: string | null;
  to: string | null;
  /** True when older matching entries exist that were not loaded, so the counts are partial. */
  partial: boolean;
}

const isRefusal = (entry: AuditTrailTimelineEntry) => entry.objectKind === "Order"
  && (entry.action === "OrderRejected" || refusingRules(entry.metadata).length > 0);

export const entryNamesRule = (entry: AuditTrailTimelineEntry, rule: string) => refusingRules(entry.metadata).includes(rule);

/** Which rules stopped orders, most often first, over the loaded entries only. */
export function summarizeRefusals(result: AuditTrailExplorerResult): RefusalSummary {
  const refusals = result.entries.filter(isRefusal);
  const byRule = new Map<string, Set<string>>();
  const named = new Set<string>();
  for (const entry of refusals) {
    const order = entry.orderId ?? entry.objectId;
    for (const rule of refusingRules(entry.metadata)) {
      byRule.set(rule, (byRule.get(rule) ?? new Set()).add(order));
      named.add(order);
    }
  }
  const all = new Set(refusals.map((entry) => entry.orderId ?? entry.objectId));
  const times = refusals.map((entry) => entry.occurredAt).filter((value) => Number.isFinite(Date.parse(value)))
    .sort((left, right) => Date.parse(left) - Date.parse(right));
  return {
    counts: [...byRule].map(([rule, orders]) => ({ rule, label: formatEnumLabel(rule), orders: orders.size }))
      .sort((left, right) => right.orders - left.orders || left.label.localeCompare(right.label)),
    orders: named.size,
    withoutRule: [...all].filter((order) => !named.has(order)).length,
    from: times[0] ?? null,
    to: times.at(-1) ?? null,
    partial: result.totalMatched > result.returned
  };
}
