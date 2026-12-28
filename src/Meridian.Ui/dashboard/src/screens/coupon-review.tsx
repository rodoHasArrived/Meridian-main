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

export function unresolvedCoupons<T extends QueueRow>(run: {
  items: readonly T[];
  asOfDate: string;
  coverage: readonly { isComplete: boolean }[];
}) {
  const covered = run.coverage.length > 0 && run.coverage.every(source => source.isComplete);
  const compare = (a: string, b: string) => a < b ? -1 : a > b ? 1 : 0;
  return run.items.filter(row =>
    row.flowType === "Coupon" && row.dueDate <= run.asOfDate &&
    (!covered || !row.evidenceComplete || row.status !== "Reconciled" || !couponDifferences(row)?.balanced)
  ).sort((a, b) => compare(a.dueDate, b.dueDate) || compare(a.obligationKey, b.obligationKey));
}

export function CouponReview({ row }: { row?: QueueRow }) {
  const gaps = row && couponDifferences(row);
  return <section aria-label="Coupon review" className="space-y-1 text-sm">
    <p>Due coupons with unresolved queue balances, status or coverage. Future coupons are excluded.
      Lot entitlement, gross or net basis, accepted deductions, bank settlement and recognition are unverified here.</p>
    {row && (gaps ? <p>Expected less received {gaps.collection} {row.currency} · Received less posted {gaps.posting} {row.currency}</p>
      : <p>Invalid amount evidence. Differences unavailable.</p>)}
  </section>;
}
