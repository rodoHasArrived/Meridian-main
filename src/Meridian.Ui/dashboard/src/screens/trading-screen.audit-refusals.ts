import { formatEnumLabel } from "@/lib/display-labels";
import { refusingRules } from "@/screens/execution-journey.risk-checks";
import type { AuditTrailExplorerResult, AuditTrailTimelineEntry } from "@/types/execution-audit.types";

export interface RefusalCount { rule: string; label: string; orders: number; changes: number }

export interface RefusalSummary {
  counts: RefusalCount[];
  /** Orders with at least one refusing rule recorded. An order several rules stopped counts once here. */
  orders: number;
  /** Refused changes to a working order. The order stayed as it was, so none of these counts as a refused order. */
  changes: number;
  /** Refused orders whose entry names no rule: another control stopped them, or the broker did. */
  withoutRule: number;
  /** Oldest and newest entry counted; null when nothing was. */
  from: string | null;
  to: string | null;
  /** True when older matching entries exist that were not loaded, so the counts are partial. */
  partial: boolean;
}

const isRefusedChange = (entry: AuditTrailTimelineEntry) => entry.action === "OrderModifyRejected";
const isRefusal = (entry: AuditTrailTimelineEntry) => entry.objectKind === "Order"
  && (entry.action === "OrderRejected" || isRefusedChange(entry));

export const entryNamesRule = (entry: AuditTrailTimelineEntry, rule: string) => refusingRules(entry.metadata).includes(rule);

/** Which rules stopped orders and changes to them, most often first, over the loaded entries only. */
export function summarizeRefusals(result: AuditTrailExplorerResult): RefusalSummary {
  const refusals = result.entries.filter(isRefusal);
  const byRule = new Map<string, { orders: Set<string>; changes: number }>();
  const named = new Set<string>();
  for (const entry of refusals) {
    const order = entry.orderId ?? entry.objectId;
    for (const rule of refusingRules(entry.metadata)) {
      const count = byRule.get(rule) ?? { orders: new Set<string>(), changes: 0 };
      byRule.set(rule, count);
      if (isRefusedChange(entry)) {
        count.changes += 1;
      } else {
        count.orders.add(order);
        named.add(order);
      }
    }
  }
  const all = new Set(refusals.filter((entry) => !isRefusedChange(entry)).map((entry) => entry.orderId ?? entry.objectId));
  const times = refusals.map((entry) => entry.occurredAt).filter((value) => Number.isFinite(Date.parse(value)))
    .sort((left, right) => Date.parse(left) - Date.parse(right));
  return {
    counts: [...byRule].map(([rule, { orders, changes }]) => ({ rule, label: formatEnumLabel(rule), orders: orders.size, changes }))
      .sort((left, right) => right.orders - left.orders || right.changes - left.changes || left.label.localeCompare(right.label)),
    orders: named.size,
    changes: refusals.filter(isRefusedChange).length,
    withoutRule: [...all].filter((order) => !named.has(order)).length,
    from: times[0] ?? null,
    to: times.at(-1) ?? null,
    partial: result.totalMatched > result.returned
  };
}
