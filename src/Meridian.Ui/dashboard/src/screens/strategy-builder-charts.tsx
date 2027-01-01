// Charts for the Strategy Builder's results: drawdown under the equity curve, the signal chart
// with thresholds and trade markers over each instrument's close, trade distributions, what
// happened to entry signals, per-instrument coverage, and the studies' heatmap and
// train-against-test bars. Every figure drawn here is shaped in `strategy-builder-charts.view-model.ts`.
import { useId, useMemo, useState } from "react";
import {
  CategoryBars,
  ChartCard,
  ChartSyncProvider,
  CoverageStrip,
  coverageStripHeight,
  DivergingBars,
  divergingBarsHeight,
  EquityCurve,
  Histogram,
  TimeSeriesChart,
  useChartCrosshairSync,
  ValueHeatmap
} from "@/components/charts";
import { ChartDataTable } from "@/components/charts/chart-a11y";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Select } from "@/components/ui/select";
import { formatCount, formatDecimal, formatNumber, formatPercent, formatRatioAsPercent, pluralizeCount } from "@/lib/format";
import type {
  StrategyBuilderBacktestResponse,
  StrategyBuilderEquityPoint,
  StrategyBuilderObjective,
  StrategyBuilderRuleSignals,
  StrategyBuilderTrade,
  StrategyBuilderTradeStatistics,
  StrategyDefinition
} from "@/types";
import { formatAmount, formatSeriesValue } from "@/screens/strategy-builder-screen.view-model";
import { formatObjective, objectiveLabel, type SweepGrid, type WalkForwardRow } from "@/screens/strategy-builder-studies.view-model";
import {
  availableSignalSeries,
  buildBlockedSignals,
  buildClosePanes,
  buildCoverageStrip,
  buildCumulativePnl,
  buildDrawdownChart,
  buildExitReasonBars,
  buildHoldingDaysHistogram,
  buildReturnHistogram,
  buildSignalChart,
  buildSweepHeatmap,
  buildWalkForwardBars,
  defaultSignalSeries,
  defaultSignalThresholds,
  formatDrawdown,
  objectiveIsSigned,
  type ClosePaneModel,
  type SignalChartModel,
  type SignalThresholdChoice
} from "@/screens/strategy-builder-charts.view-model";

const LEGEND = "flex flex-wrap items-center gap-x-4 gap-y-1 px-2 pb-1.5 text-xs text-muted-foreground";

function LineSwatch({ color, dashed = false }: { color: string; dashed?: boolean }) {
  return <span aria-hidden="true" className="inline-block w-3.5" style={{ borderTop: `2px ${dashed ? "dashed" : "solid"} ${color}` }} />;
}

function MarkerSwatch({ color, shape }: { color: string; shape: "up" | "down" }) {
  return (
    <svg aria-hidden="true" width="12" height="12" viewBox="0 0 12 12">
      {shape === "up"
        ? <polygon points="6,1 1,10.5 11,10.5" fill={color} />
        : <polygon points="6,11 1.5,2 10.5,2" fill="none" stroke={color} strokeWidth="1.6" strokeLinejoin="round" />}
    </svg>
  );
}

// Reserve space for equity amounts with grouped digits and cents in both aligned panes.
export const BACKTEST_AXIS_WIDTH = 112;
const percentTick = (value: number) => formatPercent(Math.abs(value) < 0.05 ? 0 : value, { maximumFractionDigits: 1 });

// --- Drawdown ---

/** Strategy and baseline drawdown from peak, on the equity curve's day axis. */
export function BacktestDrawdownChart({ equity }: { equity: readonly StrategyBuilderEquityPoint[] | null | undefined }) {
  const model = useMemo(() => buildDrawdownChart(equity), [equity]);
  if (!model) return null;
  return (
    <ChartCard
      title="Drawdown from peak"
      subtitle={model.baselineDeepest
        ? `How far equity sat below its highest value so far. Deepest ${formatDrawdown(model.deepest.value)} on ${model.deepest.date}; baseline ${formatDrawdown(model.baselineDeepest.value)} on ${model.baselineDeepest.date}`
        : `How far equity sat below its highest value so far. Deepest ${formatDrawdown(model.deepest.value)} on ${model.deepest.date}`}
      height={model.baselineDeepest ? 216 : 190}
    >
      <div className="flex h-full flex-col" data-testid="strategy-builder-drawdown-chart">
        {model.lines.length > 1 ? (
          <div className={LEGEND}>
            {model.lines.map((line) => (
              <span key={line.label} className="inline-flex items-center gap-1.5"><LineSwatch color={line.color} dashed={line.dashed} />{line.label}</span>
            ))}
          </div>
        ) : null}
        <div className="min-h-0 flex-1">
          <TimeSeriesChart ariaLabel="Drawdown from peak equity" ariaDescription={model.description} accessibleData={model.accessibleData}
            labels={model.labels} series={model.lines} leftGutter={BACKTEST_AXIS_WIDTH} valueFmt={percentTick} valueTicks={4} />
        </div>
      </div>
    </ChartCard>
  );
}

// --- Signal chart ---

interface SignalChoice {
  owner: unknown;
  selected: string[];
  thresholds: SignalThresholdChoice[];
}

function SignalPanes({ model, panes, selected, daily }: {
  model: SignalChartModel;
  panes: ClosePaneModel[];
  selected: readonly string[];
  daily: NonNullable<StrategyBuilderBacktestResponse["daily"]>;
}) {
  const { crosshairIndex, onCrosshairChange } = useChartCrosshairSync(model.timestamps);
  const events = crosshairIndex === null ? [] : model.eventsByIndex.get(crosshairIndex) ?? [];
  return (
    <div data-testid="strategy-builder-signal-panes">
      <div className={LEGEND}>
        {model.lines.map((line) => (
          <span key={line.label} className="inline-flex items-center gap-1.5"><LineSwatch color={line.color} /><code className="font-mono">{line.label}</code></span>
        ))}
        {model.ruleLegend.map((entry) => (
          <span key={entry.rule} className="inline-flex items-center gap-1.5">
            <MarkerSwatch color={entry.color} shape="up" /><MarkerSwatch color={entry.color} shape="down" />
            <span><code className="font-mono">{entry.rule}</code> entry and exit</span>
          </span>
        ))}
        {model.thresholds.length > 0 ? (
          <span className="inline-flex items-center gap-1.5"><LineSwatch color="var(--chart-crosshair, #C56343)" dashed />Threshold</span>
        ) : null}
      </div>
      <div style={{ height: 280 }}>
        <TimeSeriesChart ariaLabel="Signal chart with trade entries and exits" ariaDescription={model.description} accessibleData={model.accessibleData}
          labels={model.labels} series={model.lines} thresholds={model.thresholds} markers={model.markers} valueFmt={formatSeriesValue}
          crosshairIndex={crosshairIndex} onCrosshairChange={onCrosshairChange} showTimeAxis={panes.length === 0} rightGutter={model.rightGutter} />
      </div>
      {panes.map((pane, position) => {
        const last = position === panes.length - 1;
        return (
          <div key={pane.id}>
            <p className="px-2 pt-2 text-xs text-muted-foreground">
              <code className="font-mono text-foreground">{pane.label}</code> close
              {pane.missingDays > 0 ? `, with gaps on the ${pluralizeCount(pane.missingDays, "day")} it printed no bar` : ""}
            </p>
            <div style={{ height: last ? 136 : 116 }}>
              <TimeSeriesChart ariaLabel={`${pane.label} close`} ariaDescription={pane.description} accessibleData={pane.accessibleData} labels={model.labels} series={[pane.line]}
                valueFmt={(value) => formatDecimal(value, 2)} valueTicks={3}
                crosshairIndex={crosshairIndex} onCrosshairChange={onCrosshairChange} showTimeAxis={last} rightGutter={model.rightGutter} />
            </div>
          </div>
        );
      })}
      <p className="min-h-10 px-2 pt-2 text-xs leading-5 text-muted-foreground" data-testid="strategy-builder-signal-readout">
        {crosshairIndex === null ? "Point at the chart, or focus it and use the arrow keys, to read one day. Hover a marker for its trade." : (
          <>
            <span className="font-semibold text-foreground">{model.labels[crosshairIndex]}</span>
            {selected.map((name) => <span key={name}> · {name} {formatSeriesValue(daily.series[name]?.[crosshairIndex])}</span>)}
            {panes.map((pane) => <span key={pane.id}> · {pane.id} close {formatDecimal(daily.closes[pane.id]?.[crosshairIndex], 2, { fallback: "no bar" })}</span>)}
            {events.length > 0 ? <span className="text-foreground"> · {events.join("; ")}</span> : null}
          </>
        )}
      </p>
    </div>
  );
}

/**
 * Chosen series over time with threshold lines at parameter values and a marker on every trade
 * entry and exit, over each instrument's close on the same day axis.
 */
export function SignalChartCard({ result, definition }: {
  result: StrategyBuilderBacktestResponse;
  /** The definition the run was sent with; null leaves out defaults and threshold lines. */
  definition: StrategyDefinition | null;
}) {
  const id = useId();
  const daily = result.daily ?? null;
  const available = useMemo(() => availableSignalSeries(daily, result.seriesNames), [daily, result.seriesNames]);
  const defaults = useMemo(() => {
    const first = defaultSignalSeries(definition, available);
    return { selected: first ? [first] : [], thresholds: defaultSignalThresholds(definition, first) };
  }, [definition, available]);
  // Choices belong to one run: a new result starts again from the defaults.
  const [choice, setChoice] = useState<SignalChoice | null>(null);
  const current = choice && choice.owner === daily ? choice : { owner: daily, ...defaults };
  const [pending, setPending] = useState("");
  const { selected, thresholds } = current;
  const parameters = useMemo(() => definition?.parameters ?? {}, [definition]);
  const addable = Object.keys(parameters).filter((name) => !current.thresholds.some((threshold) => threshold.parameter === name));
  const chosen = addable.includes(pending) ? pending : "";

  const model = useMemo(
    () => buildSignalChart({ daily, selected, thresholds, parameters, trades: result.trades, rules: definition?.rules.map((rule) => rule.name) }),
    [daily, selected, thresholds, parameters, definition, result.trades]
  );
  const panes = useMemo(() => buildClosePanes(daily, definition?.instruments ?? []), [daily, definition]);

  if (!daily || !model) {
    return (
      <section aria-label="Signals and trades" className="min-w-0 space-y-1" data-testid="strategy-builder-signal-chart">
        <h4 className="text-sm font-semibold text-foreground">Signals and trades</h4>
        <p className="text-sm text-muted-foreground">
          This result carries no day-by-day series, so the signal chart cannot be drawn. Run the backtest again to get them.
        </p>
      </section>
    );
  }

  const update = (patch: Partial<Omit<SignalChoice, "owner">>) => setChoice({ ...current, ...patch, owner: daily });
  const toggle = (name: string, on: boolean) =>
    update({ selected: available.filter((entry) => (entry === name ? on : current.selected.includes(entry))) });

  return (
    <section aria-label="Signals and trades" className="min-w-0 space-y-2" data-testid="strategy-builder-signal-chart">
      <h4 className="text-sm font-semibold text-foreground">Signals and trades</h4>
      <div className="grid gap-3 lg:grid-cols-2">
        <fieldset className="min-w-0 rounded-[var(--radius-card)] border border-border/70 p-3">
          <legend className="px-1 text-xs font-semibold text-muted-foreground">Series to draw</legend>
          {available.length === 0 ? <p className="text-sm text-muted-foreground">The definition has no series.</p> : (
            <div className="flex flex-wrap gap-x-4 gap-y-2">
              {available.map((name) => (
                <Checkbox key={name} checked={current.selected.includes(name)} label={<code className="font-mono">{name}</code>}
                  aria-label={`Draw ${name}`} onCheckedChange={(checked) => toggle(name, checked)} />
              ))}
            </div>
          )}
          <p className="mt-2 text-xs leading-5 text-muted-foreground">Series share one value axis; markers sit on the first one drawn.</p>
        </fieldset>
        <fieldset className="min-w-0 rounded-[var(--radius-card)] border border-border/70 p-3">
          <legend className="px-1 text-xs font-semibold text-muted-foreground">Threshold lines</legend>
          <div className="flex flex-wrap items-end gap-2">
            <div className="min-w-48">
              <label htmlFor={`${id}-threshold`} className="mb-1 block text-xs font-medium text-muted-foreground">Parameter</label>
              <Select id={`${id}-threshold`} value={chosen} placeholder="Choose a parameter" disabled={addable.length === 0}
                onChange={(event) => setPending(event.target.value)}>
                {addable.map((name) => <option key={name} value={name}>{name} = {formatSeriesValue(parameters[name])}</option>)}
              </Select>
            </div>
            <Button type="button" variant="outline" size="sm" disabled={!chosen}
              onClick={() => { update({ thresholds: [...current.thresholds, { parameter: chosen, mirrored: false }] }); setPending(""); }}>
              Add threshold line
            </Button>
          </div>
          {current.thresholds.length === 0 ? (
            <p className="mt-2 text-xs leading-5 text-muted-foreground">No threshold lines. Pick a parameter to draw a line at its value.</p>
          ) : (
            <ul className="mt-2 space-y-1.5">
              {current.thresholds.map((threshold) => (
                <li key={threshold.parameter} className="flex flex-wrap items-center gap-x-4 gap-y-1 text-sm">
                  <code className="font-mono text-foreground">{threshold.parameter} = {formatSeriesValue(parameters[threshold.parameter])}</code>
                  <Checkbox checked={threshold.mirrored} label="Also at the negative value" aria-label={`Also draw ${threshold.parameter} at its negative value`}
                    onCheckedChange={(checked) => update({
                      thresholds: current.thresholds.map((entry) => (entry.parameter === threshold.parameter ? { ...entry, mirrored: checked } : entry))
                    })} />
                  <Button type="button" variant="ghost" size="sm" aria-label={`Remove the ${threshold.parameter} threshold line`}
                    onClick={() => update({ thresholds: current.thresholds.filter((entry) => entry.parameter !== threshold.parameter) })}>
                    Remove
                  </Button>
                </li>
              ))}
            </ul>
          )}
        </fieldset>
      </div>
      <ChartCard title="Signals and trades"
        subtitle="Filled triangles mark the day a rule decided to enter, hollow ones the day an exit condition fired; instrument closes share the day axis"
        height={null}>
        <ChartSyncProvider>
          <SignalPanes model={model} panes={panes} selected={current.selected} daily={daily} />
        </ChartSyncProvider>
      </ChartCard>
    </section>
  );
}

// --- Trade distribution ---

/** Closed trades by return and by days held, their running P&L, and P&L by exit reason. */
export function TradeDistribution({ trades, statistics }: {
  trades: readonly StrategyBuilderTrade[] | null | undefined;
  statistics: StrategyBuilderTradeStatistics | null | undefined;
}) {
  const returns = useMemo(() => buildReturnHistogram(trades), [trades]);
  const holding = useMemo(() => buildHoldingDaysHistogram(trades), [trades]);
  const cumulative = useMemo(() => buildCumulativePnl(trades), [trades]);
  const reasons = useMemo(() => buildExitReasonBars(statistics), [statistics]);
  if (!Array.isArray(trades)) return null;
  const empty = !returns && !holding && !cumulative && !reasons;
  return (
    <section aria-label="Trade distribution" className="min-w-0 space-y-2" data-testid="strategy-builder-trade-distribution">
      <h4 className="text-sm font-semibold text-foreground">Trade distribution</h4>
      {empty ? (
        <p className="text-sm text-muted-foreground">No trades closed in this period, so there is nothing to distribute.</p>
      ) : (
        <div className="grid gap-3 lg:grid-cols-2">
          {returns ? (
            <div className="min-w-0">
              <ChartCard title="Closed trades by return" subtitle={`Return on notional; the dashed line is the mean of ${pluralizeCount(returns.count, "trade")}`} height={230}>
                <Histogram ariaLabel="Closed trades by return" ariaDescription={returns.description} accessibleData={returns.accessibleData}
                  bins={returns.bins} mean={returns.mean} xTicks={returns.xTicks}
                  valueFmt={(value) => formatRatioAsPercent(value, { maximumFractionDigits: 2 })}
                  countFmt={(count) => formatCount(count)} />
              </ChartCard>
            </div>
          ) : null}
          {holding ? (
            <div className="min-w-0">
              <ChartCard title="Closed trades by days held"
                subtitle={`Trading days held, ${formatDecimal(holding.mean, 1)} on average; each bar starts at its day count`}
                height={230}>
                <Histogram ariaLabel="Closed trades by trading days held" ariaDescription={holding.description} accessibleData={holding.accessibleData}
                  bins={holding.bins} xTicks={holding.xTicks} signed={false} showMean={false}
                  valueFmt={(value) => formatCount(value)} countFmt={(count) => formatCount(count)} />
              </ChartCard>
            </div>
          ) : null}
          <div className="min-w-0">
            {cumulative ? (
              <ChartCard title="Cumulative closed-trade P&L" subtitle="Running total of relative P&L, one point per trade in close order; not to time scale" height={230}>
                <EquityCurve ariaLabel="Cumulative closed-trade P&L by close date" ariaDescription={cumulative.description} accessibleData={cumulative.accessibleData}
                  series={[{ label: "Cumulative relative P&L", color: "var(--chart-primary, #29323A)", points: cumulative.points, area: false }]}
                  labels={cumulative.labels} valueFmt={formatAmount} showLegend={false} fill={false} valueTicks={4} />
              </ChartCard>
            ) : (
              <p className="text-sm text-muted-foreground">Fewer than two trades closed, so there is no running total to draw.</p>
            )}
          </div>
          {reasons ? (
            <div className="min-w-0">
              <ChartCard title="Relative P&L by exit reason" subtitle="Gains to the right of the line, losses to the left"
                height={Math.max(96, divergingBarsHeight(reasons.rows.length) + 16)}>
                <DivergingBars ariaLabel="Relative P&L by exit reason" ariaDescription={reasons.description} accessibleData={reasons.accessibleData}
                  rows={reasons.rows} />
              </ChartCard>
            </div>
          ) : null}
        </div>
      )}
    </section>
  );
}

// --- Blocked signals ---

/** Per rule, entry signals that traded against those each reason turned away. */
export function BlockedSignals({ breakdown }: { breakdown: readonly StrategyBuilderRuleSignals[] | null | undefined }) {
  const rules = useMemo(() => buildBlockedSignals(breakdown), [breakdown]);
  if (!rules) return null;
  return (
    <section aria-label="Entry signals" className="min-w-0 space-y-2" data-testid="strategy-builder-blocked-signals">
      <h4 className="text-sm font-semibold text-foreground">What happened to entry signals</h4>
      <p className="text-xs leading-5 text-muted-foreground">
        Each day a rule&apos;s entry condition held, it either opened a trade or was turned away by one of the rule&apos;s filters or by a limit
        such as the number of open trades. Shares are of all the rule&apos;s signals.
      </p>
      {rules.length === 0 ? <p className="text-sm text-muted-foreground">The definition has no trade rules.</p> : (
        <div className="grid gap-3 lg:grid-cols-2">
          {rules.map((rule) => (
            <div key={rule.id} className="min-w-0 rounded-[var(--radius-card)] border border-border/70 p-3" role="group" aria-label={`Entry signals of ${rule.rule}`}>
              <h5 className="text-sm font-semibold text-foreground"><code className="font-mono">{rule.rule}</code></h5>
              {rule.total === 0 ? (
                <p className="mt-1 text-sm text-muted-foreground">This rule raised no entry signals in the period.</p>
              ) : (
                <>
                  <p className="mt-0.5 text-xs leading-5 text-muted-foreground">
                    {pluralizeCount(rule.total, "entry signal")}: {formatCount(rule.entered)} traded, {formatCount(rule.blocked)} blocked.
                  </p>
                  <div className="relative mt-1" style={{ aspectRatio: `720 / ${rule.bars.length * 36 + 16}`, maxWidth: 720 }}>
                    <CategoryBars rows={rule.bars} label={`Entry signals of ${rule.rule}: traded against blocked, by reason`} />
                    <ChartDataTable data={rule.accessibleData} label={`Entry signals of ${rule.rule}`} />
                  </div>
                  {rule.topBlocker ? <p className="mt-1 text-sm leading-5 text-foreground" data-testid="strategy-builder-top-blocker">{rule.topBlocker}</p> : null}
                </>
              )}
            </div>
          ))}
        </div>
      )}
    </section>
  );
}

// --- Data coverage ---

/** Days with a bar against days without, per instrument, over the run. */
export function DataCoverageStrip({ daily, instruments }: {
  daily: StrategyBuilderBacktestResponse["daily"];
  instruments: ReadonlyArray<{ alias: string; symbol: string }>;
}) {
  const model = useMemo(() => buildCoverageStrip(daily, instruments), [daily, instruments]);
  if (!model) return null;
  const byMonth = model.granularity === "month";
  return (
    <div data-testid="strategy-builder-coverage-strip">
      <ChartCard title="Days with a bar"
        subtitle={byMonth
          ? "One cell per month for each instrument, shaded by how many of its trading days printed a bar; hover a cell for its count"
          : "One cell per trading day for each instrument"}
        height={coverageStripHeight(model.rows.length, model.ticks.length > 0) + 44}>
        <CoverageStrip ariaLabel="Days with a bar by instrument over the run" ariaDescription={model.description} accessibleData={model.accessibleData}
          rows={model.rows} ticks={model.ticks}
          legend={byMonth
            ? { full: "A bar every day", most: "A bar on 90% of days or more", some: "A bar on under 90% of days", none: "No bars" }
            : { full: "Bar", none: "No bar" }} />
      </ChartCard>
    </div>
  );
}

// --- Studies ---

/** The sweep's objective by two parameters, shaded with a legend. */
export function SweepHeatmap({ grid, objective }: { grid: SweepGrid; objective: StrategyBuilderObjective | string }) {
  const model = useMemo(() => buildSweepHeatmap(grid, objective), [grid, objective]);
  const label = objectiveLabel(objective);
  return (
    <section aria-label="Objective by two parameters" className="min-w-0 space-y-2" data-testid="strategy-builder-sweep-heatmap">
      <h4 className="text-sm font-semibold text-foreground">{label} by {grid.rowParameter} and {grid.columnParameter}</h4>
      <p className="text-xs leading-5 text-muted-foreground">
        Rows are {grid.rowParameter}, columns are {grid.columnParameter}.{" "}
        {objectiveIsSigned(objective)
          ? "Cells above zero are shaded green and cells below zero red, more strongly the further from zero."
          : "Cells are shaded more strongly the higher the objective, from the lowest in the grid."}
        {" "}A result that holds across neighbouring cells is more believable than a single strong one.
      </p>
      <ValueHeatmap ariaLabel={`${label} by ${grid.rowParameter} and ${grid.columnParameter}`} rowTitle={grid.rowParameter} columnTitle={grid.columnParameter}
        rowLabels={model.rowLabels} columnLabels={model.columnLabels} cells={model.cells} scale={model.scale}
        valueFmt={(value) => formatObjective(objective, value)} emptyText="No run" />
    </section>
  );
}

/** Training against test objective for each walk-forward window. */
export function WalkForwardBars({ rows, objective }: { rows: readonly WalkForwardRow[]; objective: StrategyBuilderObjective | string }) {
  const model = useMemo(() => buildWalkForwardBars(rows, objective), [rows, objective]);
  if (!model) return <p className="text-sm text-muted-foreground">No window produced an objective to compare.</p>;
  return (
    <div data-testid="strategy-builder-walk-forward-bars">
      <ChartCard title={`${objectiveLabel(objective)} by window: training against test`}
        subtitle={`Each window is labelled by the first day of its test period; ${formatNumber(model.rows.length, { maximumFractionDigits: 0 })} drawn`}
        height={divergingBarsHeight(model.rows.length, 2) + 44}>
        <DivergingBars ariaLabel={`${objectiveLabel(objective)} by walk-forward window, training against test`} ariaDescription={model.description}
          accessibleData={model.accessibleData} rows={model.rows} series={model.series} />
      </ChartCard>
    </div>
  );
}
