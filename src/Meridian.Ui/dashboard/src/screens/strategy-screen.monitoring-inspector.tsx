import { useEffect, useId, useMemo, useState } from "react";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { apiGetJson } from "@/lib/api";
import { formatNumber, formatTimestamp, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { workstationRunMonitoringEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { StrategyRunMonitoring, StrategyRunObservation } from "@/types";
import { atCheckpoint, fillInterval, matchesCheckpoint, orderCount, validCoverage, type Checkpoint } from "./strategy-screen.monitoring-history";
import { MeasureItem } from "./strategy-screen.research-comparison";
import { formatBehaviourWindow } from "./strategy-screen.research-comparison.format";

const unavailable = VALUE_STATE_LABELS.unavailable;
const amount = (value?: number | null) => value == null || !Number.isFinite(value)
  ? unavailable : formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 20 });

function ObservationFacts({ row }: { row: StrategyRunObservation }) {
  const valid = validCoverage(row);
  const covered = valid && row.fillsWithReportedCommission === row.fillCount;
  return (
    <>
      <p>Captured <time dateTime={row.observedAt}>{formatTimestamp(row.observedAt)}</time> · Session {row.sessionDate}</p>
      <p>Activation <code>{row.activationId}</code> · Observation {row.sequence} · {row.kind}</p>
      {row.resumesRun && <p className="text-warning">Restarted. The engine book may omit earlier holdings.</p>}
      {row.kind === "failed" && <p className="text-warning">The activation failed. Its last figures can be incomplete.</p>}
      <dl className="grid grid-cols-2 gap-2 tabular-nums">
        <div><dt>Working orders</dt><dd>{orderCount(row.ordersWorking) ?? unavailable}</dd></div>
        <div><dt>Awaiting approval</dt><dd>{orderCount(row.ordersAwaitingApproval) ?? unavailable}</dd></div>
        <div><dt>{row.describesWholeAccount ? "Account positions" : "Open positions"}</dt><dd>{row.openPositions}</dd></div>
        <div><dt>Refused / placed</dt><dd>{row.ordersRefused} / {row.ordersPlaced}</dd></div>
        <div><dt>Fills with commission reported</dt><dd>{valid ? row.fillsWithReportedCommission : unavailable} of {row.fillCount}</dd></div>
        <div><dt>Commission total</dt><dd>{!valid ? unavailable : !row.fillCount ? "No fills" : covered ? amount(row.commissions) : "Incomplete"}</dd></div>
      </dl>
      {row.describesWholeAccount && <p>Whole-account balances can include other strategies.</p>}
      <p>Last market event · {row.lastMarketEventAt ? formatTimestamp(row.lastMarketEventAt) : unavailable}</p>
    </>
  );
}

function Evidence({ title, reading, row }: {
  title: string; reading: StrategyRunMonitoring; row: StrategyRunObservation | null;
}) {
  const { researchRunId, sameStrategyVersion, tolerance } = reading;
  const version = sameStrategyVersion == null ? "Version unknown" : sameStrategyVersion ? "Same version" : "Different version";
  return (
    <section aria-label={title} className="min-w-0 space-y-2 rounded border border-border p-2 [overflow-wrap:anywhere]">
      <h6 className="font-semibold">{title}</h6>
      {row ? <ObservationFacts row={row} /> : <p>No unique observation at this time. Select an individual record to inspect its counts.</p>}
      <div className="space-y-1 border-t border-border pt-2">
        <p>Run evidence through {formatTimestamp(reading.asOf)} · {pluralizeCount(reading.observationCount, "observation")}</p>
        <p>Research · {researchRunId ? <><code>{researchRunId}</code> · {version}</> : unavailable}</p>
        <p>Cited draft · {tolerance.draftId ? <><code>{tolerance.draftId}</code> · Revision {tolerance.draftRevision ?? unavailable}</> : unavailable}</p>
        <p>Loss tolerance · {amount(tolerance.lossTolerance)} {tolerance.currency}</p>
        <p>Measured fall · {amount(tolerance.maxDrawdown)}</p>
        <p>{tolerance.exceeded == null ? "Breach status unknown" : tolerance.exceeded ? "Tolerance exceeded" : "Tolerance not exceeded"}</p>
      </div>
    </section>
  );
}

function Comparison({ earlier, latest, point }: { earlier: StrategyRunMonitoring; latest: StrategyRunMonitoring; point: Checkpoint }) {
  const before = atCheckpoint(earlier, point);
  const after = atCheckpoint(latest);
  const incomplete = earlier.unreadableRecords > 0 || latest.unreadableRecords > 0;
  const interval = before && after && !incomplete ? fillInterval(before, after) : null;
  return (
    <div className="space-y-2">
      <p className="text-muted-foreground">
        Each reading uses observations through the indicated time. Research and approvals are looked up when you read it.
        Historical engine activity may be unknown. An absent finding does not establish recovery.
      </p>
      <p>{earlier.activity.detail}</p>
      <p>{earlier.summary}</p>
      {incomplete && <p role="alert">Some records in the run file are unreadable. Their dates are unknown and both readings may be incomplete.</p>}
      <div className="grid gap-2 sm:grid-cols-2">
        <Evidence title="Selected time" reading={earlier} row={before} />
        <Evidence title="Latest reading" reading={latest} row={after} />
      </div>
      {interval ? <p>Between observations · {pluralizeCount(interval.fills, "additional fill")} · {interval.reported} with commission reported.</p>
        : before && after && before.activationId !== after.activationId
          ? <p className="text-warning">The activation changed. Earlier orders and positions may still be open. Check the order book and reconciliation.</p>
          : <p>Fill changes require two ordered observations with consistent counts in one readable activation.</p>}
      <p className="text-muted-foreground">Fill counts and commissions accumulate within each activation. Working orders and holdings are snapshots. Commission currency is unspecified.
        Check broker outcomes and posted amounts separately.</p>
      {earlier.findings.length > 0 && <h6 className="font-semibold">Findings at the selected time</h6>}
      {earlier.findings.length > 0 && <ul className="list-disc space-y-1 pl-4">
        {earlier.findings.map(finding => <li key={finding.code}><strong>{finding.summary}</strong> {finding.detail}</li>)}
      </ul>}
      {earlier.observed && <p>{formatBehaviourWindow("Observed", earlier.observed)}</p>}
      {earlier.measures.length > 0 && <TechnicalDetails label="Compare with research at this time">
        <ul className="space-y-2">{earlier.measures.map(measure => <MeasureItem key={measure.code} measure={measure} />)}</ul>
      </TechnicalDetails>}
      <p className="text-muted-foreground">{earlier.authorityStatement}</p>
    </div>
  );
}

function HistoricalRead({ latest, point }: { latest: StrategyRunMonitoring; point: Checkpoint }) {
  const [result, setResult] = useState<StrategyRunMonitoring | "failed" | null>(null);
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    void apiGetJson<unknown>(workstationRunMonitoringEndpoint(latest.runId, point.at), { signal, requireCompleteResponse: true })
      .then(value => {
        if (!signal.aborted) setResult(matchesCheckpoint(value, latest, point) ? value : "failed");
      })
      .catch(() => { if (!signal.aborted) setResult("failed"); });
    return () => controller.abort();
  }, [attempt, latest, point]);

  if (result === "failed") return (
    <div className="space-y-1">
      <p role="alert">Could not verify the run and observations at this time. The latest reading remains separate.</p>
      <Button type="button" variant="outline" size="sm" onClick={() => { setResult(null); setAttempt(value => value + 1); }}>Retry historical read</Button>
    </div>
  );
  return result ? <Comparison earlier={result} latest={latest} point={point} /> : <p role="status">Reading earlier observations…</p>;
}

export function MonitoringInspector({ latest }: { latest: StrategyRunMonitoring }) {
  const id = useId();
  const [selection, setSelection] = useState("");
  const dated = latest.findings.filter(f => f.since);

  const selected = latest.observations.find(row => selection === "row:" + row.observationId);
  const at = selected?.observedAt ?? dated.find(f => selection === "finding:" + f.code)?.since;
  const point = useMemo(() => at ? { at, observation: selected } : null, [at, selected]);
  if (!dated.length && !latest.observations.length) return null;
  return (
    <section className="min-w-0 space-y-2 rounded border border-border p-2" aria-label="Monitoring history">
      <label htmlFor={id} className="block font-semibold">Compare with an earlier reading</label>
      <Select id={id} value={selection} onChange={event => setSelection(event.target.value)}>
        <option value="">Latest reading only</option>
        {dated.length > 0 && <optgroup label="When a finding first appeared">
          {dated.map(f => <option key={f.code} value={"finding:" + f.code}>{formatTimestamp(f.since!)} · {f.summary}</option>)}
        </optgroup>}
        {latest.observations.length > 0 && <optgroup label="Retained observations">
          {latest.observations.map(row => <option key={row.observationId} value={"row:" + row.observationId}>
            {row.sessionDate} · {row.kind} · {formatTimestamp(row.observedAt)} · #{row.sequence}
          </option>)}
        </optgroup>}
      </Select>
      {point && <HistoricalRead key={selection} latest={latest} point={point} />}
    </section>
  );
}
