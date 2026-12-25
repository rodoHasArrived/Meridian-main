/**
 * The order of Today's queue and the sentence that explains it. Both live here so the explanation
 * is written from the same keys the sort uses.
 *
 * Order: group (Decide, Waiting for approval, Not working), overdue first, severity, then oldest
 * first. In Decide, items of one severity whose amounts share a currency are then put largest first
 * among the places their ages gave them. Amounts in different currencies are never compared, and an
 * item whose amount is not known keeps its place by age.
 */
import { attentionGroupRank, ATTENTION_GROUP_LABELS, type AttentionGroup } from "@/lib/attention-groups";
import { attentionSeverityRank, type AttentionItem } from "@/lib/attention-items";
import { describeDue } from "@/lib/due-urgency";
import { compareAmountSize, type KnownAmount } from "@/lib/reconciliation-break-headline";
import { pluralizeCount } from "@/lib/format";

export type RankedItem = Pick<AttentionItem, "key" | "severity" | "observedAt" | "dueAt" | "group" | "breakFacts">;

/** A queue row is overdue when its due date is before today (calendar days, UTC). */
export function isTodayRowOverdue(row: Pick<AttentionItem, "dueAt">, nowMs: number = Date.now()): boolean {
  return describeDue(row.dueAt, nowMs).state === "overdue";
}

function observedMs(row: RankedItem): number {
  const value = Date.parse(row.observedAt ?? "");
  return Number.isFinite(value) ? value : Number.POSITIVE_INFINITY;
}

const compareAge = (left: RankedItem, right: RankedItem) => {
  const a = observedMs(left);
  const b = observedMs(right);
  return a === b ? 0 : a < b ? -1 : 1;
};

/** The amount a row is ranked by, or null: only decisions are ranked by amount. */
function rankingAmount(row: RankedItem): KnownAmount | null {
  return row.group === "decide" ? row.breakFacts?.amount ?? null : null;
}

/** Rows of one bucket are compared with each other by age and amount; buckets are never mixed. */
function sameBucket(left: RankedItem, right: RankedItem, nowMs: number): boolean {
  return left.group === right.group && left.severity === right.severity
    && isTodayRowOverdue(left, nowMs) === isTodayRowOverdue(right, nowMs);
}

export function rankTodayRows<T extends RankedItem>(rows: readonly T[], nowMs: number = Date.now()): T[] {
  // Array.prototype.sort is stable, so rows with equal keys keep each source's own order.
  const ranked = [...rows].sort((left, right) => attentionGroupRank(left.group) - attentionGroupRank(right.group)
    || Number(isTodayRowOverdue(right, nowMs)) - Number(isTodayRowOverdue(left, nowMs))
    || attentionSeverityRank(left.severity) - attentionSeverityRank(right.severity)
    || compareAge(left, right));

  for (let start = 0; start < ranked.length;) {
    let end = start + 1;
    while (end < ranked.length && sameBucket(ranked[start]!, ranked[end]!, nowMs)) end += 1;
    const placesByCurrency = new Map<string, number[]>();
    for (let index = start; index < end; index += 1) {
      const amount = rankingAmount(ranked[index]!);
      if (amount) placesByCurrency.set(amount.currency, [...placesByCurrency.get(amount.currency) ?? [], index]);
    }
    for (const places of placesByCurrency.values()) {
      const largestFirst = places.map((index) => ranked[index]!)
        .sort((left, right) => compareAmountSize(rankingAmount(left)!, rankingAmount(right)!));
      places.forEach((place, index) => { ranked[place] = largestFirst[index]!; });
    }
    start = end;
  }
  return ranked;
}

const SEVERITY_WORDS: Record<AttentionItem["severity"], string> = { blocked: "blocked", action: "needs action", info: "informational", clear: "clear" };

/** Why a row sits where it does. `rows` is the queue as shown, so the position matches the screen. */
export function describeTodayQueueRank(rows: readonly RankedItem[], key: string, nowMs: number = Date.now()): string | null {
  const row = rows.find((candidate) => candidate.key === key);
  if (!row) return null;
  const group = rows.filter((candidate) => candidate.group === row.group);
  const overdue = isTodayRowOverdue(row, nowMs);
  const peers = group.filter((candidate) => sameBucket(candidate, row, nowMs));
  const word = SEVERITY_WORDS[row.severity];
  const lead = overdue
    ? `${describeDue(row.dueAt, nowMs).label}; overdue items rank first, then `
    : group.some((candidate) => isTodayRowOverdue(candidate, nowMs)) ? "After the overdue items, sorted " : "Sorted ";
  return `Ranked ${group.indexOf(row) + 1} of ${group.length} in ${ATTENTION_GROUP_LABELS[row.group as AttentionGroup]}. ${lead}by severity (${word}), then ${describePlace(row, peers, word)}`;
}

function describePlace(row: RankedItem, peers: readonly RankedItem[], word: string): string {
  const amount = rankingAmount(row);
  const sameCurrency = amount ? peers.filter((peer) => rankingAmount(peer)?.currency === amount.currency) : [];
  if (amount && sameCurrency.length > 1) {
    const position = sameCurrency.indexOf(row) + 1;
    const place = position === 1 ? "largest" : `${ordinal(position)} largest`;
    return `oldest first, with ${amount.currency} items largest first among themselves: ${place} of ${pluralizeCount(sameCurrency.length, `${amount.currency} item`)}. Other currencies are not compared.`;
  }
  const unknown = row.group === "decide" && row.breakFacts && !amount ? " Its amount is not known, so it is ranked by age only." : "";
  if (!Number.isFinite(observedMs(row))) {
    return `oldest first: no observed time, so it follows timed items in its source's order.${unknown}`;
  }
  // Counted from the times themselves: a larger amount may stand in an older item's place.
  const position = peers.filter((peer) => compareAge(peer, row) < 0).length + 1;
  const place = peers.length === 1
    ? `the only ${word} item`
    : position === 1 ? `the oldest of ${peers.length} ${word} items` : `${ordinal(position)} oldest of ${peers.length} ${word} items`;
  return `oldest first: ${place}.${unknown}`;
}

function ordinal(value: number): string {
  const tens = value % 100;
  const suffix = tens >= 11 && tens <= 13 ? "th" : ({ 1: "st", 2: "nd", 3: "rd" } as Record<number, string>)[value % 10] ?? "th";
  return `${value}${suffix}`;
}
