// The parameter sweeps kept for a saved definition: a list to reopen one from, the reopened sweep's
// heatmap with its neighbour-stability and deflated-Sharpe notes, and two sweeps of the same
// definition side by side. Every figure is the one the sweep computed when it ran; nothing here
// runs a backtest. Decisions live in `strategy-builder-sweep-experiments.view-model.ts`.
import { useEffect, useMemo, useRef, useState } from "react";
import { MetricTile } from "@/components/data/metric-tile";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { LocalDateText } from "@/components/ui/local-date-text";
import { getStrategyBuilderSweepExperiment, getStrategyBuilderSweepExperiments, isSavedDefinitionMissing } from "@/lib/api/strategy-builder.api";
import { isAbortError } from "@/lib/api-errors";
import { formatTimestamp, pluralizeCount } from "@/lib/format";
import type { StrategyBuilderSweepExperiment, StrategyBuilderSweepExperimentList, StrategyBuilderSweepExperimentSummary } from "@/types";
import { SweepHeatmap } from "@/screens/strategy-builder-charts";
import {
  annotateExperiment,
  buildExperimentComparison,
  buildExperimentGrid,
  compareBlocker,
  describeExperimentDataset,
  describeExperimentSummary,
  formatSummaryBest,
  formatSummaryDeflated,
  MAX_COMPARED_EXPERIMENTS,
  type ExperimentComparisonRow
} from "@/screens/strategy-builder-sweep-experiments.view-model";

type ListState =
  | { status: "loading" }
  | { status: "ready"; list: StrategyBuilderSweepExperimentList }
  | { status: "missing" }
  | { status: "unavailable" };

type ExperimentState = { status: "loading" } | { status: "ready"; experiment: StrategyBuilderSweepExperiment } | { status: "unavailable" };

/** Reads the kept sweeps for a definition, again whenever `refreshKey` changes. */
function useSweepExperimentList(definitionId: string, refreshKey: unknown): ListState {
  const [loaded, setLoaded] = useState<{ definitionId: string; state: ListState } | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    getStrategyBuilderSweepExperiments(definitionId, { signal: controller.signal })
      .then((list) => setLoaded({ definitionId, state: { status: "ready", list } }))
      .catch((error: unknown) => {
        if (controller.signal.aborted || isAbortError(error)) return;
        setLoaded({ definitionId, state: { status: isSavedDefinitionMissing(error) ? "missing" : "unavailable" } });
      });
    return () => controller.abort();
  }, [definitionId, refreshKey]);
  return loaded?.definitionId === definitionId ? loaded.state : { status: "loading" };
}

/** Reads the chosen kept sweeps, each once: a kept sweep never changes, so a loaded one is reused. */
function useSweepExperiments(definitionId: string, experimentIds: readonly string[]): Record<string, ExperimentState> {
  const [cache, setCache] = useState<Record<string, ExperimentState>>({});
  const requested = useRef(new Set<string>());
  const controller = useRef<AbortController | null>(null);
  const key = experimentIds.join("|");
  useEffect(() => () => {
    controller.current?.abort();
    controller.current = null;
    requested.current.clear();
  }, []);
  useEffect(() => {
    controller.current ??= new AbortController();
    const { signal } = controller.current;
    for (const experimentId of key ? key.split("|") : []) {
      const cacheKey = `${definitionId}/${experimentId}`;
      if (requested.current.has(cacheKey)) continue;
      requested.current.add(cacheKey);
      getStrategyBuilderSweepExperiment(definitionId, experimentId, { signal })
        .then((experiment) => setCache((current) => ({ ...current, [cacheKey]: { status: "ready", experiment } })))
        .catch((error: unknown) => {
          if (signal.aborted || isAbortError(error)) return;
          // Not remembered as requested, so choosing it again retries.
          requested.current.delete(cacheKey);
          setCache((current) => ({ ...current, [cacheKey]: { status: "unavailable" } }));
        });
    }
  }, [definitionId, key]);
  return Object.fromEntries(experimentIds.map((id) => [id, cache[`${definitionId}/${id}`] ?? { status: "loading" }]));
}

/** One kept sweep: where its data came from, its heatmap, and whether its best run could be luck. */
export function SweepExperimentView({ experiment, compact = false }: { experiment: StrategyBuilderSweepExperiment; compact?: boolean }) {
  const grid = useMemo(() => buildExperimentGrid(experiment), [experiment]);
  const notes = useMemo(() => annotateExperiment(experiment), [experiment]);
  const tone = (value: "neutral" | "success" | "warning") => (value === "success" ? "success" : value === "warning" ? "warning" : "info");
  return (
    <section aria-label={`Kept sweep ${experiment.experimentId}`} className="min-w-0 space-y-3" data-testid="strategy-builder-sweep-experiment">
      <div className="space-y-0.5">
        <h4 className="text-sm font-semibold text-foreground">Kept {formatTimestamp(experiment.createdAt)}</h4>
        <p className="text-xs leading-5 text-muted-foreground">
          Window <LocalDateText value={experiment.assumptions.from} /> to <LocalDateText value={experiment.assumptions.to} />,{" "}
          {pluralizeCount(experiment.runs.length, "combination")}. {describeExperimentDataset(experiment)}
        </p>
      </div>
      <div className="grid gap-3 sm:grid-cols-2">
        <MetricTile label="Chance the best Sharpe beats luck (deflated)" value={notes.deflatedSharpe} tone={notes.deflatedTone}
          ariaLabel={`Chance the best Sharpe beats luck (deflated): ${notes.deflatedSharpe}`} />
        <MetricTile label="Chosen run at or below the median elsewhere"
          value={notes.overfitting?.tiles.find((tile) => tile.id === "pbo")?.value ?? "Not computed"}
          tone={notes.overfitting?.tone ?? "neutral"}
          ariaLabel={`Chosen run at or below the median elsewhere: ${notes.overfitting?.tiles.find((tile) => tile.id === "pbo")?.value ?? "Not computed"}`} />
      </div>
      {notes.selection ? (
        <Callout tone={tone(notes.selection.tone)} title="Allowance for the number of runs tried">{notes.selection.headline}</Callout>
      ) : null}
      {notes.stability ? (
        <p className="text-sm leading-5 text-foreground" data-testid="strategy-builder-sweep-experiment-stability">{notes.stability}</p>
      ) : null}
      {grid
        ? <SweepHeatmap grid={grid} objective={experiment.objective} />
        : <p className="text-xs leading-5 text-muted-foreground">The heatmap needs exactly two varied parameters; this sweep varied {pluralizeCount(experiment.parameters.length, "parameter")}.</p>}
      {!compact && experiment.warnings.length > 0 ? (
        <details className="text-xs leading-5 text-muted-foreground">
          <summary className="cursor-pointer font-medium text-foreground">What the sweep said to weigh</summary>
          <ul className="mt-1 list-disc space-y-0.5 pl-5">
            {experiment.warnings.map((warning, index) => <li key={`${index}-${warning}`}>{warning}</li>)}
          </ul>
        </details>
      ) : null}
    </section>
  );
}

function ExperimentSlot({ state, compact }: { state: ExperimentState | undefined; compact?: boolean }) {
  if (!state || state.status === "loading") return <p className="text-sm text-muted-foreground" role="status">Loading the kept sweep…</p>;
  if (state.status === "unavailable") return <Callout tone="warning" title="The kept sweep could not be loaded">It may have been damaged, or the service is unavailable.</Callout>;
  return <SweepExperimentView experiment={state.experiment} compact={compact} />;
}

function ExperimentComparison({ left, right }: { left: StrategyBuilderSweepExperiment; right: StrategyBuilderSweepExperiment }) {
  const blocker = compareBlocker([left, right]);
  const rows = useMemo(() => (blocker ? [] : buildExperimentComparison(left, right)), [blocker, left, right]);
  const columns = useMemo<DenseDataTableColumn<ExperimentComparisonRow>[]>(() => [
    { id: "label", label: "Measure", rowHeader: true, render: (row) => row.label },
    { id: "left", label: "First sweep", render: (row) => <span className={row.differs ? "font-semibold" : undefined}>{row.left}</span> },
    { id: "right", label: "Second sweep", render: (row) => <span className={row.differs ? "font-semibold" : undefined}>{row.right}</span> }
  ], []);
  if (blocker) return <Callout tone="warning" title="These sweeps cannot be compared">{blocker}</Callout>;
  return (
    <section aria-label="Two kept sweeps compared" className="min-w-0 space-y-3" data-testid="strategy-builder-sweep-experiment-compare">
      <DenseDataTable ariaLabel="Kept sweeps compared" columns={columns} rows={rows} getRowId={(row) => row.id} maxVisibleRows={null}
        emptyText="Nothing to compare." />
      <div className="grid gap-4 xl:grid-cols-2">
        <SweepExperimentView experiment={left} compact />
        <SweepExperimentView experiment={right} compact />
      </div>
    </section>
  );
}

/**
 * The sweeps kept for a saved definition. `refreshKey` should change when a sweep finishes so a
 * new one appears without reloading.
 */
export function RetainedSweepExperiments({ definitionId, refreshKey }: { definitionId: string; refreshKey?: unknown }) {
  const listState = useSweepExperimentList(definitionId, refreshKey);
  const [opened, setOpened] = useState<string | null>(null);
  const [compared, setCompared] = useState<string[]>([]);
  const wanted = useMemo(() => [...new Set([...(opened ? [opened] : []), ...compared])], [opened, compared]);
  const experiments = useSweepExperiments(definitionId, wanted);

  const toggleCompare = (experimentId: string) => setCompared((current) => current.includes(experimentId)
    ? current.filter((id) => id !== experimentId)
    : [...current, experimentId].slice(-MAX_COMPARED_EXPERIMENTS));

  const columns = useMemo<DenseDataTableColumn<StrategyBuilderSweepExperimentSummary>[]>(() => [
    { id: "created", label: "Kept", rowHeader: true, sortValue: (row) => row.createdAt, render: (row) => formatTimestamp(row.createdAt) },
    { id: "study", label: "Sweep", render: (row) => describeExperimentSummary(row) },
    { id: "window", label: "Window", render: (row) => <span className="whitespace-nowrap"><LocalDateText value={row.from} /> to <LocalDateText value={row.to} /></span> },
    { id: "best", label: "Best objective", numeric: true, render: (row) => formatSummaryBest(row) },
    { id: "deflated", label: "Deflated Sharpe", numeric: true, render: (row) => formatSummaryDeflated(row) },
    {
      id: "actions", label: "", srLabel: "Actions", align: "right",
      render: (row) => (
        <span className="inline-flex gap-2">
          <Button type="button" size="sm" variant={opened === row.experimentId ? "default" : "outline"}
            aria-pressed={opened === row.experimentId} aria-label={`Open the sweep kept ${formatTimestamp(row.createdAt)}`}
            onClick={() => setOpened((current) => (current === row.experimentId ? null : row.experimentId))}>
            Open
          </Button>
          <Button type="button" size="sm" variant={compared.includes(row.experimentId) ? "default" : "outline"}
            aria-pressed={compared.includes(row.experimentId)} aria-label={`Compare the sweep kept ${formatTimestamp(row.createdAt)}`}
            onClick={() => toggleCompare(row.experimentId)}>
            Compare
          </Button>
        </span>
      )
    }
  ], [compared, opened]);

  const readyCompared = compared
    .map((id) => experiments[id])
    .flatMap((state) => (state?.status === "ready" ? [state.experiment] : []));

  return (
    <section aria-label="Kept sweeps" className="min-w-0 space-y-3" data-testid="strategy-builder-sweep-experiments">
      <h4 className="text-sm font-semibold text-foreground">Kept sweeps of this definition</h4>
      <p className="text-xs leading-5 text-muted-foreground">
        Each sweep run against the saved definition is kept with every combination's figures, so it can be reopened or set beside
        another without running it again. The figures are those of the window and data the sweep read.
      </p>
      {listState.status === "loading" ? <p className="text-sm text-muted-foreground" role="status">Loading kept sweeps…</p> : null}
      {listState.status === "missing" ? <p className="text-sm text-muted-foreground">This definition is no longer saved, so no sweeps are kept for it.</p> : null}
      {listState.status === "unavailable" ? <p className="text-sm text-muted-foreground">Kept sweeps could not be loaded.</p> : null}
      {listState.status === "ready" ? (
        <>
          {listState.list.unreadable > 0 ? (
            <Callout tone="warning" title="Some kept sweeps could not be read">
              {pluralizeCount(listState.list.unreadable, "file")} failed to read or no longer matched its own content hash, and {listState.list.unreadable === 1 ? "is" : "are"} not shown.
            </Callout>
          ) : null}
          <DenseDataTable ariaLabel="Kept sweeps" columns={columns} rows={listState.list.experiments} getRowId={(row) => row.experimentId}
            emptyText="No sweep has been kept for this definition yet. Run a sweep with the definition saved and it is kept here." />
        </>
      ) : null}
      {opened ? <ExperimentSlot state={experiments[opened]} /> : null}
      {compared.length === MAX_COMPARED_EXPERIMENTS ? (
        readyCompared.length === MAX_COMPARED_EXPERIMENTS
          ? <ExperimentComparison left={readyCompared[0]!} right={readyCompared[1]!} />
          : compared.some((id) => experiments[id]?.status === "unavailable")
            ? <Callout tone="warning" title="A kept sweep could not be loaded">The comparison needs both sweeps.</Callout>
            : <p className="text-sm text-muted-foreground" role="status">Loading the sweeps to compare…</p>
      ) : compared.length === 1 ? (
        <p className="text-xs leading-5 text-muted-foreground">Choose one more kept sweep to compare.</p>
      ) : null}
    </section>
  );
}
