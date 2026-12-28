// Pure selection rules for the split-pane statement matcher. The server re-checks every one of these
// (`StatementManualMatching.Prepare`); this module only decides what the operator can stage.
import { currencyMinorUnits, equalExactDecimals, parseExactDecimal, subtractExactDecimals, sumExactDecimals } from "@/lib/exact-financial-value";
import type { StatementMatchCandidate } from "@/types/statement-run-detail.types";

export const MATCH_MAX_CASES = 100;

/** The label an instrument is compared under, so one security named two ways still pairs. */
export function instrumentKey(row: StatementMatchCandidate): string {
  return (row.comparedAs ?? row.symbol)?.trim().toUpperCase() ?? "";
}

export interface MatchComparison {
  issue: string | null;
  currency: string | null;
  source: string | null;
  ledger: string | null;
  residual: string | null;
  units: string | null;
}

export function compareSelection(rows: readonly StatementMatchCandidate[]): MatchComparison {
  const source = rows.filter(row => row.isStatement);
  const ledger = rows.filter(row => !row.isStatement);
  const currencies = new Set(rows.map(row => row.currency.toUpperCase()));
  const amount = (items: StatementMatchCandidate[]) => items.length ? sumExactDecimals(items.map(row => row.amount)) : null;
  const quantity = (items: StatementMatchCandidate[]) => sumExactDecimals(items.map(row => row.quantity));
  // Amounts in different currencies have no total, so a mixed selection shows none.
  const single = currencies.size === 1;
  const totals = {
    currency: single ? rows[0]?.currency ?? null : null,
    source: single ? amount(source) : null,
    ledger: single ? amount(ledger) : null
  };
  const bothSides = source.length > 0 && ledger.length > 0;
  const residual = bothSides ? subtractExactDecimals(totals.source, totals.ledger) : null;
  const units = bothSides ? subtractExactDecimals(quantity(source), quantity(ledger)) : null;
  const result = { ...totals, residual, units };
  if (currencies.size > 1 || new Set(rows.map(instrumentKey)).size > 1)
    return { ...result, issue: "Select a single currency and instrument." };
  if (new Set(rows.map(row => row.activity.toUpperCase())).size > 1)
    return { ...result, issue: "Select records of the same transaction type." };
  if (!bothSides) return { ...result, issue: "Select records on both sides." };
  return {
    ...result,
    issue: equalExactDecimals(residual, "0") && equalExactDecimals(units, "0") ? null : "Amount and quantity must both balance."
  };
}

/** Decimal places that show a retained amount in full, never fewer than its currency uses. */
export function exactPlaces(value: string | null, currency?: string | null): number {
  return Math.max(parseExactDecimal(value)?.scale ?? 0, currencyMinorUnits(currency ?? undefined));
}

function daysApart(left: string, right: string): number {
  return Math.abs(Date.parse(left) - Date.parse(right)) / 86_400_000;
}

/** A record on the other side that could pair with the selection: same instrument, currency and type, within the date tolerance. */
export function isLikelyCounterpart(
  row: StatementMatchCandidate, selected: readonly StatementMatchCandidate[], toleranceDays: number
): boolean {
  return selected.some(item => item.isStatement !== row.isStatement
    && instrumentKey(item) === instrumentKey(row)
    && item.currency.toUpperCase() === row.currency.toUpperCase()
    && item.activity.toUpperCase() === row.activity.toUpperCase()
    && daysApart(item.tradeDate, row.tradeDate) <= toleranceDays);
}

/**
 * One-to-one groups that balance exactly and have no other candidate on either side, within the date tolerance.
 * Records without an instrument are left out: equal cash amounts alone do not identify a counterpart.
 */
export function unambiguousMatches(
  rows: readonly StatementMatchCandidate[], toleranceDays: number
): StatementMatchCandidate[][] {
  const caseSizes = new Map<string, number>();
  for (const row of rows) caseSizes.set(row.breakId, (caseSizes.get(row.breakId) ?? 0) + 1);
  const buckets = new Map<string, StatementMatchCandidate[]>();
  for (const row of rows) {
    // A case that carries several records is matched as a whole, so it is not a one-to-one candidate.
    if (!instrumentKey(row)) continue;
    const key = JSON.stringify([instrumentKey(row), row.currency.toUpperCase(), row.activity.toUpperCase()]);
    buckets.set(key, [...(buckets.get(key) ?? []), row]);
  }
  const groups: StatementMatchCandidate[][] = [];
  for (const bucket of buckets.values()) {
    const pairs = bucket.filter(row => row.isStatement).flatMap(source => bucket
      .filter(row => isLikelyCounterpart(row, [source], toleranceDays) && !compareSelection([source, row]).issue)
      .map(ledger => [source, ledger]));
    const uses = new Map<StatementMatchCandidate, number>();
    for (const row of pairs.flat()) uses.set(row, (uses.get(row) ?? 0) + 1);
    groups.push(...pairs.filter(pair => pair.every(row => uses.get(row) === 1 && caseSizes.get(row.breakId) === 1)));
  }
  return groups;
}

export function matchesRecordFilter(row: StatementMatchCandidate, query: string): boolean {
  const text = query.trim().toLowerCase();
  return !text || [row.symbol, row.comparedAs, row.reference, row.activity, row.tradeDate, row.currency, row.amount, row.recordId]
    .some(value => value?.toLowerCase().includes(text));
}

function compareExact(left: string, right: string): number {
  const difference = parseExactDecimal(subtractExactDecimals(left, right));
  return !difference || difference.coefficient === 0n ? 0 : difference.coefficient < 0n ? -1 : 1;
}

/** Sorts on the retained decimal text, so large amounts keep their exact order. */
export function sortRecords(
  rows: readonly StatementMatchCandidate[], sort: { columnId: string; direction: "asc" | "desc" }
): StatementMatchCandidate[] {
  const direction = sort.direction === "asc" ? 1 : -1;
  return [...rows].sort((a, b) => direction * (
    sort.columnId === "amount" ? compareExact(a.amount, b.amount)
      : sort.columnId === "units" ? compareExact(a.quantity, b.quantity)
        : sort.columnId === "symbol" ? instrumentKey(a).localeCompare(instrumentKey(b))
          : a.tradeDate.localeCompare(b.tradeDate)));
}
