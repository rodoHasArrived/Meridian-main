// Strategy run comparison UI (UX Phase E): the selection tray and the overlaid equity and drawdown
// charts for up to four runs. Split out of strategy-screen.tsx as it was touched.
import { Select } from "@/components/ui/select";
import { seriesPattern } from "@/components/charts/series-pattern";
import { relativePlots, widestObservedGap } from "./strategy-screen.gaps";
import { useMemo, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { X } from "lucide-react";
import { Button } from "@/components/ui/button";
import { EquityCurve } from "@/components/charts/EquityCurve";
import { formatDecimal, formatNumber, formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { RUN_COMPARE_MAX, type RunComparisonOverlay, type WindowPath } from "@/screens/strategy-screen.comparison.view-model";

const SERIES_COLORS = ["var(--chart-series-1)", "var(--chart-series-2)", "var(--chart-series-3)", "var(--chart-series-4)"] as const;

/**
 * The runs selected for comparison, each removable, with the limit stated. A run past the limit is
 * refused with the message from the view model; nothing is dropped silently.
 */
export function RunCompareTray({ selectedRuns, notice, onRemove, onClear, controls }: {
  selectedRuns: readonly { id: string; title: string }[];
  notice: string | null;
  onRemove: (runId: string) => void;
  onClear: () => void;
  controls?: (id: string) => React.ReactNode;
}) {
  if (selectedRuns.length === 0 && !notice) return null;
  return (
    <section aria-label="Runs selected for comparison" className="space-y-1.5" data-compare-tray>
      <div className="flex flex-wrap items-center gap-2">
        <span className="text-xs font-medium text-muted-foreground">{selectedRuns.length} of {RUN_COMPARE_MAX} selected</span>
        <ul className="contents" aria-label="Selected runs">
          {selectedRuns.map((run, index) => {
            const { title } = run;
            return (
              <li key={run.id} className="inline-flex max-w-full flex-wrap items-center gap-1 rounded-md border border-border/70 bg-card py-0.5 pl-2 pr-0.5 text-xs">
                <span aria-hidden="true" className="size-2 rounded-full" style={{ background: SERIES_COLORS[index % SERIES_COLORS.length] }} />
                <span className="break-all">{title.endsWith(` (${run.id})`) ? title.slice(0, -(run.id.length + 3)) : title}</span>
                {controls?.(run.id)}
                <Button type="button" size="sm" variant="ghost" className="h-6 w-6 p-0" aria-label={`Remove ${title} from the comparison`} onClick={() => onRemove(run.id)}>
                  <X className="size-3.5" aria-hidden="true" />
                </Button>
              </li>
            );
          })}
        </ul>
        {selectedRuns.length > 0 ? <Button type="button" size="sm" variant="ghost" onClick={onClear}>Clear selection</Button> : null}
      </div>
      {notice ? <p role="status" className="text-xs text-warning">{notice}</p> : null}
    </section>
  );
}

const index100 = (value: number) => formatNumber(value, { maximumFractionDigits: 2 });
const percent = (value: number) => `${formatNumber(value, { minimumFractionDigits: 1, maximumFractionDigits: 1 })}%`;

/** Overlaid equity (rebased to 100) and drawdown for the compared runs, each with a data table. */
interface BaselineControl {
  baseline?: string;
  onBaseline?: (id: string) => void;
}

export function RunComparisonOverlayCharts({ overlay, loading, ...control }: BaselineControl & {
  overlay: RunComparisonOverlay | { unavailable: string; omitted: string[] } | null;
  loading: boolean;
}) {
  if (loading) return <p role="status" className="text-sm text-muted-foreground">Loading equity curves for the compared runs…</p>;
  if (!overlay) return null;
  if ("unavailable" in overlay) {
    return (
      <div className="space-y-1 text-sm text-muted-foreground" role="status">
        <p>{overlay.unavailable}</p>
        {overlay.omitted.length > 0 ? <p className="text-xs">Not drawn: {overlay.omitted.join("; ")}.</p> : null}
      </div>
    );
  }
  return <WindowInvestigation key={JSON.stringify([overlay.paths.map(path => path.runId), overlay.window, overlay.days.length])} overlay={overlay} {...control} />;
}

function WindowInvestigation({ overlay, baseline: preferred, onBaseline }: BaselineControl & { overlay: RunComparisonOverlay }) {
  const { days, paths, plotted, labels } = overlay;
  const [selected, setSelected] = useState(days.length - 1);
  const [preview, setPreview] = useState<number | null>(null);
  const dateSlider = useRef<HTMLInputElement>(null);
  const [localBaseline, setLocalBaseline] = useState(paths[0]!.runId);
  const [relative, setRelative] = useState(false);
  const baseline = paths.find(path => path.runId === (preferred ?? localBaseline)) ?? paths[0]!;
  const plots = useMemo(() => relative ? relativePlots(overlay, baseline) : overlay, [overlay, baseline, relative]);
  const gaps = useMemo(() => paths.map(path => path === baseline ? null : widestObservedGap(path, baseline, days)), [paths, baseline, days]);
  const day = days[selected]!;
  const cursor = preview === null ? selected : plotted[preview] ?? selected;
  const selectedSlot = plotted.indexOf(selected);
  const crosshair = {
    crosshairIndex: preview ?? (selectedSlot < 0 ? null : selectedSlot),
    onCrosshairChange: setPreview,
    onPointActivate: (slot: number) => setSelected(plotted[slot]!)
  };
  const warnings = new Map<string, string[]>();
  for (const path of paths) {
    const messages = path.comparison ? path.comparison.compatibilityWarnings ?? [] : ["Full-run metrics and compatibility checks unavailable."];
    for (const message of messages) {
      warnings.set(message, [...(warnings.get(message) ?? []), path.label]);
    }
  }

  function jump(path: WindowPath, stage: string, index: number) {
    return (
      <Button type="button" size="sm" variant={index === selected ? "secondary" : "ghost"}
        aria-label={`Inspect ${path.label} ${stage} on ${days[index]}`} aria-pressed={index === selected}
        onClick={() => { setPreview(null); setSelected(index); dateSlider.current?.focus(); }}>
        {days[index]}
      </Button>
    );
  }
  const columns: DenseDataTableColumn<WindowPath>[] = [
    { id: "run", label: "Run", rowHeader: true, render: (path) => <span className="break-all">{path.label}</span> },
    { id: "gap", label: "Widest index gap", render: (path) => {
      if (path === baseline) return "Baseline";
      const widest = gaps[paths.indexOf(path)];
      return widest ? <span className="flex flex-wrap items-center gap-1">
        {signed(widest.gap)} {jump(path, "widest index gap", widest.index)}
      </span> : "No common observations";
    } },
    { id: "coverage", label: "Observed dates", align: "right", render: (path) => `${days.length - path.carries} of ${days.length}` },
    { id: "worst", label: "Worst decline", align: "right", render: (path) => path.decline
      ? percentDetail(path.values[path.decline.trough]!.drawdown) : "No observed decline" },
    { id: "peak", label: "Peak", render: (path) => path.decline ? jump(path, "peak", path.decline.peak) : VALUE_STATE_LABELS.notApplicable },
    { id: "trough", label: "Trough", render: (path) => path.decline ? jump(path, "trough", path.decline.trough) : VALUE_STATE_LABELS.notApplicable },
    { id: "recovery", label: "Recovery", render: (path) => !path.decline ? VALUE_STATE_LABELS.notApplicable : path.decline.recovery === null
      ? "Not observed" : jump(path, "recovery", path.decline.recovery) }
  ];
  const inspection: DenseDataTableColumn<WindowPath>[] = [
    { id: "run", label: "Run", rowHeader: true, render: (path) => <span className="break-all">{path.label}</span> },
    { id: "date", label: "Equity source", render: (path) => path.values[selected]!.observed === day
      ? "Observed on date" : `Carried from ${path.values[selected]!.observed}` },
    { id: "index", label: "Index", align: "right", render: (path) => formatDecimal(path.values[selected]!.index, 2) },
    { id: "gap", label: "Index gap", align: "right", render: path => signed(path.values[selected]!.index - baseline.values[selected]!.index) },
    { id: "loss-gap", label: "Drawdown gap (pp)", align: "right", render: path => signed(path.values[selected]!.drawdown - baseline.values[selected]!.drawdown) },
    { id: "peak", label: "Peak index", align: "right", render: (path) => formatDecimal(path.values[path.values[selected]!.peakIndex]!.index, 2) },
    { id: "loss", label: "Drawdown", align: "right", render: (path) => percentDetail(path.values[selected]!.drawdown) }
  ];
  const series = (entries: RunComparisonOverlay["equity"]) => entries.map((entry) => ({ label: entry.label, color: SERIES_COLORS[entry.slot % SERIES_COLORS.length]!, points: entry.points, area: false }));
  return (
    <section aria-label="Compared run curves" className="scroll-mt-[35vh] space-y-3" data-chart-table="strategy-run-overlay">
      <div>
        <h3 className="text-sm font-semibold">Shared window · {overlay.window.start} to {overlay.window.end}</h3>
        <p className="text-xs text-muted-foreground">Each index starts at 100 using the last equity observed on or before the start.
          Drawdown measures the fall from the highest index so far. Recovery requires a recorded return to that peak within the window.</p>
      </div>
      {overlay.omitted.length > 0 && <p role="status" className="text-sm">Not drawn: {overlay.omitted.join("; ")}.</p>}
      {warnings.size > 0 && <div className="border-l-2 border-warning pl-3 text-xs">
        <strong>Comparison limits</strong>
        <ul>{[...warnings].map(([message, names]) => <li key={message}>{names.join(", ")} · {message}</li>)}</ul>
      </div>}
      {preferred && preferred !== baseline.runId && <p role="status" className="text-xs text-warning">
        The selected baseline has no usable curve. These plots use {baseline.label} as their reference.
      </p>}
      <div className="flex flex-wrap items-center gap-3 text-sm">
        <label className="flex min-w-0 flex-wrap items-center gap-2">Baseline
          <Select className="max-w-full sm:max-w-xs" value={baseline.runId} onChange={event => (onBaseline ?? setLocalBaseline)(event.target.value)}>
            {paths.map(path => <option key={path.runId} value={path.runId}>{path.label}</option>)}
          </Select>
        </label>
        <div role="group" aria-label="Chart values" className="flex flex-wrap gap-1">
          <Button size="sm" variant={relative ? "outline" : "default"} aria-pressed={!relative} onClick={() => setRelative(false)}>Levels</Button>
          <Button size="sm" variant={relative ? "default" : "outline"} aria-pressed={relative} onClick={() => setRelative(true)}>Difference from baseline</Button>
        </div>
        <span className="ml-auto tabular-nums">{preview === null ? "Selected" : "Preview"} · {days[cursor]}</span>
      </div>
      {relative && <p className="text-xs text-muted-foreground">Run minus baseline. A positive drawdown gap means a smaller decline. A carried baseline affects every gap.</p>}
      <ul className="comparison-key text-xs" aria-label="Comparison values">
        {paths.map((path, i) => {
          const point = path.values[cursor]!;
          const base = baseline.values[cursor]!;
          return <li key={path.runId} data-baseline={path === baseline || undefined}>
            <div className="flex items-center gap-2">
              <svg aria-hidden="true" width="28" height="8" className="shrink-0">
                <line x1="0" x2="28" y1="4" y2="4" stroke={SERIES_COLORS[overlay.equity[i]!.slot]} strokeWidth="2" strokeDasharray={seriesPattern({}, i)} />
              </svg>
              {path.label}{path === baseline && " · Baseline"}
            </div>
            <strong className="text-sm">{relative ? signed(point.index - base.index) + " pts" : index100(point.index)}
              {" · "}{relative ? signed(point.drawdown - base.drawdown) + " pp" : percentDetail(point.drawdown)}</strong>
            {point.observed !== days[cursor] && <div>Carried from {point.observed}</div>}
          </li>;
        })}
      </ul>
      <div className="grid gap-4 xl:grid-cols-2">
        <figure className="financial-chart p-2">
          <figcaption className="text-sm font-semibold">{relative ? "Equity gap (index points)" : "Equity, rebased to 100"}</figcaption>
          <div className="h-64">
            <EquityCurve {...crosshair} showLegend={false} series={series(plots.equity)} labels={overlay.labels} fill={false} valueFmt={index100} minValuePadding={0.1} crosshairLabel={relative ? "Move crosshair: Equity gap" : "Move crosshair: Equity index"}
              ariaLabel={relative ? `Equity gap (index points) vs ${baseline.label}` : "Equity of the compared runs, rebased to 100"} accessibleData={plots.equityTable} />
          </div>
        </figure>
        <figure className="financial-chart p-2">
          <figcaption className="text-sm font-semibold">{relative ? "Drawdown gap (percentage points)" : "Drawdown from peak"}</figcaption>
          <div className="h-64">
            <EquityCurve {...crosshair} showLegend={false} series={series(plots.drawdown)} labels={overlay.labels} fill={false} valueFmt={relative ? index100 : percent} minValuePadding={0.5} crosshairLabel={relative ? "Move crosshair: Drawdown gap" : "Move crosshair: Drawdown"}
              ariaLabel={relative ? `Drawdown gap (percentage points) vs ${baseline.label}` : "Drawdown of the compared runs, percent from peak"} accessibleData={plots.drawdownTable} />
          </div>
        </figure>
      </div>
      <p className="text-xs text-muted-foreground">
        {labels.length} of {days.length} dates plotted at equal spacing. Select a point with a click or arrow keys and Enter.
        Use the slider for every date.
      </p>
      <div className="flex flex-wrap items-center gap-3">
        <span role="status" className="text-sm font-semibold tabular-nums">Inspecting {day}{selectedSlot < 0 ? " · between plotted dates" : ""}</span>
        <input ref={dateSlider} className="h-7 min-w-32 flex-1 accent-primary focus-visible:ring-2 focus-visible:ring-primary"
          aria-label="Inspect all comparison dates" type="range" min={0} max={days.length - 1}
          value={selected} aria-valuetext={day}
          onChange={(event) => { setPreview(null); setSelected(event.currentTarget.valueAsNumber); }} />
      </div>
      <DenseDataTable columns={inspection} rows={paths} getRowId={(path) => path.runId}
        ariaLabel={`Run evidence on ${day}`} emptyText="No observations available." />
      <p className="text-xs text-muted-foreground">Gaps subtract the baseline at the same date. Widest index gap uses the largest absolute difference across all dates observed by both runs. Drawdown episodes use each run’s own peak.</p>
      <DenseDataTable columns={columns} rows={paths} getRowId={(path) => path.runId}
        ariaLabel="Worst drawdowns in the shared window" emptyText="No paths available." />
      <TechnicalDetails label="Run sources and calculation basis">
        <p className="text-xs">These are relative equity paths, including any cash movements. No FX adjustment or cash-flow adjustment is applied.
          A carried value uses an earlier observation. Source mix hashes identify inputs but cannot establish equivalent assumptions.
          The comparison and curves are separate reads. Run Compare again to refresh.</p>
        <ul className="mt-2 space-y-2 text-xs">
          {paths.map(({ runId, label, carries, comparison }) => (
            <li key={runId} className="break-all">
              <strong>{label}</strong> · {runId} · {comparison?.mode ?? "Unknown mode"} · {comparison?.engine ?? "Unknown engine"}
              <p>Run updated {comparison?.lastUpdatedAt ? formatTimestamp(comparison.lastUpdatedAt) : "unknown"} · Carried dates {carries} · Financing coverage {comparison?.financingCoverageStatus ?? "unknown"}</p>
              <p>Source mix hash <code>{comparison?.sourceMixHash || "unavailable"}</code></p>
            </li>
          ))}
        </ul>
      </TechnicalDetails>
    </section>
  );
}

function percentDetail(value: number) {
  return value < 0 && value > -0.005 ? "Less than 0.01% decline" : `${formatDecimal(value, 2)}%`;
}

function signed(value: number) {
  if (value !== 0 && Math.abs(value) < 0.005) return value < 0 ? "Between −0.01 and 0" : "Between 0 and +0.01";
  return (value > 0 ? "+" : "") + formatDecimal(value, 2);
}
