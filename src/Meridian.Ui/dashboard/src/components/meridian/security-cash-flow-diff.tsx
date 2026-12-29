import { useEffect, useMemo, useState } from "react";
import { SecurityImpactInvestigation } from "./security-impact-investigation";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { getSecurityCashFlowDiff, type SecurityAccrualWindow, type SecurityWindowInterest, type SecurityCashFlowTiming, type SecurityCashFlowWindow, type SecurityCashFlowPeriodDiff, type SecurityCashFlowReceiptDiff } from "@/lib/api/security-impact-preview.api";
import { formatEnumLabel } from "@/lib/display-labels";
import { formatNumber, VALUE_STATE_LABELS } from "@/lib/format";

const amount = (value: number | null | undefined) => formatNumber(value ?? null, { minimumFractionDigits: 2, maximumFractionDigits: 12 });
const delta = (value: number) => formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 12, signed: value !== 0 });

function accruals(windows?: SecurityAccrualWindow[]) {
  return windows?.map(w => w.start || w.end ? `${w.start ?? "?"} – ${w.end ?? "?"}` : "Unknown").join(", ") || VALUE_STATE_LABELS.unavailable;
}

function ScheduleTiming({ timing }: { timing: SecurityCashFlowTiming }) {
  const ranges: [string, SecurityCashFlowWindow][] = [
    ["Before", timing.earlier], ["On", timing.onDate], ["After", timing.later]
  ];
  return <>
    <p>{formatEnumLabel(timing.assetClass)} · {timing.currency} · Scheduled changes relative to {timing.economicDate} UTC.
      Settlement and actual receipts are unverified.</p>
    <p>Proposed terms effective from {timing.proposedEffectiveFrom}. Full schedules may include changes before that date. Review applicability separately.</p>
    <dl className="grid grid-cols-3 gap-2">
      {ranges.map(([label, range]) => <div key={label}>
        <dt className="font-medium">{label} {timing.economicDate}</dt>
        <dd>{range.changedDates} changed {range.changedDates === 1 ? "date" : "dates"}</dd>
        <dd>Interest {delta(range.interestDelta)}</dd>
        <dd>Principal {delta(range.principalDelta)}</dd>
      </div>)}
    </dl>
    {timing.peakDate && <p>Largest cumulative principal difference {delta(timing.peakPrincipalDelta)} {timing.currency} on {timing.peakDate}.</p>}
    {(timing.beforeKnownAt || timing.afterKnownAt) && <p>Knowledge cutoffs · Before {timing.beforeKnownAt ?? "unavailable"} · Proposed {timing.afterKnownAt ?? "unavailable"}</p>}
    {timing.factorChanges.length > 0 && <details>
      <summary>Retained factor differences ({timing.factorChanges.length})</summary>
      <p>Observed factors are fractions of original principal. Changes may reflect different inputs as well as proposed terms.</p>
      <ul>{timing.factorChanges.map(f => <li key={f.effectiveDate}>
        {f.effectiveDate} · Before {f.before ?? "no observation"} · Proposed {f.after ?? "no observation"}
      </li>)}</ul>
    </details>}
  </>;
}

function WindowInterest({ label, side }: { label: string; side?: SecurityWindowInterest | null }) {
  return <div>
    <strong>{label}</strong> {side ? `scheduled interest ${side.interest}` : "no matching window"}
    {side && (side.segments.length === 0 ? <p>No segment evidence retained.</p> : <>
      {side.hasUnsegmentedInterest && <p>Some interest lacks segment evidence.</p>}
      <ul>{side.segments.map((segment, index) => <li key={index}>
        {segment.start} – {segment.end} · Principal {segment.referencePrincipal} · Unrounded interest {segment.unroundedInterestAmount}
        {" · "}Factor {segment.factor} → {segment.factorAfter}
      </li>)}</ul>
    </>)}
  </div>;
}

function InterestReview({ period }: { period: SecurityCashFlowPeriodDiff }) {
  const changes = period.interestChanges;
  if (!changes?.length) return null;
  return <details>
    <summary>Review interest by window ({changes.length})</summary>
    <p>Amounts use the instrument currency. Factors show the fraction of original principal earning interest and the fraction after the segment ends.</p>
    {changes.map(({ window, before, after }) => <div className="my-2" key={`${window.start}/${window.end}`}>
      <p>{accruals([window])}</p>
      <WindowInterest label="Before" side={before} />
      <WindowInterest label="Proposed" side={after} />
    </div>)}
  </details>;
}

function unchangedCash(period: SecurityCashFlowPeriodDiff) {
  return period.change === "Changed" && period.interestDelta === 0 && period.principalDelta === 0;
}

const columns: DenseDataTableColumn<SecurityCashFlowPeriodDiff>[] = [
  { id: "paymentDate", label: "Payment date", rowHeader: true, render: row => row.paymentDate },
  { id: "accrual", label: "Accrual windows", render: row => <>
    <div>Old {accruals(row.beforeAccruals)}</div><div>New {accruals(row.afterAccruals)}</div>
    <InterestReview period={row} />
  </> },
  { id: "beforeInterest", label: "Old interest", numeric: true, render: row => amount(row.beforeInterest) },
  { id: "afterInterest", label: "New interest", numeric: true, render: row => amount(row.afterInterest) },
  { id: "interestDelta", label: "Interest change", numeric: true, render: row => delta(row.interestDelta) },
  { id: "beforePrincipal", label: "Old principal", numeric: true, render: row => amount(row.beforePrincipal) },
  { id: "afterPrincipal", label: "New principal", numeric: true, render: row => amount(row.afterPrincipal) },
  { id: "principalDelta", label: "Principal change", numeric: true, render: row => delta(row.principalDelta) },
  { id: "running", label: "Cumulative principal change", numeric: true, render: row => row.cumulativePrincipalDelta == null ? VALUE_STATE_LABELS.unavailable : delta(row.cumulativePrincipalDelta) },
  { id: "change", label: "Change", render: row => formatEnumLabel(row.change) }
];

/**
 * Per-payment-date comparison of a bond or pool correction's retained Before and After cash flows
 * (Security Master review Priority 4, C3). Read-only: it never changes the receipt it reads.
 */
export function SecurityCashFlowDiff({ receiptId }: { receiptId: string }) {
  return <ReceiptComparison key={receiptId} receiptId={receiptId} />;
}

function ReceiptComparison({ receiptId }: { receiptId: string }) {
  const [diff, setDiff] = useState<SecurityCashFlowReceiptDiff | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [filter, setFilter] = useState<"changes" | "all" | "basis">("changes");
  useEffect(() => {
    const controller = new AbortController();
    getSecurityCashFlowDiff(receiptId, controller.signal).then(value => {
      if (!controller.signal.aborted) setDiff(value);
    }).catch(() => { if (!controller.signal.aborted) setError("The cash-flow comparison could not be loaded; the impact is unknown."); });
    return () => controller.abort();
  }, [receiptId]);
  const basisOnly = useMemo(() => diff?.periods.filter(unchangedCash) ?? [], [diff]);
  const rows = useMemo(() => filter === "basis" ? basisOnly
    : diff?.periods.filter(period => filter === "all" || period.change !== "Unchanged") ?? [], [basisOnly, diff, filter]);
  if (error) return <p role="alert">{error}</p>;
  if (!diff) return <p role="status">Loading the cash-flow comparison…</p>;
  if (diff.status !== "Available")
    return <section aria-label="Cash-flow comparison"><h4>Cash-flow comparison</h4><p>{diff.reason ?? "The comparison is unavailable."} The impact is unknown.</p></section>;
  if (!diff.timing) return <p role="status">Unknown impact. The server did not return comparable schedule and currency evidence. Refresh after updating the server.</p>;
  const unchanged = diff.periods.length - diff.changedPeriodCount;
  return <section aria-label="Cash-flow comparison" className="space-y-2">
    <h4 className="font-semibold">Contractual cash flows · Before and proposed</h4>
    <p>Changes are proposed minus before. A missing payment on one side is shown as unavailable.</p>
    <ScheduleTiming timing={diff.timing} />
    <SecurityImpactInvestigation diff={diff} currency={diff.timing.currency} />
    <p>{diff.changedPeriodCount} of {diff.periods.length} payment dates change. Total interest change {delta(diff.totalInterestDelta)}. Total principal change {delta(diff.totalPrincipalDelta)}.</p>
    {diff.periods.some(period => !period.interestChanges) && <p role="status">Window-level interest comparison unavailable. Date totals can hide offsetting changes.</p>}
    {basisOnly.length > 0 && <label className="flex items-center gap-2">
      <input type="checkbox" checked={filter === "basis"} onChange={event => setFilter(event.target.checked ? "basis" : "changes")} />
      Only show accrual changes with unchanged interest and principal totals ({basisOnly.length})
    </label>}
    {unchanged > 0 ? <label className="flex items-center gap-2"><input type="checkbox" checked={filter === "all"} onChange={event => setFilter(event.target.checked ? "all" : "changes")} />Show {unchanged} unchanged payment dates</label> : null}
    <DenseDataTable
      columns={columns}
      rows={rows}
      getRowId={row => row.paymentDate}
      ariaLabel="Cash flows by payment date"
      emptyText="No payment date changes."
      footerLabel="All payment dates"
      footerCells={{ paymentDate: "Total (all dates)", interestDelta: delta(diff.totalInterestDelta), principalDelta: delta(diff.totalPrincipalDelta) }}
    />
  </section>;
}
