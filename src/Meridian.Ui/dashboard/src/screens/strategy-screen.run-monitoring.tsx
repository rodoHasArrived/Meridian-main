import { AccountingEvidence } from "./strategy-screen.accounting-evidence";
import { useCallback, useEffect, useState } from "react";
import { FinancialValue } from "@/components/meridian/financial-value";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { StatusBadge } from "@/design-system/status";
import { apiGetJson } from "@/lib/api";
import { formatNumber, formatRatioAsPercent, formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { workstationRunMonitoringEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { StrategyRunActivityStatus, StrategyRunMonitoring, StrategyRunMonitoringFinding, StrategyRunObservation, StrategyRunToleranceReading } from "@/types";
import { LOSS_TOLERANCE_ACTION } from "./strategy-screen.deployment-draft.format";
import { MeasureItem } from "./strategy-screen.research-comparison";
import { formatBehaviourWindow } from "./strategy-screen.research-comparison.format";

const ACTIVITY: Record<StrategyRunActivityStatus, { label: string; severity: "ready" | "review" | "info" }> = {
  active: { label: "Engine running it", severity: "ready" },
  paused: { label: "Paused", severity: "info" },
  "not-loaded": { label: "Open but not running", severity: "review" },
  ended: { label: "Ended", severity: "info" },
  unknown: { label: "Not known", severity: "info" }
};

const SEVERITY: Record<StrategyRunMonitoringFinding["severity"], { label: string; severity: "blocked" | "review" | "info" }> = {
  act: { label: "Limit passed", severity: "blocked" },
  review: { label: "To review", severity: "review" },
  information: { label: "Note", severity: "info" }
};

const OBSERVATION_KINDS: Record<StrategyRunObservation["kind"], string> = {
  opened: "Activated",
  "day-close": "Day close",
  ended: "Activation ended",
  failed: "Activation failed"
};

const amount = (value: number) => formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 2 });

const columns: DenseDataTableColumn<StrategyRunObservation>[] = [
  { id: "date", label: "Date", rowHeader: true, render: (row) => <>{row.sessionDate}<p className="text-muted-foreground">{OBSERVATION_KINDS[row.kind] ?? row.kind}</p></> },
  { id: "equity", label: "Equity", numeric: true, render: (row) => <>{amount(row.equity)}{row.describesWholeAccount ? <p className="text-muted-foreground">Whole account</p> : row.runBookGap ? <p className="text-muted-foreground">Without earlier holdings</p> : null}</> },
  { id: "fall", label: "Largest fall so far", numeric: true, render: (row) => `${amount(row.maxDrawdown)} (${formatRatioAsPercent(row.maxDrawdownFraction, { maximumFractionDigits: 2 })})` },
  { id: "fills", label: "Fills so far", numeric: true, render: (row) => formatNumber(row.fillCount) },
  { id: "refused", label: "Orders refused", numeric: true, render: (row) => `${formatNumber(row.ordersRefused)} of ${formatNumber(row.ordersPlaced)}` },
  { id: "positions", label: "Open positions", numeric: true, render: (row) => formatNumber(row.openPositions) }
];

function isMonitoring(value: unknown): value is StrategyRunMonitoring {
  const candidate = value as Partial<StrategyRunMonitoring> | null | undefined;
  return Boolean(candidate?.activity) && Boolean(candidate?.tolerance) && Array.isArray(candidate?.findings) &&
    Array.isArray(candidate?.measures) && Array.isArray(candidate?.observations);
}

function Tolerance({ reading }: { reading: StrategyRunToleranceReading }) {
  // Without a stated tolerance the findings say why, so there is no figure to set beside nothing.
  if (reading.lossTolerance === null) return null;
  const verdict = reading.exceeded === null ? "Cannot be read" : reading.exceeded ? "Passed" : "Not passed";
  return (
    <dl aria-label="Loss tolerance" className="grid gap-2 sm:grid-cols-4">
      <div><dt className="text-muted-foreground">Stated loss tolerance</dt><dd><FinancialValue value={reading.lossTolerance} currency={reading.currency ?? undefined} condition="confirmed" basis="As stated in the deployment draft" /></dd></div>
      <div><dt className="text-muted-foreground">Largest fall between day closes</dt><dd className="tabular-nums">{reading.maxDrawdown === null ? VALUE_STATE_LABELS.unavailable : amount(reading.maxDrawdown)}</dd></div>
      <div><dt className="text-muted-foreground">Tolerance</dt><dd>{verdict}</dd></div>
      <div><dt className="text-muted-foreground">When passed</dt><dd>{LOSS_TOLERANCE_ACTION[reading.onExceeded ?? "warn"]}</dd></div>
    </dl>
  );
}

/**
 * What a paper or live run has done so far, from the observations retained while it runs. An ended
 * run is compared with research from its own result in the panel below, so its measures are not
 * repeated here.
 */
export function StrategyRunMonitoringPanel({ runId, onRead }: {
  runId: string; onRead?: (runId: string, monitoring: StrategyRunMonitoring | null, error: string | null) => void;
}) {
  const [monitoring, setMonitoring] = useState<StrategyRunMonitoring | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const load = useCallback((signal?: AbortSignal) => {
    setBusy(true);
    return apiGetJson<unknown>(workstationRunMonitoringEndpoint(runId), { signal, allowDevelopmentFallback: false })
      .then((next) => {
        if (signal?.aborted) return;
        if (isMonitoring(next) && next.runId === runId) { setMonitoring(next); setError(null); }
        else { setMonitoring(null); setError("What the run has done so far could not be read. This does not mean the run is healthy."); }
      })
      .catch((failure: unknown) => {
        if (signal?.aborted) return;
        const reason = failure instanceof Error && failure.message.trim() ? failure.message.trim().replace(/[.\s]+$/, "") : "the service gave no reason";
        setMonitoring(null);
        setError(`What the run has done so far could not be loaded: ${reason}. This does not mean the run is healthy.`);
      })
      .finally(() => { if (!signal?.aborted) setBusy(false); });
  }, [runId]);

  useEffect(() => {
    setMonitoring(null); setError(null);
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [load]);

  useEffect(() => {
    if (monitoring?.runId === runId || error) onRead?.(runId, monitoring, error);
  }, [monitoring, error, runId, onRead]);

  const activity = monitoring ? ACTIVITY[monitoring.activity.status] ?? ACTIVITY.unknown : null;
  const ended = monitoring?.activity.status === "ended";
  return (
    <section className="my-4 space-y-2 rounded border border-border p-3 text-xs" aria-label="What the run has done so far">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <h4 className="font-semibold">What the run has done so far</h4>
        <div className="flex items-center gap-2">
          {activity ? <StatusBadge status={activity.severity} label={activity.label} /> : null}
          <Button type="button" variant="outline" size="sm" busy={busy} busyLabel="Reading" onClick={() => void load()}>Read again</Button>
        </div>
      </div>
      {error ? <p role="status">{error}</p> : !monitoring ? <p role="status">Reading what the run has done…</p> : <>
        <p role="status">{monitoring.summary}</p>
        <p className="text-muted-foreground">{monitoring.activity.detail}</p>
        {monitoring.findings.length > 0 ? (
          <ul aria-label="Monitoring findings" className="space-y-1">
            {monitoring.findings.map((finding) => {
              const badge = SEVERITY[finding.severity] ?? SEVERITY.information;
              return (
                <li key={finding.code} aria-label={`${badge.label}: ${finding.summary}`} className="border-t border-border/40 pt-1">
                  <div className="flex flex-wrap items-start justify-between gap-2">
                    <span className="font-medium">{finding.summary}</span>
                    <StatusBadge status={badge.severity} label={badge.label} />
                  </div>
                  <p className="text-muted-foreground">{finding.detail}{finding.since ? ` Since ${formatTimestamp(finding.since)}.` : ""}</p>
                </li>
              );
            })}
          </ul>
        ) : null}
        <Tolerance reading={monitoring.tolerance} />
        {monitoring.runId === runId ? <AccountingEvidence key={runId + monitoring.asOf} run={monitoring} /> : null}
        {!ended && monitoring.measures.length > 0
          ? <ul aria-label="Behaviour so far compared with the backtest" className="space-y-2">{monitoring.measures.map((measure) => <MeasureItem key={measure.code} measure={measure} />)}</ul>
          : null}
        {monitoring.observed ? <p>{formatBehaviourWindow("Observed", monitoring.observed)}</p> : null}
        {monitoring.observations.length > 0 ? <>
          <DenseDataTable<StrategyRunObservation> ariaLabel="Observations, newest first" columns={columns} rows={monitoring.observations}
            getRowId={(row) => row.observationId} emptyText="No observation is retained." />
          {monitoring.observationCount > monitoring.observations.length
            ? <p>Showing the latest {monitoring.observations.length} of {monitoring.observationCount} observations.</p> : null}
          <p className="text-muted-foreground">Figures add up from the start of each activation. A host restart begins a new one. When the restart continued the run's own book, the largest fall is the whole run's.</p>
        </> : null}
        <TechnicalDetails label="How this is measured"><p className="leading-5">{monitoring.method}</p></TechnicalDetails>
        <p className="text-muted-foreground">{monitoring.authorityStatement}</p>
      </>}
    </section>
  );
}
