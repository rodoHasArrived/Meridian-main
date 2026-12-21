import { useMemo, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Select } from "@/components/ui/select";
import { TechnicalDetails } from "@/components/ui/technical-details";
import type { SecurityImpactPreviewReceipt, SecurityImpactTerms } from "@/lib/api/security-impact-preview.api";
import { formatEnumLabel } from "@/lib/display-labels";
import { formatCount, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { impactValueText } from "@/lib/security-impact-evidence";

type Receipt = SecurityImpactPreviewReceipt;
type TermRow = { path: string[]; before?: string | null; proposed?: string | null; change: string };

function isRecord(value: unknown): value is Record<string, unknown> {
  return value != null && typeof value === "object" && !Array.isArray(value);
}

/** Compare the two retained representations. Arrays stay intact so their positions never imply a financial match. */
function compareTerms(previous: SecurityImpactTerms, proposed: SecurityImpactTerms) {
  const rows: TermRow[] = [];
  function visit(path: string[], left: unknown, right: unknown, leftOwner?: object, rightOwner?: object) {
    if (isRecord(left) && isRecord(right)) {
      for (const key of new Set([...Object.keys(left), ...Object.keys(right)])) {
        visit([...path, key], Object.hasOwn(left, key) ? left[key] : undefined, Object.hasOwn(right, key) ? right[key] : undefined, left, right);
      }
      return;
    }
    const name = path[path.length - 1];
    const before = impactValueText(left, leftOwner, name);
    const after = impactValueText(right, rightOwner, name);
    if (before === null || after === null) {
      rows.push({ path, before, proposed: after, change: "Unverified" });
      return;
    }
    const basis = /(?:unit|basis|currency)$/i.test(name);
    if (before === after && (!basis || before === undefined)) return;
    rows.push({ path, before, proposed: after,
      change: before === after ? "Basis" : before === undefined ? "Added" : after === undefined ? "Removed" : "Changed" });
  }
  visit(["security", "effectiveFrom"], previous.effectiveFrom, proposed.effectiveFrom);
  visit(["security", "effectiveTo"], previous.effectiveTo, proposed.effectiveTo);
  visit(["security", "currency"], previous.currency, proposed.currency);
  visit([], previous.assetSpecificTerms, proposed.assetSpecificTerms);
  return rows;
}

function termValue(value?: string | null) {
  if (value === null) return <span>Exact number unavailable</span>;
  if (value === undefined) return <span className="text-muted-foreground">Field absent</span>;
  if (value === "null") return <span className="text-muted-foreground">Explicit null</span>;
  if (value.length > 100) return <TechnicalDetails label="Inspect value"><p className="break-all font-mono">{value}</p></TechnicalDetails>;
  return <span className="break-all font-mono">{value}</span>;
}

const termColumns: DenseDataTableColumn<TermRow>[] = [
  { id: "field", label: "Field", rowHeader: true, render: row => <span title={row.path.join(".")}>
    {row.path.map(part => formatEnumLabel(part, VALUE_STATE_LABELS.unavailable)).join(" / ")}
  </span> },
  { id: "change", label: "Change", render: row => row.change },
  { id: "before", label: "Retained", render: row => termValue(row.before) },
  { id: "proposed", label: "Proposed", render: row => termValue(row.proposed) }
];

function ContractTerms({ previous, proposed }: { previous?: SecurityImpactTerms; proposed?: SecurityImpactTerms }) {
  const rows = useMemo(() => previous && proposed && isRecord(previous.assetSpecificTerms) && isRecord(proposed.assetSpecificTerms)
    ? compareTerms(previous, proposed) : null, [previous, proposed]);
  return <section aria-label="Contractual terms" className="space-y-2">
    <h4 className="font-semibold">Contractual terms</h4>
    {rows ? <>
      <p>Compare the recorded values, including units and basis where retained. Quotes distinguish text from numbers.</p>
      {rows.some(row => row.change === "Unverified") ? (
        <p role="status">This browser could not preserve all original numbers. Verify the affected fields against the retained receipt.</p>
      ) : rows.length > 0 && rows.every(row => row.change === "Basis") ? (
        <p>Only basis fields are shown. No other term differences are visible in this comparison.</p>
      ) : null}
      <DenseDataTable columns={termColumns} rows={rows} getRowId={row => JSON.stringify(row.path)}
        ariaLabel="Retained and proposed terms" emptyText="No field differences are visible in this comparison. Financial impact remains unverified." />
    </> : <p>Both term snapshots are required to identify changes. Missing evidence leaves the difference unknown.</p>}
    {(previous || proposed) && <TechnicalDetails label="Inspect previous and proposed contractual terms" contentClassName="grid gap-3 sm:grid-cols-2">
      <pre aria-label="Previous terms" tabIndex={0} className="max-h-64 overflow-auto">{impactValueText(previous?.assetSpecificTerms) ?? VALUE_STATE_LABELS.unavailable}</pre>
      <pre aria-label="Proposed terms" tabIndex={0} className="max-h-64 overflow-auto">{impactValueText(proposed?.assetSpecificTerms) ?? VALUE_STATE_LABELS.unavailable}</pre>
    </TechnicalDetails>}
  </section>;
}

// Only these three ledger statuses are recognized by LedgerPeriodLockReader. A receipt cannot prove a current lock.
function periodGroup(status: string) {
  if (status === "SoftClosed" || status === "HardClosed") return "closed";
  return status === "Open" ? "open" : "unknown";
}

type PeriodRow = Receipt["periods"][number] & { bookLabel: string };
const periodColumns: DenseDataTableColumn<PeriodRow>[] = [
  { id: "book", label: "Book", rowHeader: true, render: period => period.bookLabel, sortValue: period => period.bookLabel },
  { id: "period", label: "Accounting period", render: period => `${period.startDate} to ${period.endDate}`, sortValue: period => period.startDate },
  { id: "status", label: "Status at review", render: period => periodGroup(period.status) === "unknown" ? "Unknown" : formatEnumLabel(period.status) },
  { id: "version", label: "Version", numeric: true, render: period => formatCount(period.version) }
];

export function SecurityImpactReview({ receipt }: { receipt: Receipt }) {
  const { books, periods, reports } = receipt;
  const [filter, setFilter] = useState("all");
  const bookLabels = new Map(books.bookIds.map((id, index) => [id, `Book ${formatCount(index + 1)}`] as const));
  const covered = new Set(periods.map(period => period.bookId));
  const missing = books.bookIds.filter(id => !covered.has(id));
  const closed = periods.filter(period => periodGroup(period.status) === "closed").length;
  const unknown = periods.filter(period => periodGroup(period.status) === "unknown").length;
  const rows = periods.filter(period => filter === "all" || periodGroup(period.status) === filter)
    .map(period => ({ ...period, bookLabel: bookLabels.get(period.bookId) ?? VALUE_STATE_LABELS.unavailable }));
  return <>
    <ContractTerms previous={receipt.previousTerms} proposed={receipt.proposedTerms} />
    <section aria-label="Accounting impact" className="space-y-2 border-t border-border pt-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h4 className="font-semibold">Accounting impact at review</h4>
        {periods.length > 0 && <Select aria-label="Filter retained periods" value={filter} onChange={event => setFilter(event.target.value)}>
          <option value="all">All retained periods</option>
          <option value="closed">Closed periods</option>
          <option value="open">Open periods</option>
          <option value="unknown">Unknown status</option>
        </Select>}
      </div>
      <p>Book coverage · {books.completeness}{books.bookIds.length ? ` · ${pluralizeCount(books.bookIds.length, "candidate book")}` : ""}. {books.basis}</p>
      <p>Retained periods can extend beyond the correction date. Check coverage on the effective date, current locks, lots and postings in the ledger.</p>
      {periods.length ? <>
        <p role="status">{formatCount(rows.length)} of {pluralizeCount(periods.length, "period")} shown · {formatCount(closed)} closed · {formatCount(unknown)} with unknown status among retained periods.</p>
        <DenseDataTable columns={periodColumns} rows={rows} getRowId={row => `${row.bookId}:${row.periodId}`}
          ariaLabel="Potentially affected retained periods" emptyText="No retained period matches this filter." />
      </> : <p>No periods were returned. Lock status and posting impact remain unknown.</p>}
      {missing.length > 0 && periods.length > 0 && <p>Period coverage is unknown for {missing.map(id => bookLabels.get(id)).join(", ")}.</p>}
      <p>Released reports · {reports.completeness}{reports.runIds.length || reports.completeness === "Complete"
        ? ` · ${pluralizeCount(reports.runIds.length, "matched run")}` : ""}
        {reports.completeness !== "Complete" && " · a zero-impact conclusion is unavailable"}.</p>
      {(books.bookIds.length > 0 || reports.runIds.length > 0) && (
        <TechnicalDetails label="Book, period and report references" contentClassName="space-y-2 break-all font-mono text-xs">
          {books.bookIds.map(id => <p key={id}>{bookLabels.get(id)} · {id}</p>)}
          {periods.map(period => <p key={`${period.bookId}:${period.periodId}`}>
            {bookLabels.get(period.bookId)} · {period.startDate} to {period.endDate} · <span>{period.status || "Unknown"}</span> · {period.periodId}
          </p>)}
          {reports.runIds.map(id => <p key={id}>Released report run {id}</p>)}
        </TechnicalDetails>
      )}
    </section>
  </>;
}
