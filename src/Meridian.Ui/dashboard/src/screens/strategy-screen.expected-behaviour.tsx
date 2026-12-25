import { useEffect, useMemo, useState } from "react";
import { ChartCard } from "@/components/charts/ChartCard";
import { TimeSeriesChart } from "@/components/charts/TimeSeriesChart";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { StatusBadge } from "@/design-system/status";
import { apiGetJson } from "@/lib/api";
import { formatNumber, formatTimestamp } from "@/lib/format";
import { workstationRunExpectedBehaviourEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { StrategyRunExpectedBehaviour } from "@/types/strategy-governance-evidence";
import {
  buildExpectedBehaviourFan,
  buildExpectedBehaviourRows,
  describeEnvelope,
  EXPECTED_BEHAVIOUR_FAN_METHOD,
  type ExpectedBehaviourRow
} from "./strategy-screen.expected-behaviour.view-model";

function failureText(failure: unknown): string {
  return failure instanceof Error && failure.message.trim() ? failure.message.trim().replace(/[.\s]+$/, "") : "the service gave no reason";
}

/** The realized figures beside the envelope percentiles, one row per measure. Reused by the post-mortem. */
export function ExpectedBehaviourTable({ reading, ariaLabel = "Realized figures against the envelope" }: {
  reading: StrategyRunExpectedBehaviour;
  ariaLabel?: string;
}) {
  const rows = useMemo(() => buildExpectedBehaviourRows(reading.comparison?.measures ?? []), [reading]);
  return (
    <DenseDataTable<ExpectedBehaviourRow>
      ariaLabel={ariaLabel}
      rows={rows}
      getRowId={(row) => row.id}
      emptyText="No realized figures were read against the envelope."
      columns={[
        { id: "measure", label: "Measure", rowHeader: true, render: (row) => row.label },
        { id: "realized", label: "Realized", numeric: true, render: (row) => row.realized },
        { id: "envelope", label: "Envelope 5th · 25th · median · 75th · 95th", render: (row) => row.envelope },
        { id: "sample", label: "Sample", render: (row) => row.sample },
        {
          id: "reading", label: "Reading", render: (row) => (
            <div className="space-y-1">
              <StatusBadge status={row.reading.severity} label={row.reading.label} />
              <p>{row.placement}</p>
              <p className="text-muted-foreground">{row.detail}</p>
            </div>
          )
        }
      ]}
    />
  );
}

function FanChart({ reading }: { reading: StrategyRunExpectedBehaviour }) {
  const fan = useMemo(() => buildExpectedBehaviourFan(reading), [reading]);
  if (fan.state !== "ready") {
    return <p role="status" className={fan.state === "insufficient-sample" ? "text-warning" : undefined}>{fan.reason}</p>;
  }
  return (
    <>
      <ChartCard height={220} title="Cumulative return against the promotion envelope"
        subtitle="Compounded equity change in basis points of the run's first day-end equity, including cash moved in or out. Solid: realized. Dashed: the envelope's 5th, 25th, median, 75th and 95th percentile spread.">
        <TimeSeriesChart ariaLabel="Realized cumulative return against the expected-behaviour envelope"
          ariaDescription={fan.description} accessibleData={fan.accessibleData}
          labels={fan.labels} series={fan.series} rightGutter={24}
          valueFmt={(value) => formatNumber(value, { maximumFractionDigits: 0 })}
          thresholds={[{ label: "0", value: 0, color: "var(--chart-axis)" }]} />
      </ChartCard>
      <p>{fan.description}</p>
      {fan.notes.map((note) => <p key={note} className="text-muted-foreground">{note}</p>)}
    </>
  );
}

/**
 * A paper or live run read against the expected-behaviour envelope recorded when it was
 * promoted. Read-only: it gates nothing, and a placement is a description, not a test.
 */
export function StrategyRunExpectedBehaviourPanel({ runId }: { runId: string }) {
  const [reading, setReading] = useState<StrategyRunExpectedBehaviour | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    setReading(null); setError(null);
    const controller = new AbortController();
    apiGetJson<StrategyRunExpectedBehaviour>(workstationRunExpectedBehaviourEndpoint(runId), { signal: controller.signal, allowDevelopmentFallback: false })
      .then((next) => { if (!controller.signal.aborted) setReading(next); })
      .catch((failure: unknown) => {
        if (!controller.signal.aborted) setError(`The expected-behaviour reading could not be loaded: ${failureText(failure)}.`);
      });
    return () => controller.abort();
  }, [runId]);

  return (
    <section className="my-4 space-y-2 rounded border border-border p-3 text-xs" aria-label="Expected behaviour">
      <h4 className="font-semibold">Expected behaviour</h4>
      {error ? <p role="status">{error}</p> : !reading ? <p role="status">Loading the expected-behaviour reading…</p> : <>
        {reading.envelope ? (
          <p>Recorded at promotion {formatTimestamp(reading.envelope.recordedAt)}. {describeEnvelope(reading.envelope)}</p>
        ) : null}
        {reading.status === "compared" ? <>
          <FanChart reading={reading} />
          <ExpectedBehaviourTable reading={reading} />
          <p>{reading.detail}</p>
          <TechnicalDetails label="How this is read">
            <p className="leading-5">{EXPECTED_BEHAVIOUR_FAN_METHOD}</p>
            {reading.comparison?.method ? <p className="mt-2 leading-5">{reading.comparison.method}</p> : null}
          </TechnicalDetails>
        </> : <p role="status">{reading.detail}</p>}
      </>}
    </section>
  );
}
