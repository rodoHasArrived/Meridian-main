import { useEffect, useMemo, useState } from "react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { getSecurityFactorDrift, type SecurityFactorDriftReport } from "@/lib/api/security-factor-drift.api";
import { formatNumber } from "@/lib/format";

interface DriftLine {
  id: string;
  securityId: string;
  displayName: string;
  asOfDate: string;
  scheduleFactor: number;
  paydownFactor?: number | null;
  currentFactor?: number | null;
  observedFactor?: number | null;
  maxDifference: number;
}

const factor = (value: number | null | undefined) => formatNumber(value ?? null, { minimumFractionDigits: 4, maximumFractionDigits: 12 });

const columns: DenseDataTableColumn<DriftLine>[] = [
  { id: "security", label: "Security", rowHeader: true, render: line =>
    <Link to={`/portfolio/asset-detail?securityId=${encodeURIComponent(line.securityId)}&tab=passport`}>{line.displayName}</Link> },
  { id: "asOfDate", label: "Factor date", render: line => line.asOfDate },
  { id: "scheduleFactor", label: "Terms schedule", numeric: true, render: line => factor(line.scheduleFactor) },
  { id: "paydownFactor", label: "Paydown", numeric: true, render: line => factor(line.paydownFactor) },
  { id: "observedFactor", label: "Observation", numeric: true, render: line => factor(line.observedFactor) },
  { id: "currentFactor", label: "Current factor", numeric: true, render: line => factor(line.currentFactor) },
  { id: "maxDifference", label: "Largest gap", numeric: true, render: line => factor(line.maxDifference) }
];

/**
 * Read-only factor-drift report (Security Master review Priority 5, B1): the dates where a
 * StructuredCredit record's declared factor schedule disagrees with a paydown, the dated current
 * factor or a recorded observation. It loads only when opened.
 */
export function SecurityFactorDriftPanel() {
  const [open, setOpen] = useState(false);
  const [report, setReport] = useState<SecurityFactorDriftReport | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    if (!open) return;
    const controller = new AbortController();
    setReport(null); setError(null);
    getSecurityFactorDrift(controller.signal).then(value => {
      if (!controller.signal.aborted) setReport(value);
    }).catch(() => { if (!controller.signal.aborted) setError("The factor-drift report could not be loaded; no drift-free result is implied."); });
    return () => controller.abort();
  }, [open]);
  const lines = useMemo(() => report?.rows.flatMap(row => row.dates.map(date => ({
    id: `${row.securityId}:${date.asOfDate}`, securityId: row.securityId, displayName: row.displayName, ...date
  }))) ?? [], [report]);
  return <section id="security-factor-drift" className="scroll-mt-28 rounded border border-border p-4" aria-label="Factor drift">
    <div className="flex flex-wrap items-start justify-between gap-3">
      <div><h2 className="text-base font-semibold">Factor drift</h2><p className="mt-1 text-sm text-muted-foreground">Structured credit factor dates where the terms schedule disagrees with paydowns or recorded observations.</p></div>
      <Button variant="outline" size="sm" aria-expanded={open} aria-controls="security-factor-drift-content" onClick={() => setOpen(value => !value)}>
        {open ? "Close factor drift report" : "Open factor drift report"}
      </Button>
    </div>
    <div id="security-factor-drift-content" className="mt-4 space-y-2" hidden={!open}>
      {!open ? null : error ? <p role="alert">{error}</p> : !report ? <p role="status">Loading the factor-drift report…</p> : <>
        <p>{report.securitiesWithDrift} of {report.securitiesScanned} structured credit records drift on {report.datesWithDrift} factor dates.{report.truncated ? " The scan stopped at its limit, so more records may drift." : ""}</p>
        <DenseDataTable columns={columns} rows={lines} getRowId={line => line.id} ariaLabel="Factor drift by date"
          emptyText="No factor date disagrees with the terms schedule." />
      </>}
    </div>
  </section>;
}
