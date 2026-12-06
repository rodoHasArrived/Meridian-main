import { useEffect, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { StatusBadge } from "@/design-system/status";
import { apiGetJson } from "@/lib/api";
import { workstationRunResearchComparisonEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { StrategyRunBehaviourMeasure, StrategyRunResearchComparison } from "@/types";
import { behaviourReading, formatBehaviourRange, formatBehaviourRatio, formatBehaviourValue, formatBehaviourWindow } from "./strategy-screen.research-comparison.format";

const MEASURE_COLUMNS: DenseDataTableColumn<StrategyRunBehaviourMeasure>[] = [
  { id: "measure", label: "Measure", rowHeader: true, render: (measure) => measure.label },
  { id: "research", label: "Backtest", numeric: true, render: (measure) => formatBehaviourValue(measure.research, measure.unit) },
  { id: "observed", label: "This run", numeric: true, render: (measure) => formatBehaviourValue(measure.observed, measure.unit) },
  { id: "ratio", label: "Ratio", numeric: true, render: (measure) => formatBehaviourRatio(measure.ratio) },
  { id: "range", label: "Range for this run", render: (measure) => formatBehaviourRange(measure) },
  { id: "reading", label: "Reading", render: (measure) => { const reading = behaviourReading(measure.reading); return <StatusBadge status={reading.severity} label={reading.label} />; } },
  { id: "detail", label: "Detail", render: (measure) => measure.detail }
];

/** How a paper or live run behaved beside the backtest it descends from. */
export function StrategyRunResearchComparisonPanel({ runId }: { runId: string }) {
  const [comparison, setComparison] = useState<StrategyRunResearchComparison | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    setComparison(null); setError(null);
    const controller = new AbortController();
    void apiGetJson<StrategyRunResearchComparison>(workstationRunResearchComparisonEndpoint(runId), { signal: controller.signal, allowDevelopmentFallback: false })
      .then((next) => { if (!controller.signal.aborted) setComparison(next); })
      .catch((failure: unknown) => {
        if (controller.signal.aborted) return;
        const reason = failure instanceof Error && failure.message.trim() ? failure.message.trim().replace(/[.\s]+$/, "") : "the service gave no reason";
        setError(`The comparison with research could not be loaded: ${reason}.`);
      });
    return () => controller.abort();
  }, [runId]);

  const compared = comparison?.status === "compared";
  return (
    <section className="my-4 space-y-2 rounded border border-border p-3 text-xs" aria-label="Compared with research">
      <h4 className="font-semibold">Compared with research</h4>
      {error ? <p role="status">{error}</p> : !comparison ? <p role="status">Loading the comparison with research…</p> : <>
        <p>{comparison.summary}</p>
        {compared ? <>
          <DenseDataTable<StrategyRunBehaviourMeasure>
            ariaLabel="Run behaviour compared with the backtest"
            columns={MEASURE_COLUMNS}
            rows={comparison.measures ?? []}
            getRowId={(measure) => measure.code}
            getRowAriaLabel={(measure) => `${measure.label}: ${behaviourReading(measure.reading).label}`}
            emptyText="No measures were returned for this comparison."
            maxVisibleRows={null}
          />
          {comparison.observed ? <p>{formatBehaviourWindow("Run", comparison.observed)}</p> : null}
          {comparison.research ? <p>{formatBehaviourWindow("Backtest", comparison.research)}</p> : null}
          {comparison.notes?.length ? <ul aria-label="Comparison notes" className="list-disc space-y-1 pl-5">{comparison.notes.map((note) => <li key={note}>{note}</li>)}</ul> : null}
          {comparison.method ? <TechnicalDetails label="How this is measured"><p className="leading-5">{comparison.method}</p></TechnicalDetails> : null}
        </> : null}
      </>}
    </section>
  );
}
