// What each research study returned: the sweep's combinations and two-parameter heatmap, the
// walk-forward's out-of-sample totals and windows, and the cost ladder with its breakeven. Every
// response's error, validation findings and warnings are shown the way the single backtest shows them.
import { useMemo, useState, type ReactNode } from "react";
import { ChartCard, EquityCurve } from "@/components/charts";
import { MetricTile } from "@/components/data/metric-tile";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { LocalDateText } from "@/components/ui/local-date-text";
import { formatCount, formatCountOfTotal, formatDecimal, pluralizeCount } from "@/lib/format";
import type {
  StrategyBuilderCostSensitivityResponse,
  StrategyBuilderSweepResponse,
  StrategyBuilderValidation,
  StrategyBuilderWalkForwardDiagnostics,
  StrategyBuilderWalkForwardEvidence,
  StrategyBuilderWalkForwardResponse
} from "@/types";
import { WindowUseNotice } from "./strategy-builder-window-use";
import { matchesStudy, SelectionReview, type CandidateEditor } from "./strategy-builder-selection";
import { DatasetScope } from "@/screens/strategy-builder-source-impact";
import { SweepHeatmap, WalkForwardBars } from "@/screens/strategy-builder-charts";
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
  describeOverfitting,
  describeSelection,
  describeStability,
  formatBasisPoints,
  formatObjective,
  formatParameterSet,
  formatParameterValue,
  objectiveLabel,
  sweepParameterNames,
  windowStatus,
  reviewAmount,
  type CostRow,
  type NeighbourRow,
  type SweepRow,
  type WalkForwardRow
} from "@/screens/strategy-builder-studies.view-model";

const signed = (value: number | null) => formatDecimal(value, 2, { signed: true });
const toneOf = (value: number | null | undefined) => (typeof value !== "number" || value === 0 ? "neutral" : value > 0 ? "success" : "danger");

/** The parts every study response shares: why it did not run, what the service found, and what to weigh. */
export function StudyNotices({ subject, error, validation, completed, stale, warnings, staleTitle = STUDY_STALE_TITLE, staleDetail = STUDY_STALE_DETAIL }: {
  /** Names the study in headings, e.g. "sweep". */
  subject: string;
  error: string | null | undefined;
  validation: StrategyBuilderValidation;
  /** The study produced runs; findings are listed only when it did not. */
  completed: boolean;
  stale: boolean;
  warnings: readonly string[] | null | undefined;
  /** What changed, when the study depends on more than the definition. */
  staleTitle?: string;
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
      {stale ? <Callout tone="warning" title={staleTitle}>{staleDetail}</Callout> : null}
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

/** How far the search itself could explain the best run, and how the runs next to it scored. */
function SelectionEvidence({ result }: { result: StrategyBuilderSweepResponse }) {
  const selection = useMemo(() => describeSelection(result.selection), [result.selection]);
  const overfitting = useMemo(() => describeOverfitting(result.overfitting), [result.overfitting]);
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

  if (!selection && !overfitting && neighbours.length === 0) return null;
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
      {overfitting ? (
        <div className="space-y-3" data-testid="strategy-builder-sweep-overfitting">
          <Callout tone={overfitting.tone === "success" ? "success" : overfitting.tone === "warning" ? "warning" : "info"}
            title={overfitting.tone === "warning" ? "The choice did not hold up on the other half" : "Choosing on one half, checking on the other"}>
            {overfitting.headline}
          </Callout>
          <div className="grid gap-3 sm:grid-cols-2 xl:grid-cols-3">
            {overfitting.tiles.map((tile) => (
              <MetricTile key={tile.id} label={tile.label} value={tile.value} tone={tile.tone} ariaLabel={`${tile.label}: ${tile.value}`} />
            ))}
          </div>
          {overfitting.method.length > 0 ? (
            <details className="text-xs leading-5 text-muted-foreground">
              <summary className="cursor-pointer font-medium text-foreground">How the split-half check is worked out</summary>
              <ul className="mt-1 list-disc space-y-0.5 pl-5">
                {overfitting.method.map((line, index) => <li key={`${index}-${line}`}>{line}</li>)}
              </ul>
            </details>
          ) : null}
        </div>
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
          <WindowUseNotice use={result.windowUse} />
          <SelectionEvidence result={result} />
          {grid ? <SweepHeatmap grid={grid} objective={objective} /> : null}
        </>
      ) : null}
    </div>
  );
}

// --- Walk-forward ---

export function WalkForwardResults({ result, stale, editor }: { result: StrategyBuilderWalkForwardResponse; stale: boolean; editor?: CandidateEditor }) {
  return (
    <div className="min-w-0 space-y-4" data-testid="strategy-builder-walk-forward-results">
      <StudyNotices subject="walk-forward study" error={result.error} validation={result.validation} completed={Array.isArray(result.windows)}
        stale={stale} warnings={result.warnings} staleTitle="Walk-forward inputs have changed"
        staleDetail="Run the study again for the current definition, backtest settings, grid and training plan." />
      {Array.isArray(result.windows) && <WalkForwardAnalysis result={result}
        editor={!stale && editor && matchesStudy(result, editor) ? editor : undefined} />}
    </div>
  );
}

const chartPageSize = 12;
function WindowCoverage({ study }: { study: StrategyBuilderWalkForwardDiagnostics }) {
  const strongest = study.windows.find((window) => window.index === study.strongestIndex);
  return (
    <section className="min-w-0 space-y-1 text-sm leading-6" aria-label="Test window coverage">
      <h4 className="font-semibold">{objectiveLabel(study.basis)} · {formatCountOfTotal(study.measuredWindows, study.windows.length, "window")} measured · {formatCount(study.positiveWindows)} positive</h4>
      {!study.complete ? (
        <p className="text-warning">Incomplete coverage. Totals below include only available observations for each measure. See the window table for gaps.</p>
      ) : (
        <p className="tabular-nums">
          Total {reviewAmount(study.total)}.{" "}
          {strongest && study.withoutStrongest != null ? (
            <>Without the strongest test period (<LocalDateText value={strongest.testFrom} /> to <LocalDateText value={strongest.testTo} />) the total is {reviewAmount(study.withoutStrongest)}.
              {study.dependsOnStrongest && <strong className="text-warning"> The gain depends on that period.</strong>}</>
          ) : "At least two measured windows are needed to omit one."}
        </p>
      )}
      <p className="text-xs leading-5 text-muted-foreground">
        Measured windows can still lack data for individual instruments or days. Missing results are excluded, never counted as zero.
        {" "}Amounts use simulated account units. Each window starts fresh. The totals add results without compounding.
        {" "}Omitting one period keeps the other selections fixed and does not test statistical significance.
      </p>
      <DatasetScope identity={study.datasetIdentity} />
    </section>
  );
}

/** Saved and current studies share the server's review basis, including any missing comparisons. */
export function WalkForwardAnalysis({ result, editor }: { result: StrategyBuilderWalkForwardResponse | StrategyBuilderWalkForwardEvidence; editor?: CandidateEditor }) {
  const diagnostics = result.diagnostics;
  const retained = typeof result.windows === "number";
  const embargoDays = "embargoDays" in result ? result.embargoDays ?? 0 : 0;
  const closedTrades = diagnostics && result.outOfSampleNetPnl == null ? null : result.outOfSampleClosedTrades;
  const rows = useMemo(() => buildWalkForwardRows({
    windows: Array.isArray(result.windows) ? result.windows : null,
    diagnostics
  }), [result.windows, diagnostics]);
  const paired = useMemo(() => rows.filter(row => row.trainObjective != null && row.testObjective != null), [rows]);
  const [page, setPage] = useState(0);
  const lastPage = Math.max(0, Math.ceil(paired.length / chartPageSize) - 1);
  const current = Math.min(page, lastPage);
  const start = current * chartPageSize;
  const objective = result.objective === "RuleContribution" && diagnostics?.basis === "NetPnl" ? "NetPnl" : result.objective;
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
    ...(diagnostics ? [{ id: "omit", label: "Total without this window", numeric: true, sortValue: row => row.observation?.withoutWindow, render: row => reviewAmount(row.observation?.withoutWindow) } satisfies DenseDataTableColumn<WalkForwardRow>] : []),
    { id: "trainObjective", label: "Training objective", numeric: true, sortValue: (row) => row.trainObjective, render: (row) => formatObjective(objective, row.trainObjective) },
    { id: "testObjective", label: "Test objective", numeric: true, sortValue: (row) => row.testObjective, render: (row) => formatObjective(objective, row.testObjective) },
    { id: "testRuleContribution", label: "Test rule contribution", numeric: true, sortValue: (row) => row.testRuleContribution, render: (row) => reviewAmount(row.testRuleContribution) },
    ...(!retained ? [{
      id: "testTrades", label: "Test closed trades", numeric: true,
      sortValue: (row) => row.testTrades, render: (row) => formatCount(row.testTrades)
    } satisfies DenseDataTableColumn<WalkForwardRow>] : []),
    {
      id: "error", label: "Coverage",
      render: (row) => (
        <>
          {row.observation && <span className="block">{windowStatus[row.observation.status]}</span>}
          <RunError>{row.error}</RunError>
          {row.trainRunsFailed > 0 && <span className="block whitespace-normal text-warning">{pluralizeCount(row.trainRunsFailed, "training run")} failed.</span>}
        </>
      )
    }
  ], [objective, retained, diagnostics]);

  const coverageColumns = useMemo<DenseDataTableColumn<WalkForwardRow>[]>(() => [
    { id: "days", label: "Test trading days", numeric: true, render: row => formatCount(row.observation?.tradingDays) },
    { id: "netPnl", label: "Test net P&L", numeric: true, sortValue: row => row.observation?.netPnl, render: row => reviewAmount(row.observation?.netPnl) }
  ], []);

  if (retained && !diagnostics) {
    return <div className="text-sm">
      <p>Recorded net P&amp;L {reviewAmount(result.outOfSampleNetPnl)} · Rule contribution {reviewAmount(result.outOfSampleRuleContribution)}</p>
      <p className="text-muted-foreground">This record lacks per-window evidence. Record a new walk-forward study to inspect coverage and dependence on individual periods.</p>
    </div>;
  }
  return (
    <div className="min-w-0 space-y-4">
      {diagnostics ? <WindowCoverage study={diagnostics} /> : <p className="text-sm text-warning">Review coverage and score pairing are unavailable for this study.</p>}
      <section aria-label="Out-of-sample totals" className="min-w-0 space-y-2">
        <h4 className="text-sm font-semibold text-foreground">Out of sample · observed test periods</h4>
        <div className="grid gap-3 [grid-template-columns:repeat(auto-fit,minmax(11rem,1fr))]">
          <MetricTile label="Net P&L" value={reviewAmount(result.outOfSampleNetPnl)} tone={toneOf(result.outOfSampleNetPnl)}
            ariaLabel={`Out-of-sample net P&L: ${reviewAmount(result.outOfSampleNetPnl)}`} />
          <MetricTile label="Rule contribution" value={reviewAmount(result.outOfSampleRuleContribution)} tone={toneOf(result.outOfSampleRuleContribution)}
            ariaLabel={`Out-of-sample rule contribution: ${reviewAmount(result.outOfSampleRuleContribution)}`} />
          <MetricTile label="Closed trades" value={formatCount(closedTrades)}
            ariaLabel={`Out-of-sample closed trades: ${formatCount(closedTrades)}`} />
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
          {diagnostics && <>Both means use only windows with training and test scores ({formatCountOfTotal(diagnostics.pairedObjectives, diagnostics.windows.length, "window")}). </>}
          Training selects the parameters with hindsight. Different period lengths or market conditions can also affect the scores.
        </p>
        {lastPage > 0 && (
          <div className="flex flex-wrap items-center gap-2">
            <Button type="button" variant="outline" size="sm" disabled={current === 0} onClick={() => setPage(current - 1)}>Previous score pairs</Button>
            <span role="status" className="text-sm">Pairs {formatCount(start + 1)}–{formatCount(Math.min(start + chartPageSize, paired.length))} of {formatCount(paired.length)}</span>
            <Button type="button" variant="outline" size="sm" disabled={current === lastPage} onClick={() => setPage(current + 1)}>Next score pairs</Button>
          </div>
        )}
        {paired.length ? <WalkForwardBars rows={paired.slice(start, start + chartPageSize)} objective={objective} />
          : <p className="text-sm text-muted-foreground">No window has both scores.</p>}
      </section>
      {diagnostics && <SelectionReview study={diagnostics} editor={retained ? undefined : editor} embargoDays={embargoDays} />}
      <DenseDataTable ariaLabel="Walk-forward windows" columns={diagnostics ? [...columns, ...coverageColumns] : columns}
        rows={rows} getRowId={(row) => row.id} maxVisibleRows={25} emptyText="The study returned no windows." />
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
