// Saved research runs: the form that saves the backtest the settings describe, the list kept on
// the server, and two of them side by side (both equity curves, their figures with the
// difference, and what differs between what each was asked to do).
import { useId, useMemo } from "react";
import { FolderOpen, GitCompareArrows, Save, Trash2 } from "lucide-react";
import { ChartCard, TimeSeriesChart } from "@/components/charts";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { LocalDateText } from "@/components/ui/local-date-text";
import { formatCount, formatDecimal, formatTimestamp } from "@/lib/format";
import type { StrategyBuilderSavedRunSummary } from "@/types";
import type { RunComparison, SavedRunNotice, StrategyBuilderSavedRunsState } from "@/screens/strategy-builder-saved-runs.state";
import {
  buildEquityComparison,
  buildRunComparisonRows,
  buildRunDifferences,
  formatComparisonAxis,
  MAX_COMPARED_RUNS,
  type RunComparisonRow,
  type RunDifference
} from "@/screens/strategy-builder-saved-runs.view-model";
import { NORMALISED_EQUITY_NOTE, SAVE_RUN_HINT, SAVED_RUNS_NOTICE } from "@/screens/strategy-builder-screen.copy";
import { NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";

const signed = (value: number | null) => formatDecimal(value, 2, { signed: true });

function Notice({ notice }: { notice: SavedRunNotice | null }) {
  return (
    <div aria-live="polite">
      {notice ? (
        <p role={notice.tone === "danger" ? "alert" : "status"} className={notice.tone === "danger" ? "text-sm text-danger" : "text-sm text-muted-foreground"}>
          {notice.text}
        </p>
      ) : null}
    </div>
  );
}

/** Sits under the backtest's run button: names and saves the run the settings describe. */
export function SaveRunForm({ savedRuns }: { savedRuns: StrategyBuilderSavedRunsState }) {
  const id = useId();
  const blocker = savedRuns.saveBlocker;
  const saving = savedRuns.activity === "saving";
  return (
    <form className="space-y-2 rounded-[var(--radius-card)] border border-border/70 p-3" aria-label="Save this run" noValidate
      data-testid="strategy-builder-save-run"
      onSubmit={(event) => {
        event.preventDefault();
        if (!blocker) savedRuns.save();
      }}>
      <h4 className="text-sm font-semibold text-foreground">Save this run</h4>
      <p className="text-xs leading-5 text-muted-foreground">{SAVE_RUN_HINT}</p>
      <div className="flex flex-wrap items-end gap-3">
        <div className="min-w-0 flex-1 sm:max-w-sm">
          <label htmlFor={`${id}-name`} className="mb-1 block text-xs font-medium text-muted-foreground">Name (optional)</label>
          <Input id={`${id}-name`} value={savedRuns.name} maxLength={120} autoComplete="off" placeholder="Named after the definition and window when blank"
            onChange={(event) => savedRuns.setName(event.target.value)} />
        </div>
        <Button type="submit" variant="outline" busy={saving} busyLabel="Saving run" disabled={blocker !== null} disabledReason={blocker}>
          <Save className="h-4 w-4" aria-hidden="true" />
          <span className="ml-1.5">Save this run</span>
        </Button>
        {blocker && !saving ? <span className="text-xs text-muted-foreground">{blocker}</span> : null}
      </div>
      <div aria-live="polite">
        {saving ? <p role="status" className="text-sm text-muted-foreground">Rerunning the backtest on the server and saving it.</p> : null}
      </div>
      <Notice notice={savedRuns.saveNotice} />
    </form>
  );
}

function LineSwatch({ color, dashed = false }: { color: string; dashed?: boolean }) {
  return <span aria-hidden="true" className="inline-block w-3.5" style={{ borderTop: `2px ${dashed ? "dashed" : "solid"} ${color}` }} />;
}

function RunComparisonView({ comparison, onClose }: { comparison: RunComparison; onClose: () => void }) {
  const { a, b } = comparison;
  const equity = useMemo(() => buildEquityComparison(a, b), [a, b]);
  const figures = useMemo(() => buildRunComparisonRows(a, b), [a, b]);
  const differences = useMemo(() => buildRunDifferences(a, b), [a, b]);
  const normalised = equity?.normalised ?? false;

  const figureColumns = useMemo<DenseDataTableColumn<RunComparisonRow>[]>(() => [
    { id: "group", label: "Section", sortValue: (row) => row.group, render: (row) => row.group },
    { id: "label", label: "Figure", rowHeader: true, render: (row) => row.label },
    { id: "a", label: `A: ${a.name}`, numeric: true, render: (row) => row.a },
    { id: "b", label: `B: ${b.name}`, numeric: true, render: (row) => row.b },
    { id: "difference", label: "B less A", numeric: true, render: (row) => row.difference }
  ], [a.name, b.name]);

  const differenceColumns = useMemo<DenseDataTableColumn<RunDifference>[]>(() => [
    { id: "kind", label: "Kind", sortValue: (row) => row.kind, render: (row) => row.kind },
    { id: "label", label: "What differs", rowHeader: true, render: (row) => (row.kind === "Parameter" ? <code className="font-mono">{row.label}</code> : row.label) },
    { id: "a", label: `A: ${a.name}`, render: (row) => <span className="whitespace-normal font-mono">{row.a}</span> },
    { id: "b", label: `B: ${b.name}`, render: (row) => <span className="whitespace-normal font-mono">{row.b}</span> }
  ], [a.name, b.name]);

  return (
    <section aria-label="Comparison of two saved runs" className="min-w-0 space-y-4 rounded-[var(--radius-card)] border border-border bg-secondary/10 p-3"
      data-testid="strategy-builder-run-comparison">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div className="min-w-0">
          <h3 className="text-base font-semibold text-foreground">Comparison</h3>
          <p className="text-sm text-foreground">
            <strong>A</strong>: {a.name} (<LocalDateText value={a.request.from} /> to <LocalDateText value={a.request.to} />).{" "}
            <strong>B</strong>: {b.name} (<LocalDateText value={b.request.from} /> to <LocalDateText value={b.request.to} />).
          </p>
        </div>
        <Button type="button" size="sm" variant="ghost" onClick={onClose}>Close comparison</Button>
      </div>

      {equity ? (
        <div className="min-w-0 space-y-2">
          {normalised ? <Callout tone="info" title="Equity is shown relative to each run's starting cash">{NORMALISED_EQUITY_NOTE}</Callout> : null}
          <ChartCard title={normalised ? "Equity, each as a percentage of its starting equity" : "Equity curves"}
            subtitle="Portfolio value at each day's close for both runs on one day axis" height={300}>
            <div className="flex h-full flex-col">
              <div className="flex flex-wrap gap-x-4 gap-y-1 px-2 pb-1.5 text-xs text-muted-foreground">
                {equity.series.map((line) => (
                  <span key={line.label} className="inline-flex items-center gap-1.5">
                    <LineSwatch color={line.color} dashed={line.dashed} />
                    {line.label}
                  </span>
                ))}
              </div>
              <div className="min-h-0 flex-1">
                <TimeSeriesChart ariaLabel="Equity of the two saved runs" ariaDescription={equity.description} accessibleData={equity.accessibleData}
                  labels={equity.labels} series={equity.series} valueFmt={formatComparisonAxis} />
              </div>
            </div>
          </ChartCard>
        </div>
      ) : (
        <p className="text-sm text-muted-foreground">Neither run kept enough days of equity to draw a curve.</p>
      )}

      <div className="min-w-0 space-y-2">
        <h4 className="text-sm font-semibold text-foreground">What differs between the two</h4>
        <p className="text-xs leading-5 text-muted-foreground">
          The definition's parameters, the backtest settings and the other parts of the definition that are not the same in A and B.
        </p>
        <DenseDataTable ariaLabel="Differences between the two runs" columns={differenceColumns} rows={differences} getRowId={(row) => row.id}
          emptyText="The two runs were asked to do the same thing: same definition, same settings." />
      </div>

      <div className="min-w-0 space-y-2">
        <h4 className="text-sm font-semibold text-foreground">Figures side by side</h4>
        <p className="text-xs leading-5 text-muted-foreground">
          The last column is B less A, in the figure's own unit; for returns, shares and rates it is in percentage points (pts).
        </p>
        <DenseDataTable ariaLabel="Figures of the two runs" columns={figureColumns} rows={figures} getRowId={(row) => row.id}
          emptyText="Neither run has figures." />
      </div>
    </section>
  );
}

export function StrategyBuilderSavedRunsPanel({ savedRuns }: { savedRuns: StrategyBuilderSavedRunsState }) {
  const { selected, waiting, toggle, load, remove } = savedRuns;
  const order = (runId: string) => {
    const index = selected.indexOf(runId);
    return index < 0 ? null : index === 0 ? "A" : "B";
  };
  const columns = useMemo<DenseDataTableColumn<StrategyBuilderSavedRunSummary>[]>(() => [
    {
      id: "compare", label: "Compare", srLabel: "Choose to compare",
      render: (row) => {
        const index = selected.indexOf(row.runId);
        return (
          <Checkbox checked={index >= 0} aria-label={`Compare ${row.name}`} label={index < 0 ? undefined : index === 0 ? "A" : "B"}
            onCheckedChange={() => toggle(row.runId)} />
        );
      }
    },
    { id: "name", label: "Name", rowHeader: true, sortValue: (row) => row.name, render: (row) => <span className="font-medium text-foreground">{row.name}</span> },
    { id: "definition", label: "Definition", sortValue: (row) => row.definitionName, render: (row) => row.definitionName || NOT_AVAILABLE },
    {
      id: "window", label: "Window", sortValue: (row) => row.from,
      render: (row) => <span className="whitespace-nowrap"><LocalDateText value={row.from} /> to <LocalDateText value={row.to} /></span>
    },
    { id: "netPnl", label: "Net P&L", numeric: true, sortValue: (row) => row.netPnl, render: (row) => signed(row.netPnl) },
    { id: "ruleContribution", label: "Rule contribution", numeric: true, sortValue: (row) => row.ruleContribution, render: (row) => signed(row.ruleContribution) },
    { id: "closedTrades", label: "Closed trades", numeric: true, sortValue: (row) => row.closedTrades, render: (row) => formatCount(row.closedTrades) },
    { id: "savedBy", label: "Saved by", sortValue: (row) => row.savedBy, render: (row) => row.savedBy },
    { id: "savedAt", label: "Saved", sortValue: (row) => row.savedAt, render: (row) => formatTimestamp(row.savedAt) },
    {
      id: "actions", label: "", srLabel: "Actions", align: "right",
      render: (row) => (
        <span className="inline-flex items-center gap-1">
          <Button type="button" size="sm" variant="outline" aria-label={`Load the definition of ${row.name}`} disabled={waiting !== null} disabledReason={waiting}
            onClick={() => load(row)}>
            <FolderOpen className="h-3.5 w-3.5" aria-hidden="true" />
            <span className="ml-1.5">Load definition</span>
          </Button>
          <Button type="button" size="sm" variant="destructive" aria-label={`Delete ${row.name}`} disabled={waiting !== null} disabledReason={waiting}
            onClick={() => remove(row)}>
            <Trash2 className="h-3.5 w-3.5" aria-hidden="true" />
            <span className="ml-1.5">Delete</span>
          </Button>
        </span>
      )
    }
  ], [load, remove, selected, toggle, waiting]);

  const compareBlocker = waiting
    ?? (selected.length === MAX_COMPARED_RUNS ? null : selected.length === 0 ? "Tick two runs to compare." : "Tick one more run to compare.");
  const chosen = (savedRuns.runs ?? []).filter((run) => order(run.runId) !== null).sort((left, right) => selected.indexOf(left.runId) - selected.indexOf(right.runId));

  return (
    <Card role="region" aria-label="Saved runs" className="min-w-0" data-testid="strategy-builder-saved-runs">
      <CardHeader>
        <CardTitle>Saved runs</CardTitle>
        <CardDescription>{SAVED_RUNS_NOTICE}</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3 p-4">
        {savedRuns.listError ? <p role="alert" className="text-sm text-danger">{savedRuns.listError}</p> : null}
        {!savedRuns.runs && !savedRuns.listError ? <p className="text-sm text-muted-foreground">Loading saved runs.</p> : null}
        {savedRuns.runs ? (
          <>
            <DenseDataTable ariaLabel="Saved runs" columns={columns} rows={savedRuns.runs} getRowId={(row) => row.runId}
              emptyText="No runs have been saved yet. Use Save this run under the backtest settings." />
            {savedRuns.runs.length > 0 ? (
              <div className="flex flex-wrap items-center gap-3">
                <Button type="button" busy={savedRuns.activity === "comparing"} busyLabel="Loading the two runs" disabled={compareBlocker !== null}
                  disabledReason={compareBlocker} onClick={savedRuns.compare}>
                  <GitCompareArrows className="h-4 w-4" aria-hidden="true" />
                  <span className="ml-1.5">Compare the two ticked runs</span>
                </Button>
                <span className="text-xs text-muted-foreground" data-testid="strategy-builder-saved-runs-chosen">
                  {chosen.length === 0
                    ? "Tick two runs. The first ticked is A, the second B; ticking a third lets go of the first."
                    : chosen.map((run) => `${order(run.runId)}: ${run.name}`).join(" · ")}
                </span>
              </div>
            ) : null}
          </>
        ) : null}
        <Notice notice={savedRuns.notice} />
        {savedRuns.comparison ? <RunComparisonView comparison={savedRuns.comparison} onClose={savedRuns.closeComparison} /> : null}
      </CardContent>
    </Card>
  );
}
