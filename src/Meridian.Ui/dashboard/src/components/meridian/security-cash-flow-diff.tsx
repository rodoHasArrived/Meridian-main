import { useEffect, useMemo, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { getSecurityCashFlowDiff, type SecurityCashFlowPeriodDiff, type SecurityCashFlowReceiptDiff } from "@/lib/api/security-impact-preview.api";
import { formatEnumLabel } from "@/lib/display-labels";
import { formatNumber } from "@/lib/format";

const amount = (value: number | null | undefined) => formatNumber(value ?? null, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const delta = (value: number) => formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 2, signed: value !== 0 });

const columns: DenseDataTableColumn<SecurityCashFlowPeriodDiff>[] = [
  { id: "paymentDate", label: "Payment date", rowHeader: true, render: row => row.paymentDate },
  { id: "accrual", label: "Accrual", render: row => row.accrualStart && row.accrualEnd ? `${row.accrualStart} – ${row.accrualEnd}` : "—" },
  { id: "beforeInterest", label: "Old interest", numeric: true, render: row => amount(row.beforeInterest) },
  { id: "afterInterest", label: "New interest", numeric: true, render: row => amount(row.afterInterest) },
  { id: "interestDelta", label: "Interest change", numeric: true, render: row => delta(row.interestDelta) },
  { id: "principalDelta", label: "Principal change", numeric: true, render: row => delta(row.principalDelta) },
  { id: "change", label: "Change", render: row => `${formatEnumLabel(row.change)}${row.paid ? " · already paid" : ""}` }
];

/**
 * Per-payment-date comparison of a bond correction's retained Before and After cash flows
 * (Security Master review Priority 4, C3). Read-only: it never changes the receipt it reads.
 */
export function SecurityCashFlowDiff({ receiptId }: { receiptId: string }) {
  const [diff, setDiff] = useState<SecurityCashFlowReceiptDiff | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [showUnchanged, setShowUnchanged] = useState(false);
  useEffect(() => {
    const controller = new AbortController();
    setDiff(null); setError(null);
    getSecurityCashFlowDiff(receiptId, controller.signal).then(value => {
      if (!controller.signal.aborted) setDiff(value);
    }).catch(() => { if (!controller.signal.aborted) setError("The cash-flow comparison could not be loaded; no change is implied."); });
    return () => controller.abort();
  }, [receiptId]);
  const rows = useMemo(() => diff?.periods.filter(period => showUnchanged || period.change !== "Unchanged") ?? [], [diff, showUnchanged]);
  if (error) return <p role="alert">{error}</p>;
  if (!diff) return <p role="status">Loading the cash-flow comparison…</p>;
  if (diff.status !== "Available")
    return <section aria-label="Cash-flow comparison"><h4>Cash-flow comparison</h4><p>{diff.reason ?? "The comparison is unavailable."} No change is implied.</p></section>;
  const unchanged = diff.periods.length - diff.changedPeriodCount;
  return <section aria-label="Cash-flow comparison" className="space-y-2">
    <h4>Cash-flow comparison</h4>
    <p>{diff.changedPeriodCount} of {diff.periods.length} payment dates change. Total interest change {delta(diff.totalInterestDelta)}; total principal change {delta(diff.totalPrincipalDelta)}.</p>
    {unchanged > 0 ? <label className="flex items-center gap-2"><input type="checkbox" checked={showUnchanged} onChange={event => setShowUnchanged(event.target.checked)} />Show {unchanged} unchanged payment dates</label> : null}
    <DenseDataTable
      columns={columns}
      rows={rows}
      getRowId={row => row.paymentDate}
      ariaLabel="Cash flows by payment date"
      emptyText="No payment date changes."
      footerLabel="Cash-flow change totals"
      footerCells={{ paymentDate: "Total", interestDelta: delta(diff.totalInterestDelta), principalDelta: delta(diff.totalPrincipalDelta) }}
    />
  </section>;
}
