import { useEffect, useState } from "react";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { StatusBadge } from "@/design-system/status";
import { apiGetJson } from "@/lib/api";
import { workstationRunResearchComparisonEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { StrategyRunBehaviourMeasure, StrategyRunResearchComparison } from "@/types";
import { behaviourReading, formatBehaviourRange, formatBehaviourRatio, formatBehaviourValue, formatBehaviourWindow } from "./strategy-screen.research-comparison.format";

/**
 * One measure as a stacked block. The panel sits in a narrow dialog, where a seven-column table
 * pushed the run's own figures and the reading off screen.
 */
export function MeasureItem({ measure }: { measure: StrategyRunBehaviourMeasure }) {
  const reading = behaviourReading(measure.reading);
  return (
    <li aria-label={`${measure.label}: ${reading.label}`} className="space-y-1 rounded border border-border p-2">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <span className="font-medium">{measure.label}</span>
        <StatusBadge status={reading.severity} label={reading.label} />
      </div>
      <dl className="grid grid-cols-2 gap-x-3 gap-y-1 sm:grid-cols-4">
        <div><dt className="text-muted-foreground">Backtest</dt><dd className="tabular-nums">{formatBehaviourValue(measure.research, measure.unit)}</dd></div>
        <div><dt className="text-muted-foreground">This run</dt><dd className="tabular-nums">{formatBehaviourValue(measure.observed, measure.unit)}</dd></div>
        <div><dt className="text-muted-foreground">Ratio</dt><dd className="tabular-nums">{formatBehaviourRatio(measure.ratio)}</dd></div>
        <div><dt className="text-muted-foreground">Range for this run</dt><dd className="tabular-nums">{formatBehaviourRange(measure)}</dd></div>
      </dl>
      <p>{measure.detail}</p>
    </li>
  );
}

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
          {comparison.measures?.length
            ? <ul aria-label="Run behaviour compared with the backtest" className="space-y-2">{comparison.measures.map((measure) => <MeasureItem key={measure.code} measure={measure} />)}</ul>
            : <p>No measures were returned for this comparison.</p>}
          {comparison.observed ? <p>{formatBehaviourWindow("Run", comparison.observed)}</p> : null}
          {comparison.research ? <p>{formatBehaviourWindow("Backtest", comparison.research)}</p> : null}
          {comparison.notes?.length ? <ul aria-label="Comparison notes" className="list-disc space-y-1 pl-5">{comparison.notes.map((note) => <li key={note}>{note}</li>)}</ul> : null}
          {comparison.method ? <TechnicalDetails label="How this is measured"><p className="leading-5">{comparison.method}</p></TechnicalDetails> : null}
        </> : null}
      </>}
    </section>
  );
}
