// What each research study returned: the sweep's combinations and two-parameter grid, the
// walk-forward's out-of-sample totals and windows, and the cost ladder with its breakeven. Every
// response's error, validation findings and warnings are shown the way the single backtest shows them.
import { useMemo, type ReactNode } from "react";
import { ChartCard, EquityCurve } from "@/components/charts";
import { MetricTile } from "@/components/data/metric-tile";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { LocalDateText } from "@/components/ui/local-date-text";
import { formatCount, formatDecimal, pluralizeCount } from "@/lib/format";
import type {
  StrategyBuilderCostSensitivityResponse,
  StrategyBuilderSweepResponse,
  StrategyBuilderValidation,
  StrategyBuilderWalkForwardResponse
} from "@/types";
import { SECURITY_MASTER_UNAVAILABLE_TITLE, STUDY_STALE_DETAIL, STUDY_STALE_TITLE } from "@/screens/strategy-builder-screen.copy";
import { formatAmount, formatShare, formatTradeReturn, NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";
import {
  buildCostChart,
  buildCostRows,
  buildNeighbourRows,
  buildSweepGrid,
  buildSweepRows,
  buildWalkForwardRows,
  describeDropOff,
  describeSelection,
  describeStability,
  formatBasisPoints,
  formatObjective,
  formatParameterSet,
  formatParameterValue,
  objectiveLabel,
  sweepParameterNames,
  type CostRow,
  type NeighbourRow,
  type SweepGridCell,
  type SweepGridRow,
  type SweepRow,
  type WalkForwardRow
} from "@/screens/strategy-builder-studies.view-model";

const signed = (value: number | null) => formatDecimal(value, 2, { signed: true });
const toneOf = (value: number | null | undefined) => (typeof value !== "number" || value === 0 ? "neutral" : value > 0 ? "success" : "danger");

/** The parts every study response shares: why it did not run, what the service found, and what to weigh. */
export function StudyNotices({ subject, error, validation, completed, stale, warnings, staleDetail = STUDY_STALE_DETAIL }: {
  /** Names the study in headings, e.g. "sweep". */
  subject: string;
  error: string | null | undefined;
  validation: StrategyBuilderValidation;
  /** The study produced runs; findings are listed only when it did not. */
  completed: boolean;
  stale: boolean;
  warnings: readonly string[] | null | undefined;
  /** What changed, when the study depends on more than the definition. */
  staleDetail?: string;
}) {
  const blocking = validation.diagnostics.filter((diagnostic) => diagnostic.severity === "Error");
  return (
    <>
      {error ? (
        <div role="alert" className="rounded-[2px] border border-danger/60 border-l-[3px] bg-danger/10 px-3.5 py-3">
          <p className="font-semibold text-foreground">The {subject} did not complete</p>
          <p className="mt-0.5 text-sm leading-5 text-foreground">{error}</p>
        </div>
      ) : null}
      {!completed && blocking.length > 0 ? (
        <Callout tone="danger" title="The service found errors in the definition">
          {blocking.map((finding) => (finding.path ? `${finding.path}: ${finding.message}` : finding.message)).join(" ")}
        </Callout>
      ) : null}
      {stale ? <Callout tone="warning" title={STUDY_STALE_TITLE}>{staleDetail}</Callout> : null}
      {validation.securityMasterAvailable === false ? (
        <Callout tone="warning" title={SECURITY_MASTER_UNAVAILABLE_TITLE}>
          This study did not check instruments against the Security Master and applied no recorded dividends or splits.
        </Callout>
      ) : null}
      {warnings && warnings.length > 0 ? (
        <section aria-label={`Warnings from the ${subject}`} className="rounded-[2px] border border-border border-l-[3px] border-l-warning bg-warning/10 px-3.5 py-3">
          <h4 className="text-sm font-semibold text-foreground">What to know when reading this result</h4>
          <ul className="mt-1 list-disc space-y-0.5 pl-5 text-sm leading-5 text-foreground">
            {warnings.map((warning, index) => <li key={`${index}-${warning}`}>{warning}</li>)}
          </ul>
        </section>
      ) : null}
    </>
  );
}

function RunError({ children }: { children: ReactNode }) {
  return children ? <span className="whitespace-normal text-danger">{children}</span> : null;
}

// --- Parameter sweep ---

/** Shading runs from the lowest objective (none) to the highest; the figure is always printed. */
function GridCell({ cell, objective }: { cell: SweepGridCell | null; objective: string }) {
  if (!cell) return <span className="text-muted-foreground">{NOT_AVAILABLE}</span>;
  if (cell.share === null) return <span className="text-danger">{cell.failed ? "Failed" : NOT_AVAILABLE}</span>;
  return (
    <span
      className={cell.best ? "block rounded-[2px] px-1.5 py-0.5 font-semibold ring-2 ring-[var(--interaction-selected)]" : "block rounded-[2px] px-1.5 py-0.5"}
      style={{ backgroundColor: `color-mix(in srgb, var(--chart-equity, #2E7655) ${Math.round(cell.share * 40)}%, transparent)` }}
    >
      {formatObjective(objective, cell.objective)}
      {cell.best ? <span className="ml-1 text-xs font-normal">(best)</span> : null}
    </span>
  );
}

/** How far the search itself could explain the best run, and how the runs next to it scored. */
function SelectionEvidence({ result }: { result: StrategyBuilderSweepResponse }) {
  const selection = useMemo(() => describeSelection(result.selection), [result.selection]);
  const neighbours = useMemo(() => buildNeighbourRows(result), [result]);
  const stability = describeStability(result.stability);
  const objective = result.objective;

  const columns = useMemo<DenseDataTableColumn<NeighbourRow>[]>(() => [
    { id: "parameter", label: "Parameter changed", rowHeader: true, render: (row) => row.parameter },
    { id: "value", label: "Neighbouring value", numeric: true, render: (row) => formatParameterValue(row.value) },
    { id: "run", label: "Run", numeric: true, render: (row) => formatCount(row.position) },
    { id: "objective", label: `Objective: ${objectiveLabel(objective)}`, numeric: true, render: (row) => formatObjective(objective, row.objective) },
    { id: "retention", label: "Share of the best objective", numeric: true, render: (row) => formatShare(row.retention) }
  ], [objective]);

  if (!selection && neighbours.length === 0) return null;
  return (
    <section aria-label="Could the best run be luck" className="min-w-0 space-y-3" data-testid="strategy-builder-sweep-selection">
      <h4 className="text-sm font-semibold text-foreground">Could the best run be luck?</h4>
      {selection ? (
        <>
          <Callout tone={selection.tone === "success" ? "success" : selection.tone === "warning" ? "warning" : "info"}
            title={selection.tone === "warning" ? "The search may explain the result" : "Allowance for the number of runs tried"}>
            {selection.headline}
          </Callout>
          <div className="grid gap-3 sm:grid-cols-2 xl:grid-cols-3">
            {selection.tiles.map((tile) => (
              <MetricTile key={tile.id} label={tile.label} value={tile.value} tone={tile.tone} ariaLabel={`${tile.label}: ${tile.value}`} />
            ))}
          </div>
          {selection.method.length > 0 ? (
            <details className="text-xs leading-5 text-muted-foreground">
              <summary className="cursor-pointer font-medium text-foreground">How these figures are worked out</summary>
              <ul className="mt-1 list-disc space-y-0.5 pl-5">
                {selection.method.map((line, index) => <li key={`${index}-${line}`}>{line}</li>)}
              </ul>
            </details>
          ) : null}
        </>
      ) : null}
      {neighbours.length > 0 ? (
        <>
          {stability ? <p className="text-sm leading-5 text-foreground" data-testid="strategy-builder-sweep-stability">{stability}</p> : null}
          <DenseDataTable ariaLabel="Runs one step from the best" columns={columns} rows={neighbours} getRowId={(row) => row.id}
            maxVisibleRows={null} emptyText="The best run has no neighbouring runs." />
        </>
      ) : null}
    </section>
  );
}

export function SweepResults({ result, stale, onApply }: {
  result: StrategyBuilderSweepResponse;
  stale: boolean;
  onApply: (parameters: Record<string, number>) => void;
}) {
  const rows = useMemo(() => buildSweepRows(result), [result]);
  const names = useMemo(() => sweepParameterNames(rows), [rows]);
  const grid = useMemo(() => buildSweepGrid(rows), [rows]);
  const objective = result.objective;
  const best = rows.find((row) => row.best) ?? null;
  const failed = rows.filter((row) => row.error !== null).length;

  const columns = useMemo<DenseDataTableColumn<SweepRow>[]>(() => [
    {
      id: "position", label: "Run", rowHeader: true, sortValue: (row) => row.position,
      render: (row) => (
        <span className="inline-flex items-center gap-2">
          {formatCount(row.position)}
          {row.best ? <Badge variant="success">Best</Badge> : null}
        </span>
      )
    },
    ...names.map((name): DenseDataTableColumn<SweepRow> => ({
      id: `parameter:${name}`, label: name, numeric: true, sortValue: (row) => row.parameters[name],
      render: (row) => (name in row.parameters ? formatParameterValue(row.parameters[name]!) : NOT_AVAILABLE)
    })),
    { id: "objective", label: `Objective: ${objectiveLabel(objective)}`, numeric: true, sortValue: (row) => row.objective, render: (row) => formatObjective(objective, row.objective) },
    { id: "ruleContribution", label: "Rule contribution", numeric: true, sortValue: (row) => row.ruleContribution, render: (row) => signed(row.ruleContribution) },
    { id: "netPnl", label: "Net P&L", numeric: true, sortValue: (row) => row.netPnl, render: (row) => signed(row.netPnl) },
    { id: "closedTrades", label: "Closed trades", numeric: true, sortValue: (row) => row.closedTrades, render: (row) => formatCount(row.closedTrades) },
    { id: "winRate", label: "Win rate", numeric: true, sortValue: (row) => row.winRate, render: (row) => formatShare(row.winRate) },
    { id: "averageReturn", label: "Average return per trade", numeric: true, sortValue: (row) => row.averageReturn, render: (row) => formatTradeReturn(row.averageReturn) },
    { id: "fills", label: "Fills", numeric: true, sortValue: (row) => row.fills, render: (row) => formatCount(row.fills) },
    { id: "commissions", label: "Commissions", numeric: true, sortValue: (row) => row.commissions, render: (row) => formatAmount(row.commissions) },
    { id: "error", label: "Error", render: (row) => <RunError>{row.error}</RunError> },
    {
      id: "actions", label: "", srLabel: "Actions", align: "right",
      render: (row) => (
        <Button type="button" size="sm" variant="outline" aria-label={`Apply ${formatParameterSet(row.parameters)} to the definition`}
          onClick={() => onApply(row.parameters)}>
          Apply
        </Button>
      )
    }
  ], [names, objective, onApply]);

  const gridColumns = useMemo<DenseDataTableColumn<SweepGridRow>[]>(() => (grid ? [
    { id: "row", label: `${grid.rowParameter} \\ ${grid.columnParameter}`, rowHeader: true, numeric: true, render: (row) => formatParameterValue(row.value) },
    ...grid.columnValues.map((value, index): DenseDataTableColumn<SweepGridRow> => ({
      id: `column:${value}`, label: formatParameterValue(value), numeric: true,
      render: (row) => <GridCell cell={row.cells[index] ?? null} objective={objective} />
    }))
  ] : []), [grid, objective]);

  return (
    <div className="min-w-0 space-y-4" data-testid="strategy-builder-sweep-results">
      <StudyNotices subject="sweep" error={result.error} validation={result.validation} completed={Array.isArray(result.runs)} stale={stale}
        warnings={result.warnings} />
      {Array.isArray(result.runs) ? (
        <>
          <p className="text-sm leading-5 text-foreground" data-testid="strategy-builder-sweep-best">
            {best
              ? <>Best of {pluralizeCount(rows.length, "combination")}: <strong>{formatParameterSet(best.parameters)}</strong>, with {objectiveLabel(objective)} of {formatObjective(objective, best.objective)}.</>
              : <>None of the {pluralizeCount(rows.length, "combination")} produced a figure to rank by.</>}
            {failed > 0 ? <> {pluralizeCount(failed, "run")} failed; each says why in its row.</> : null}
          </p>
          <DenseDataTable ariaLabel="Sweep combinations" columns={columns} rows={rows} getRowId={(row) => row.id}
            getRowClassName={(row) => (row.best ? "bg-success/10" : undefined)}
            defaultSort={{ columnId: "objective", direction: "desc" }}
            emptyText="The sweep returned no combinations." />
          <p className="text-xs leading-5 text-muted-foreground">
            The best combination is the best on this window only: it was chosen with the benefit of hindsight. Use the walk-forward study to
            see how chosen parameters hold up on data they were not chosen on. Apply writes a row's values into the definition being edited.
          </p>
          <SelectionEvidence result={result} />
          {grid ? (
            <section aria-label="Objective by two parameters" className="min-w-0 space-y-2">
              <h4 className="text-sm font-semibold text-foreground">{objectiveLabel(objective)} by {grid.rowParameter} and {grid.columnParameter}</h4>
              <p className="text-xs leading-5 text-muted-foreground">
                Rows are {grid.rowParameter}, columns are {grid.columnParameter}. Darker cells have a higher objective; a result that holds
                across neighbouring cells is more believable than a single dark one.
              </p>
              <DenseDataTable ariaLabel={`${objectiveLabel(objective)} by ${grid.rowParameter} and ${grid.columnParameter}`}
                columns={gridColumns} rows={grid.rows} getRowId={(row) => row.id} maxVisibleRows={null} emptyText="No combinations to lay out." />
            </section>
          ) : null}
        </>
      ) : null}
    </div>
  );
}

// --- Walk-forward ---

export function WalkForwardResults({ result, stale }: { result: StrategyBuilderWalkForwardResponse; stale: boolean }) {
  const rows = useMemo(() => buildWalkForwardRows(result), [result]);
  const objective = result.objective;
  const dropOff = describeDropOff(objective, result.meanTrainObjective, result.meanTestObjective);

  const columns = useMemo<DenseDataTableColumn<WalkForwardRow>[]>(() => [
    { id: "position", label: "Window", rowHeader: true, sortValue: (row) => row.position, render: (row) => formatCount(row.position) },
    {
      id: "train", label: "Training period", sortValue: (row) => row.trainFrom,
      render: (row) => <span className="whitespace-nowrap"><LocalDateText value={row.trainFrom} /> to <LocalDateText value={row.trainTo} /></span>
    },
    {
      id: "test", label: "Test period", sortValue: (row) => row.testFrom,
      render: (row) => <span className="whitespace-nowrap"><LocalDateText value={row.testFrom} /> to <LocalDateText value={row.testTo} /></span>
    },
    {
      id: "parameters", label: "Selected parameters",
      render: (row) => (row.parameters === null ? NOT_AVAILABLE : formatParameterSet(row.parameters) || "Definition as it is")
    },
    { id: "trainObjective", label: "Training objective", numeric: true, sortValue: (row) => row.trainObjective, render: (row) => formatObjective(objective, row.trainObjective) },
    { id: "testObjective", label: "Test objective", numeric: true, sortValue: (row) => row.testObjective, render: (row) => formatObjective(objective, row.testObjective) },
    { id: "testRuleContribution", label: "Test rule contribution", numeric: true, sortValue: (row) => row.testRuleContribution, render: (row) => signed(row.testRuleContribution) },
    { id: "testTrades", label: "Test closed trades", numeric: true, sortValue: (row) => row.testTrades, render: (row) => formatCount(row.testTrades) },
    {
      id: "error", label: "Error",
      render: (row) => (
        <>
          <RunError>{row.error}</RunError>
          {row.trainRunsFailed > 0 ? (
            <span className="block whitespace-normal text-warning">{pluralizeCount(row.trainRunsFailed, "training run")} failed.</span>
          ) : null}
        </>
      )
    }
  ], [objective]);

  return (
    <div className="min-w-0 space-y-4" data-testid="strategy-builder-walk-forward-results">
      <StudyNotices subject="walk-forward study" error={result.error} validation={result.validation} completed={Array.isArray(result.windows)}
        stale={stale} warnings={result.warnings} />
      {Array.isArray(result.windows) ? (
        <>
          <section aria-label="Out-of-sample totals" className="min-w-0 space-y-2">
            <h4 className="text-sm font-semibold text-foreground">Out of sample: the test periods together</h4>
            <div className="grid gap-3 [grid-template-columns:repeat(auto-fit,minmax(11rem,1fr))]">
              <MetricTile label="Net P&L" value={signed(result.outOfSampleNetPnl ?? null)} tone={toneOf(result.outOfSampleNetPnl)}
                ariaLabel={`Out-of-sample net P&L: ${signed(result.outOfSampleNetPnl ?? null)}`} />
              <MetricTile label="Rule contribution" value={signed(result.outOfSampleRuleContribution ?? null)} tone={toneOf(result.outOfSampleRuleContribution)}
                ariaLabel={`Out-of-sample rule contribution: ${signed(result.outOfSampleRuleContribution ?? null)}`} />
              <MetricTile label="Closed trades" value={formatCount(result.outOfSampleClosedTrades)}
                ariaLabel={`Out-of-sample closed trades: ${formatCount(result.outOfSampleClosedTrades)}`} />
              <MetricTile label="Win rate" value={formatShare(result.outOfSampleWinRate)}
                ariaLabel={`Out-of-sample win rate: ${formatShare(result.outOfSampleWinRate)}`} />
            </div>
          </section>
          <section aria-label="Training against out of sample" className="min-w-0 space-y-2">
            <h4 className="text-sm font-semibold text-foreground">Training against out of sample, by {objectiveLabel(objective)}</h4>
            <div className="grid gap-3 sm:grid-cols-2">
              <MetricTile label="Mean training objective" value={formatObjective(objective, result.meanTrainObjective)}
                ariaLabel={`Mean training objective: ${formatObjective(objective, result.meanTrainObjective)}`} />
              <MetricTile label="Mean test objective" value={formatObjective(objective, result.meanTestObjective)}
                tone={toneOf(result.meanTestObjective)}
                ariaLabel={`Mean test objective: ${formatObjective(objective, result.meanTestObjective)}`} />
            </div>
            {dropOff ? <p className="text-sm leading-5 text-foreground" data-testid="strategy-builder-walk-forward-drop-off">{dropOff}</p> : null}
            <p className="text-xs leading-5 text-muted-foreground">
              Each window chooses the combination that scored best in its training period, then runs that combination on the test period
              that follows. The training figure has the benefit of hindsight; the test figure does not. A large fall from one to the other
              means the chosen parameters fitted the past more than they describe the strategy.
            </p>
          </section>
          <DenseDataTable ariaLabel="Walk-forward windows" columns={columns} rows={rows} getRowId={(row) => row.id}
            emptyText="The study returned no windows." />
        </>
      ) : null}
    </div>
  );
}

// --- Cost sensitivity ---

export function CostSensitivityResults({ result, stale }: { result: StrategyBuilderCostSensitivityResponse; stale: boolean }) {
  const rows = useMemo(() => buildCostRows(result), [result]);
  const chart = useMemo(() => buildCostChart(rows), [rows]);
  const completed = Array.isArray(result.runs);
  const breakeven = result.breakevenSlippageBasisPoints ?? null;
  const warnings = result.warnings ?? [];
  // Without a breakeven the service's first warning says why; it is stated in the callout instead of the list.
  const reason = completed && breakeven === null ? warnings[0] ?? null : null;

  const columns = useMemo<DenseDataTableColumn<CostRow>[]>(() => [
    { id: "slippage", label: "Slippage", rowHeader: true, numeric: true, sortValue: (row) => row.slippageBasisPoints, render: (row) => formatBasisPoints(row.slippageBasisPoints) },
    { id: "ruleContribution", label: "Rule contribution", numeric: true, sortValue: (row) => row.ruleContribution, render: (row) => signed(row.ruleContribution) },
    { id: "netPnl", label: "Net P&L", numeric: true, sortValue: (row) => row.netPnl, render: (row) => signed(row.netPnl) },
    { id: "winRate", label: "Win rate", numeric: true, sortValue: (row) => row.winRate, render: (row) => formatShare(row.winRate) },
    { id: "averageReturn", label: "Average trade return", numeric: true, sortValue: (row) => row.averageReturn, render: (row) => formatTradeReturn(row.averageReturn) },
    { id: "error", label: "Error", render: (row) => <RunError>{row.error}</RunError> }
  ], []);

  return (
    <div className="min-w-0 space-y-4" data-testid="strategy-builder-cost-results">
      <StudyNotices subject="cost sensitivity study" error={result.error} validation={result.validation} completed={completed} stale={stale}
        warnings={reason ? warnings.slice(1) : warnings} />
      {completed ? (
        <>
          <div data-testid="strategy-builder-cost-breakeven">
            {breakeven !== null ? (
              <Callout tone="info" title={`Breakeven slippage: ${formatBasisPoints(breakeven)}`}>
                {chart?.seriesLabel === "Net P&L"
                  ? "Above this level the run stops making money."
                  : "Above this level the trade rules stop adding anything over the baseline."}
                {" "}It is interpolated between the tested levels on either side.
              </Callout>
            ) : (
              <Callout tone="warning" title="No breakeven slippage among the tested levels">
                {reason ?? "No tested level crosses zero."}
              </Callout>
            )}
          </div>
          {chart ? (
            <ChartCard title={`${chart.seriesLabel} by slippage`} subtitle="One point per tested level, evenly spaced; the levels themselves are not to scale" height={220}>
              <EquityCurve
                ariaLabel={`${chart.seriesLabel} by slippage level`}
                ariaDescription={chart.description}
                accessibleData={chart.accessibleData}
                series={[{ label: chart.seriesLabel, color: "var(--chart-equity, #2E7655)", points: chart.points, area: false }]}
                labels={chart.labels}
                valueFmt={formatAmount}
                showLegend={false}
                fill={false}
              />
            </ChartCard>
          ) : (
            <p className="text-sm text-muted-foreground">There are too few completed levels to draw a line.</p>
          )}
          <DenseDataTable ariaLabel="Results by slippage level" columns={columns} rows={rows} getRowId={(row) => row.id}
            emptyText="The study returned no levels." />
        </>
      ) : null}
    </div>
  );
}
