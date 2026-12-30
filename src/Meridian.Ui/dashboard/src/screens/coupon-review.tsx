import { useMemo } from "react";

/** Only the authorized retained queue row is available at this boundary. */
interface QueueRow {
  obligationKey: string;
  dueDate: string;
  flowType: string;
  currency: string;
  status: string;
  evidenceComplete: boolean;
  expectedAmount: string;
  receivedAmount: string;
  postedAmount: string;
  remainingAmount: string;
}

// Exact wire decimals, retaining the widest scale of the two operands.
function difference(left: string, right: string) {
  const scale = Math.max(...[left, right].map(v => v.split(".")[1]?.length ?? 0));
  function units(value: string) {
    const [integer, fraction = ""] = value.split(".");
    return BigInt(integer + fraction.padEnd(scale, "0"));
  }
  const delta = units(left) - units(right);
  const digits = (delta < 0n ? -delta : delta).toString().padStart(scale + 1, "0");
  return {
    delta,
    text: (delta < 0n ? "-" : "") + (scale ? digits.slice(0, -scale) + "." + digits.slice(-scale) : digits)
  };
}

export function couponDifferences(row: QueueRow) {
  const amounts = [row.expectedAmount, row.receivedAmount, row.postedAmount, row.remainingAmount];
  if (!amounts.every(value => /^-?\d+(?:\.\d+)?$/.test(value))) return null;
  const collection = difference(row.expectedAmount, row.receivedAmount);
  const posting = difference(row.receivedAmount, row.postedAmount);
  return {
    collection: collection.text,
    posting: posting.text,
    balanced: collection.delta === 0n && posting.delta === 0n && difference(row.remainingAmount, "0").delta === 0n
  };
}

type Coverage = readonly { area: string; isComplete: boolean }[];

export function queueCovered(coverage: Coverage) {
  return ["Holdings", "Projections", "Receipts", "Postings"].every(area => coverage.some(row => row.area === area))
    && coverage.every(row => row.isComplete === true);
}

export function unresolvedCoupons<T extends QueueRow>(run: {
  items: readonly T[];
  asOfDate: string;
  coverage: Coverage;
}) {
  const covered = queueCovered(run.coverage);
  const compare = (a: string, b: string) => a < b ? -1 : a > b ? 1 : 0;
  return run.items.filter(row =>
    row.flowType === "Coupon" && row.dueDate <= run.asOfDate &&
    (!covered || !row.evidenceComplete || row.status !== "Reconciled" || !couponDifferences(row)?.balanced)
  ).sort((a, b) => compare(a.dueDate, b.dueDate) || compare(a.obligationKey, b.obligationKey));
}

// Split signed differences before summing. An excess receipt is not an inferred payable.
export function summarizeCoupons(items: readonly QueueRow[]) {
  const groups = new Map<string, { count: number; short: string; excess: string; unknown: number }>();
  for (const item of items) {
    const totals = groups.get(item.currency) ?? { count: 0, short: "0", excess: "0", unknown: 0 };
    totals.count++;
    const gaps = couponDifferences(item);
    if (!gaps) totals.unknown++;
    else if (gaps.collection.startsWith("-")) totals.excess = difference(totals.excess, gaps.collection).text;
    else totals.short = difference(totals.short, "-" + gaps.collection).text;
    groups.set(item.currency, totals);
  }
  return [...groups.entries()].sort(([a], [b]) => a < b ? -1 : a > b ? 1 : 0);
}

export function CouponReview({ row, items = [], covered = false }: {
  row?: QueueRow; items?: readonly QueueRow[]; covered?: boolean;
}) {
  const totals = useMemo(() => summarizeCoupons(items), [items]);
  const gaps = row && couponDifferences(row);
  return <section aria-label="Coupon review" className="space-y-1 text-sm">
    <p>Due coupons with unresolved queue balances, status or coverage. Future coupons are excluded.
      Lot entitlement, gross or net basis, accepted deductions, bank settlement and recognition are unverified here.</p>
    {totals.map(([currency, group]) => <p key={currency}>
      {!covered || group.unknown ? "Partial queue" : "Queue"} · {currency} · {group.count} unresolved before search
      {" · "}Shortfall {group.short} · Excess {group.excess}
      {group.unknown > 0 && <span> · {group.unknown} unavailable</span>}
    </p>)}
    {row && (gaps ? <p>Expected less received {gaps.collection} {row.currency} · Received less posted {gaps.posting} {row.currency}</p>
      : <p>Invalid amount evidence. Differences unavailable.</p>)}
  </section>;
}
