// Two studies that look past a single run's headline: when its result was earned, and how the
// definition would have behaved held alongside saved definitions on their own capital. Like every
// study here they rerun the research backtest and record nothing.
import { useId, useMemo } from "react";
import { Plus, Trash2 } from "lucide-react";
import { ChartCard, EquityCurve } from "@/components/charts";
import { MetricTile } from "@/components/data/metric-tile";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { LocalDateText } from "@/components/ui/local-date-text";
import { Select } from "@/components/ui/select";
import { formatCount, formatDecimal } from "@/lib/format";
import type { StrategyBuilderCombinationResponse, StrategyBuilderPeriodResponse } from "@/types";
import {
  buildCombinationChart,
  buildCorrelationRows,
  buildPeriodRows,
  buildSleeveRows,
  describeDiversification,
  describePeriodConcentration,
  formatCorrelation,
  formatRatio,
  isPeriodLength,
  MAX_SLEEVES,
  PERIOD_OPTIONS,
  periodMeasureLabel,
  type CorrelationRow,
  type PeriodRow,
  type SleeveRow
} from "@/screens/strategy-builder-portfolio-studies.view-model";
import { COMBINATION_STALE_DETAIL, PERIOD_STALE_DETAIL } from "@/screens/strategy-builder-screen.copy";
import { formatAmount, formatShare, NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";
import type { StrategyBuilderStudiesState } from "@/screens/strategy-builder-studies.state";
import { LabeledInput, RequestError, StudyForm, StudyRunRow } from "@/screens/strategy-builder-study-form";
import { StudyNotices } from "@/screens/strategy-builder-study-results";

const signed = (value: number | null | undefined) => formatDecimal(value, 2, { signed: true });
const toneOf = (value: number | null | undefined) => (typeof value !== "number" || value === 0 ? "neutral" : value > 0 ? "success" : "danger");

// Sleeve lines after the combined one; the palette repeats past six sleeves, and the legend and
// the table alternative name every line.
const SLEEVE_COLORS = [
  "var(--chart-secondary, #606870)",
  "var(--chart-crosshair, #C56343)",
  "var(--chart-primary, #29323A)",
  "var(--chart-drawdown, #B54B42)",
  "var(--chart-axis, #606870)",
  "var(--chart-border, #AAA49A)"
];

// --- By period ---

export function PeriodStudy({ studies }: { studies: StrategyBuilderStudiesState }) {
  const id = useId();
  const running = studies.running === "periods";
  const blocker = studies.sharedBlocker;
  return (
    <div className="space-y-4">
      <p className="text-sm leading-6 text-muted-foreground">
        Runs the backtest once and splits its result by calendar period, to show whether it was earned steadily or in one stretch.
      </p>
      <StudyForm label="Period study settings" blocker={blocker} onRun={studies.runPeriods}>
        <div className="min-w-0 max-w-sm">
          <label htmlFor={`${id}-period`} className="mb-1 block text-xs font-medium text-muted-foreground">Split the result by</label>
          <Select id={`${id}-period`} value={studies.periodLength}
            onChange={(event) => { if (isPeriodLength(event.target.value)) studies.setPeriodLength(event.target.value); }}>
            {PERIOD_OPTIONS.map((option) => <option key={option.value} value={option.value}>{option.label}</option>)}
          </Select>
        </div>
        <StudyRunRow label="Run period study" busyLabel="Running period study" running={running} blocker={blocker} plan={null} />
      </StudyForm>
      <RequestError title="The period study could not be run" error={studies.periods.error} />
      {studies.periods.result ? <PeriodResults result={studies.periods.result} stale={studies.periods.stale} /> : null}
    </div>
  );
}

export function PeriodResults({ result, stale }: { result: StrategyBuilderPeriodResponse; stale: boolean }) {
  const rows = useMemo(() => buildPeriodRows(result), [result]);
  const headline = useMemo(() => describePeriodConcentration(result), [result]);
  const measure = periodMeasureLabel(result);
  const completed = Array.isArray(result.periods);
  const hasBaseline = rows.some((row) => row.baselineNetPnl !== null);

  const columns = useMemo<DenseDataTableColumn<PeriodRow>[]>(() => [
    {
      id: "period", label: "Period", rowHeader: true, sortValue: (row) => row.from,
      render: (row) => (
        <span className="whitespace-nowrap">
          {row.label}
          {row.best ? <Badge variant="success" className="ml-2">Best</Badge> : null}
          {row.worst ? <Badge variant="danger" className="ml-2">Worst</Badge> : null}
          {row.isPartial ? <Badge variant="outline" className="ml-2">Part</Badge> : null}
        </span>
      )
    },
    {
      id: "days", label: "Days in the run", sortValue: (row) => row.from,
      render: (row) => <span className="whitespace-nowrap"><LocalDateText value={row.from} /> to <LocalDateText value={row.to} /></span>
    },
    ...(hasBaseline
      ? [{ id: "measure", label: "Rule contribution", numeric: true, sortValue: (row: PeriodRow) => row.measure, render: (row: PeriodRow) => signed(row.measure) }]
      : []),
    { id: "netPnl", label: "Net P&L", numeric: true, sortValue: (row) => row.netPnl, render: (row) => signed(row.netPnl) },
    ...(hasBaseline
      ? [{ id: "baseline", label: "Baseline net P&L", numeric: true, sortValue: (row: PeriodRow) => row.baselineNetPnl, render: (row: PeriodRow) => signed(row.baselineNetPnl) }]
      : []),
    { id: "return", label: "Return", numeric: true, sortValue: (row) => row.periodReturn, render: (row) => formatShare(row.periodReturn) },
    { id: "drawdown", label: "Largest fall", numeric: true, sortValue: (row) => row.maxDrawdownPercent, render: (row) => formatShare(row.maxDrawdownPercent) },
    { id: "trades", label: "Closed trades", numeric: true, sortValue: (row) => row.closedTrades, render: (row) => formatCount(row.closedTrades) },
    { id: "wins", label: "Wins", numeric: true, sortValue: (row) => row.wins, render: (row) => formatCount(row.wins) },
    { id: "tradePnl", label: "Closed-trade P&L", numeric: true, sortValue: (row) => row.closedTradePnl, render: (row) => signed(row.closedTradePnl) }
  ], [hasBaseline]);

  return (
    <div className="min-w-0 space-y-4 [contain:inline-size]" data-testid="strategy-builder-period-results">
      <StudyNotices subject="period study" error={result.error} validation={result.validation} completed={completed} stale={stale}
        warnings={result.warnings} staleDetail={PERIOD_STALE_DETAIL} />
      {completed ? (
        <>
          {headline ? (
            <div data-testid="strategy-builder-period-headline">
              <Callout tone={headline.tone} title={headline.title}>{headline.text}</Callout>
            </div>
          ) : null}
          {result.concentration ? (
            <div className="grid gap-3 [grid-template-columns:repeat(auto-fit,minmax(11rem,1fr))]">
              <MetricTile label={`${measure}, whole run`} value={signed(result.concentration.total)} tone={toneOf(result.concentration.total)}
                ariaLabel={`${measure}, whole run: ${signed(result.concentration.total)}`} />
              <MetricTile label="Without the best period" value={signed(result.concentration.totalWithoutBest)}
                tone={toneOf(result.concentration.totalWithoutBest)}
                ariaLabel={`${measure} without the best period: ${signed(result.concentration.totalWithoutBest)}`} />
              <MetricTile label="Periods that gained" value={`${formatCount(result.concentration.positivePeriods)} of ${formatCount(rows.length)}`}
                ariaLabel={`Periods that gained: ${result.concentration.positivePeriods} of ${rows.length}`} />
              <MetricTile label="Best period's share of gains" value={formatShare(result.concentration.bestShareOfGains)}
                ariaLabel={`Best period's share of gains: ${formatShare(result.concentration.bestShareOfGains)}`} />
            </div>
          ) : null}
          <DenseDataTable ariaLabel="Result by period" columns={columns} rows={rows} getRowId={(row) => row.id}
            maxVisibleRows={null} emptyText="The study returned no periods." />
        </>
      ) : null}
    </div>
  );
}

// --- Combine ---

export function CombinationStudy({ studies }: { studies: StrategyBuilderStudiesState }) {
  const id = useId();
  const running = studies.running === "combination";
  const plan = studies.combinationPlan;
  const blocker = studies.sharedBlocker ?? plan.blocker;
  const saved = studies.savedDefinitions ?? [];
  const full = studies.sleeveDrafts.length + 1 >= MAX_SLEEVES;
  return (
    <div className="space-y-4">
      <p className="text-sm leading-6 text-muted-foreground">
        Runs this definition and saved definitions side by side, each on its own capital, over the window and costs entered above, then
        adds them up day by day. It shows how they moved together and what each brought to the whole. Nothing is netted or rebalanced
        between them, and no orders are proposed.
      </p>
      <StudyForm label="Combination settings" blocker={blocker} onRun={studies.runCombination}>
        <fieldset className="min-w-0 space-y-3 rounded-[var(--radius-card)] border border-border/70 p-3">
          <legend className="px-1 text-sm font-semibold text-foreground">Sleeves</legend>
          <div className="grid grid-cols-1 gap-2 sm:grid-cols-[minmax(0,2fr)_minmax(0,1fr)]" data-testid="combination-sleeve-own">
            <div className="min-w-0">
              <p className="mb-1 text-xs font-medium text-muted-foreground">Definition</p>
              <p className="py-1.5 text-sm text-foreground">{plan.sleeves[0]?.label ?? "This definition"} <span className="text-muted-foreground">(in the editor)</span></p>
            </div>
            <LabeledInput id={`${id}-own-capital`} label="Capital for the definition in the editor" value={studies.ownCapital}
              error={plan.ownCapitalError} onChange={studies.setOwnCapital} />
          </div>
          {studies.sleeveDrafts.map((draft, index) => {
            const error = plan.errors[draft.key] ?? null;
            const position = index + 2;
            return (
              <div key={draft.key} className="grid grid-cols-1 items-start gap-2 sm:grid-cols-[minmax(0,2fr)_minmax(0,1fr)_auto]"
                data-testid={`combination-sleeve-${position}`}>
                <div className="min-w-0">
                  <label htmlFor={`${id}-definition-${draft.key}`} className="mb-1 block text-xs font-medium text-muted-foreground">
                    Saved definition for sleeve {position}
                  </label>
                  <Select id={`${id}-definition-${draft.key}`} value={draft.definitionId}
                    aria-describedby={error ? `${id}-error-${draft.key}` : undefined}
                    onChange={(event) => studies.updateSleeve(draft.key, { definitionId: event.target.value })}>
                    <option value="">Choose a saved definition</option>
                    {saved.map((item) => (
                      <option key={item.definitionId} value={item.definitionId}>
                        {item.name || item.definitionId}{item.symbols.length > 0 ? ` (${item.symbols.join(", ")})` : ""}
                      </option>
                    ))}
                  </Select>
                  {error ? <p id={`${id}-error-${draft.key}`} role="alert" className="mt-1 text-xs leading-5 text-danger">{error}</p> : null}
                </div>
                <LabeledInput id={`${id}-capital-${draft.key}`} label={`Capital for sleeve ${position}`} value={draft.capital}
                  onChange={(capital) => studies.updateSleeve(draft.key, { capital })} />
                <Button type="button" variant="ghost" className="sm:mt-5" aria-label={`Remove sleeve ${position}`}
                  onClick={() => studies.removeSleeve(draft.key)}>
                  <Trash2 className="h-4 w-4" aria-hidden="true" />
                </Button>
              </div>
            );
          })}
          <div className="flex flex-wrap items-center gap-3">
            <Button type="button" variant="outline" disabled={full || saved.length === 0}
              disabledReason={saved.length === 0 ? "Save a definition first." : full ? `A combination takes at most ${MAX_SLEEVES} sleeves.` : null}
              onClick={studies.addSleeve}>
              <Plus className="h-4 w-4" aria-hidden="true" />
              <span className="ml-1.5">Add a saved definition</span>
            </Button>
            {saved.length === 0 ? (
              <span className="text-xs text-muted-foreground">
                No saved definitions yet. Save the strategies you want to hold together, then combine them here.
              </span>
            ) : null}
          </div>
        </fieldset>
        <StudyRunRow label="Run combination" busyLabel="Running combination" running={running} blocker={blocker} plan={plan.text} />
      </StudyForm>
      <RequestError title="The combination could not be run" error={studies.combination.error} />
      {studies.combination.result ? <CombinationResults result={studies.combination.result} stale={studies.combination.stale} /> : null}
    </div>
  );
}

export function CombinationResults({ result, stale }: { result: StrategyBuilderCombinationResponse; stale: boolean }) {
  const sleeves = useMemo(() => buildSleeveRows(result), [result]);
  const correlations = useMemo(() => buildCorrelationRows(result), [result]);
  const chart = useMemo(() => buildCombinationChart(result), [result]);
  const headline = useMemo(() => describeDiversification(result), [result]);
  const combined = result.combined ?? null;
  const shared = result.sharedInstruments ?? [];

  const sleeveColumns = useMemo<DenseDataTableColumn<SleeveRow>[]>(() => [
    { id: "label", label: "Sleeve", rowHeader: true, sortValue: (row) => row.label, render: (row) => row.label },
    { id: "capital", label: "Capital", numeric: true, sortValue: (row) => row.capital, render: (row) => formatAmount(row.capital) },
    { id: "capitalShare", label: "Share of capital", numeric: true, sortValue: (row) => row.capitalShare, render: (row) => formatShare(row.capitalShare) },
    { id: "riskShare", label: "Share of risk", numeric: true, sortValue: (row) => row.riskShare, render: (row) => formatShare(row.riskShare) },
    { id: "netPnl", label: "Net P&L", numeric: true, sortValue: (row) => row.netPnl, render: (row) => signed(row.netPnl) },
    { id: "pnlShare", label: "Share of net P&L", numeric: true, sortValue: (row) => row.pnlShare, render: (row) => formatShare(row.pnlShare) },
    { id: "volatility", label: "Volatility (yearly)", numeric: true, sortValue: (row) => row.annualizedVolatility, render: (row) => formatShare(row.annualizedVolatility) },
    { id: "sharpe", label: "Sharpe (weekday)", numeric: true, sortValue: (row) => row.annualizedSharpe, render: (row) => formatRatio(row.annualizedSharpe) },
    { id: "drawdown", label: "Largest fall", numeric: true, sortValue: (row) => row.maxDrawdownAmount, render: (row) => formatAmount(row.maxDrawdownAmount) },
    { id: "symbols", label: "Instruments", render: (row) => row.symbols || NOT_AVAILABLE },
    { id: "error", label: "Error", render: (row) => (row.error ? <span className="whitespace-normal text-danger">{row.error}</span> : null) }
  ], []);

  const correlationColumns = useMemo<DenseDataTableColumn<CorrelationRow>[]>(() => [
    { id: "pair", label: "Pair", rowHeader: true, render: (row) => `${row.first} and ${row.second}` },
    { id: "correlation", label: "Correlation of weekday returns", numeric: true, sortValue: (row) => row.correlation, render: (row) => formatCorrelation(row.correlation) },
    { id: "observations", label: "Returns measured", numeric: true, sortValue: (row) => row.observations, render: (row) => formatCount(row.observations) }
  ], []);

  return (
    <div className="min-w-0 space-y-4 [contain:inline-size]" data-testid="strategy-builder-combination-results">
      <StudyNotices subject="combination" error={result.error} validation={result.validation} completed={combined !== null} stale={stale}
        warnings={result.warnings} staleDetail={COMBINATION_STALE_DETAIL} />
      {combined ? (
        <>
          {headline ? (
            <div data-testid="strategy-builder-combination-headline">
              <Callout tone={headline.tone} title={headline.title}>{headline.text}</Callout>
            </div>
          ) : null}
          <section aria-label="The sleeves held together" className="min-w-0 space-y-2">
            <h4 className="text-sm font-semibold text-foreground">The sleeves held together</h4>
            <div className="grid gap-3 [grid-template-columns:repeat(auto-fit,minmax(11rem,1fr))]">
              <MetricTile label="Capital" value={formatAmount(combined.initialCapital)} ariaLabel={`Combined capital: ${formatAmount(combined.initialCapital)}`} />
              <MetricTile label="Net P&L" value={signed(combined.netPnl)} tone={toneOf(combined.netPnl)} ariaLabel={`Combined net P&L: ${signed(combined.netPnl)}`} />
              <MetricTile label="Return" value={formatShare(combined.totalReturn)} tone={toneOf(combined.totalReturn)}
                ariaLabel={`Combined return: ${formatShare(combined.totalReturn)}`} />
              <MetricTile label="Largest fall" value={`${formatAmount(combined.maxDrawdownAmount)} (${formatShare(combined.maxDrawdownPercent)})`}
                ariaLabel={`Combined largest fall: ${formatAmount(combined.maxDrawdownAmount)}, ${formatShare(combined.maxDrawdownPercent)} of the high`} />
              <MetricTile label="Volatility (yearly)" value={formatShare(combined.annualizedVolatility)}
                ariaLabel={`Combined yearly volatility: ${formatShare(combined.annualizedVolatility)}`} />
              <MetricTile label="Sharpe (weekday)" value={formatRatio(combined.returnStatistics?.annualizedSharpe)}
                ariaLabel={`Combined weekday Sharpe ratio: ${formatRatio(combined.returnStatistics?.annualizedSharpe)}`} />
              <MetricTile label="Diversification ratio" value={formatRatio(combined.diversificationRatio)}
                ariaLabel={`Diversification ratio: ${formatRatio(combined.diversificationRatio)}`} />
            </div>
          </section>
          {chart ? (
            <ChartCard title="Combined value and each sleeve" subtitle="Each sleeve on its own capital; the combined line is their sum" height={260}>
              <EquityCurve
                ariaLabel="Combined value and each sleeve by day"
                ariaDescription={chart.description}
                accessibleData={chart.accessibleData}
                series={chart.series.map((line, index) => ({
                  label: line.label,
                  color: index === 0 ? "var(--chart-equity, #2E7655)" : SLEEVE_COLORS[(index - 1) % SLEEVE_COLORS.length]!,
                  points: line.points,
                  dashed: index > 0,
                  area: false
                }))}
                labels={chart.labels}
                valueFmt={formatAmount}
                fill={false}
              />
            </ChartCard>
          ) : null}
        </>
      ) : null}
      {sleeves.length > 0 ? (
        <DenseDataTable ariaLabel="Sleeves" columns={sleeveColumns} rows={sleeves} getRowId={(row) => row.id}
          maxVisibleRows={null} emptyText="The study returned no sleeves." />
      ) : null}
      {combined ? (
        <>
          <DenseDataTable ariaLabel="How the sleeves moved together" columns={correlationColumns} rows={correlations} getRowId={(row) => row.id}
            maxVisibleRows={null} emptyText="There are no pairs to compare." />
          {shared.length > 0 ? (
            <section aria-label="Instruments more than one sleeve trades" className="min-w-0 space-y-1" data-testid="strategy-builder-combination-shared">
              <h4 className="text-sm font-semibold text-foreground">Instruments more than one sleeve names</h4>
              <ul className="list-disc space-y-0.5 pl-5 text-sm leading-5 text-foreground">
                {shared.map((item) => (
                  <li key={item.symbol}>
                    <span className="font-mono">{item.symbol}</span>: {item.sleeves.join(", ")}.{" "}
                    {item.offsettingShares > 0
                      ? `On ${formatCount(item.offsettingDays)} ${item.offsettingDays === 1 ? "day" : "days"} one sleeve bought what another sold: ${formatCount(item.offsettingShares)} shares, about ${formatAmount(item.offsettingNotional)}.`
                      : "The sleeves never traded it against each other on the same day."}
                  </li>
                ))}
              </ul>
            </section>
          ) : null}
          {result.method && result.method.length > 0 ? (
            <details className="text-xs leading-5 text-muted-foreground">
              <summary className="cursor-pointer font-medium text-foreground">How these figures are worked out</summary>
              <ul className="mt-1 list-disc space-y-0.5 pl-5">
                {result.method.map((line, index) => <li key={`${index}-${line}`}>{line}</li>)}
              </ul>
            </details>
          ) : null}
        </>
      ) : null}
    </div>
  );
}
