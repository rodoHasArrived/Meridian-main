// Pure data shaping for the Strategy Builder's charts: drawdown from the equity curve, the signal
// chart's lines, thresholds and trade markers, trade distributions, what happened to entry
// signals, per-instrument coverage, and the studies' heatmap and train-against-test bars. Nothing
// here touches React or the DOM; `strategy-builder-charts.tsx` draws what these return.
import type { ChartAccessibleData } from "@/components/charts/chart-a11y";
import type { CategoryBar } from "@/components/charts/CategoryBars";
import type { CoverageStripRow, CoverageStripTick } from "@/components/charts/CoverageStrip";
import type { DivergingBarRow, DivergingBarSeries } from "@/components/charts/DivergingBars";
import type { HistogramBin } from "@/components/charts/Histogram";
import type { TimeSeriesLine, TimeSeriesMarker, TimeSeriesPoint, TimeSeriesThreshold } from "@/components/charts/TimeSeriesChart";
import type { ValueHeatmapCell, ValueHeatmapScale } from "@/components/charts/ValueHeatmap";
import { formatTimeTickLabel } from "@/components/charts/axis-ticks";
import { formatCount, formatDecimal, formatNumber, formatRatioAsPercent, pluralizeCount } from "@/lib/format";
import type {
  StrategyBuilderDailySeries,
  StrategyBuilderEquityPoint,
  StrategyBuilderObjective,
  StrategyBuilderRuleSignals,
  StrategyBuilderTrade,
  StrategyBuilderTradeStatistics,
  StrategyDefinition
} from "@/types";
import { BASELINE_LABEL, formatSeriesValue, formatShare, formatTradeReturn, NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";
import {
  formatObjective,
  formatParameterValue,
  objectiveLabel,
  type SweepGrid,
  type WalkForwardRow
} from "@/screens/strategy-builder-studies.view-model";

const MAX_ACCESSIBLE_ROWS = 60;
/** Drawing buckets for a long series: two points (low and high) are kept per bucket. */
export const MAX_DRAWN_BUCKETS = 1500;

const SERIES_COLORS = [
  "var(--chart-series-1, #29323A)",
  "var(--chart-equity, #2E7655)",
  "var(--chart-series-2, #5D7286)",
  "var(--chart-drawdown, #B54B42)",
  "var(--chart-compare-1, #7890A4)"
] as const;
const RULE_COLORS = [
  "var(--chart-warning, #986717)",
  "var(--purple, #2F648A)",
  "var(--chart-equity, #2E7655)",
  "var(--chart-drawdown, #B54B42)",
  "var(--chart-series-2, #5D7286)"
] as const;
const STRATEGY_COLOR = "var(--chart-drawdown, #B54B42)";
const BASELINE_COLOR = "var(--chart-axis, #606870)";
const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"] as const;

function isFiniteNumber(value: number | null | undefined): value is number {
  return typeof value === "number" && Number.isFinite(value);
}

/** Evenly spaced rows for a screen-reader table of a long series, always keeping the last. */
function sampleRows<T>(rows: readonly T[], limit = MAX_ACCESSIBLE_ROWS): { rows: T[]; step: number } {
  const step = Math.max(1, Math.ceil(rows.length / limit));
  return { rows: rows.filter((_, index) => index % step === 0 || index === rows.length - 1), step };
}

// --- Downsampling ---

/**
 * A series as drawable points. A run longer than twice `maxBuckets` is thinned to the lowest and
 * highest value of each bucket, so peaks and troughs survive; a bucket holding a missing value
 * keeps one null so the gap still breaks the line. Each point keeps its own day index, so
 * anything positioned by day (trade markers, the crosshair) stays exact.
 */
export function downsampleSeries(values: ReadonlyArray<number | null | undefined>, maxBuckets = MAX_DRAWN_BUCKETS): TimeSeriesPoint[] {
  const read = (index: number): number | null => {
    const value = values[index];
    return isFiniteNumber(value) ? value : null;
  };
  if (values.length <= maxBuckets * 2) return values.map((_, index) => ({ index, value: read(index) }));
  const size = Math.ceil(values.length / maxBuckets);
  const points: TimeSeriesPoint[] = [];
  for (let start = 0; start < values.length; start += size) {
    const end = Math.min(values.length, start + size);
    let low = -1;
    let high = -1;
    let gap = -1;
    for (let index = start; index < end; index += 1) {
      const value = read(index);
      if (value === null) {
        if (gap < 0) gap = index;
        continue;
      }
      if (low < 0 || value < (read(low) as number)) low = index;
      if (high < 0 || value > (read(high) as number)) high = index;
    }
    for (const index of [...new Set([low, high, gap])].filter((entry) => entry >= 0).sort((left, right) => left - right)) {
      points.push({ index, value: read(index) });
    }
  }
  return points;
}

// --- Drawdown ---

/** Each value's decline from the highest value so far, as a fraction (0 at a peak, -0.2 when 20% below it). */
export function drawdownFromPeak(values: readonly number[]): number[] {
  let peak = -Infinity;
  return values.map((value) => {
    if (value > peak) peak = value;
    return peak > 0 ? value / peak - 1 : 0;
  });
}

export interface DrawdownChartModel {
  labels: string[];
  lines: TimeSeriesLine[];
  /** Deepest strategy drawdown, a fraction at or below zero. */
  deepest: { value: number; date: string };
  baselineDeepest: { value: number; date: string } | null;
  description: string;
  accessibleData: ChartAccessibleData;
}

function deepestOf(drawdown: readonly number[], dates: readonly string[]): { value: number; date: string } {
  let at = 0;
  for (let index = 1; index < drawdown.length; index += 1) {
    if (drawdown[index]! < drawdown[at]!) at = index;
  }
  return { value: drawdown[at] ?? 0, date: dates[at] ?? "" };
}

export function formatDrawdown(value: number | null | undefined): string {
  return formatRatioAsPercent(value, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
}

/** Strategy and baseline drawdown from peak, in percent for the axis. Null when there are too few days. */
export function buildDrawdownChart(equity: readonly StrategyBuilderEquityPoint[] | null | undefined, maxBuckets = MAX_DRAWN_BUCKETS): DrawdownChartModel | null {
  const points = (equity ?? []).filter((point) => Number.isFinite(point.equity));
  if (points.length < 2) return null;
  const dates = points.map((point) => point.date);
  const strategy = drawdownFromPeak(points.map((point) => point.equity));
  const hasBaseline = points.every((point) => isFiniteNumber(point.baselineEquity));
  const baseline = hasBaseline ? drawdownFromPeak(points.map((point) => point.baselineEquity as number)) : null;
  const deepest = deepestOf(strategy, dates);
  const baselineDeepest = baseline ? deepestOf(baseline, dates) : null;
  const sampled = sampleRows(points.map((_, index) => index));
  const percent = (values: readonly number[]) => downsampleSeries(values.map((value) => value * 100), maxBuckets);
  return {
    labels: dates,
    lines: [
      { label: baseline ? "Strategy drawdown" : "Drawdown", color: STRATEGY_COLOR, points: percent(strategy), fillToZero: true },
      ...(baseline ? [{ label: `${BASELINE_LABEL} drawdown`, color: BASELINE_COLOR, points: percent(baseline), dashed: true }] : [])
    ],
    deepest,
    baselineDeepest,
    description:
      `Drawdown from peak equity, ${dates[0]} to ${dates[dates.length - 1]}. Deepest ${formatDrawdown(deepest.value)} on ${deepest.date}` +
      (baselineDeepest ? `; ${BASELINE_LABEL.toLowerCase()} deepest ${formatDrawdown(baselineDeepest.value)} on ${baselineDeepest.date}.` : "."),
    accessibleData: {
      caption: sampled.step > 1 ? `Drawdown from peak, every ${sampled.step} days` : "Drawdown from peak by day",
      columns: baseline ? ["Date", "Strategy drawdown", `${BASELINE_LABEL} drawdown`] : ["Date", "Drawdown"],
      rows: sampled.rows.map((index) => (baseline
        ? [dates[index]!, formatDrawdown(strategy[index]), formatDrawdown(baseline[index])]
        : [dates[index]!, formatDrawdown(strategy[index])]))
    }
  };
}

// --- Signal chart ---

/** A horizontal rule at a definition parameter's value, and at its negative when `mirrored`. */
export interface SignalThresholdChoice {
  parameter: string;
  mirrored: boolean;
}

const IDENTIFIER = /[A-Za-z_][A-Za-z0-9_]*/g;

function identifiers(expression: string | null | undefined): string[] {
  return (expression ?? "").match(IDENTIFIER) ?? [];
}

/** Series the response has a daily column for, in the order the service lists them. */
export function availableSignalSeries(daily: StrategyBuilderDailySeries | null | undefined, seriesNames: readonly string[] | null | undefined): string[] {
  if (!daily) return [];
  const present = Object.keys(daily.series ?? {});
  const ordered = (seriesNames ?? []).filter((name) => present.includes(name));
  return [...ordered, ...present.filter((name) => !ordered.includes(name))];
}

/** The first series a rule's entry condition names, else the first series; null when there is none. */
export function defaultSignalSeries(definition: Pick<StrategyDefinition, "rules"> | null | undefined, available: readonly string[]): string | null {
  for (const rule of definition?.rules ?? []) {
    const named = identifiers(rule.entry).find((name) => available.includes(name));
    if (named) return named;
  }
  return available[0] ?? null;
}

/**
 * Parameters the entry conditions compare `series` with, as thresholds to draw by default:
 * `z > entry_z` and `z < -entry_z` give `entry_z`, mirrored because one condition negates it.
 */
export function defaultSignalThresholds(
  definition: Pick<StrategyDefinition, "rules" | "parameters"> | null | undefined,
  series: string | null
): SignalThresholdChoice[] {
  if (!definition || !series) return [];
  const entries = definition.rules.map((rule) => rule.entry ?? "").filter((entry) => identifiers(entry).includes(series));
  const choices: SignalThresholdChoice[] = [];
  for (const entry of entries) {
    for (const name of identifiers(entry)) {
      if (!(name in definition.parameters) || choices.some((choice) => choice.parameter === name)) continue;
      const negated = new RegExp(`-\\s*${name}(?![A-Za-z0-9_])`);
      choices.push({ parameter: name, mirrored: entries.some((text) => negated.test(text)) });
    }
  }
  return choices;
}

export interface SignalChartModel {
  /** One per trading day. */
  labels: string[];
  /** Epoch milliseconds per day, for the shared crosshair. */
  timestamps: number[];
  lines: TimeSeriesLine[];
  thresholds: TimeSeriesThreshold[];
  /** Entries and exits on their exact day, whatever the lines were thinned to. */
  markers: TimeSeriesMarker[];
  /** Marker colour per rule that traded. */
  ruleLegend: Array<{ rule: string; color: string }>;
  /** What was marked on each day, by day index. */
  eventsByIndex: Map<number, string[]>;
  /** Room to the right of the plot for the longest threshold label, in px; 12 when there are none. */
  rightGutter: number;
  description: string;
  accessibleData: ChartAccessibleData;
}

export interface SignalChartInput {
  daily: StrategyBuilderDailySeries | null | undefined;
  /** Series to draw; the first positions the markers on the value axis. */
  selected: readonly string[];
  thresholds?: readonly SignalThresholdChoice[];
  /** The run's parameter values. */
  parameters?: Record<string, number>;
  trades?: readonly StrategyBuilderTrade[] | null;
  /** Rule names in definition order, so a rule keeps its colour between runs. */
  rules?: readonly string[];
  maxBuckets?: number;
}

/** Null when the response has no per-day series (not requested, or a service that predates it). */
export function buildSignalChart(input: SignalChartInput): SignalChartModel | null {
  const daily = input.daily;
  const dates = daily?.dates ?? [];
  if (!daily || dates.length === 0) return null;
  const maxBuckets = input.maxBuckets ?? MAX_DRAWN_BUCKETS;
  const selected = input.selected.filter((name) => Array.isArray(daily.series?.[name]));
  const columns = selected.map((name) => daily.series[name]!);
  const lines = selected.map((name, position): TimeSeriesLine => ({
    label: name,
    color: SERIES_COLORS[position % SERIES_COLORS.length]!,
    points: downsampleSeries(columns[position]!, maxBuckets)
  }));

  const thresholds: TimeSeriesThreshold[] = [];
  for (const choice of input.thresholds ?? []) {
    const value = input.parameters?.[choice.parameter];
    if (!isFiniteNumber(value)) continue;
    thresholds.push({ label: `${choice.parameter} = ${formatSeriesValue(value)}`, value });
    if (choice.mirrored && value !== 0) thresholds.push({ label: `-${choice.parameter} = ${formatSeriesValue(-value)}`, value: -value });
  }

  const indexOfDate = new Map(dates.map((date, index) => [date, index]));
  const primary = columns[0] ?? null;
  const valueAt = (index: number): number | null => {
    const value = primary?.[index];
    return isFiniteNumber(value) ? value : null;
  };
  const trades = input.trades ?? [];
  const ruleOrder = [...(input.rules ?? [])];
  for (const trade of trades) {
    if (!ruleOrder.includes(trade.rule)) ruleOrder.push(trade.rule);
  }
  const colorOf = (rule: string) => RULE_COLORS[Math.max(0, ruleOrder.indexOf(rule)) % RULE_COLORS.length]!;
  const markers: TimeSeriesMarker[] = [];
  const eventsByIndex = new Map<number, string[]>();
  const mark = (id: string, date: string | null, rule: string, shape: TimeSeriesMarker["shape"], title: string) => {
    const index = date === null ? undefined : indexOfDate.get(date);
    if (index === undefined) return;
    markers.push({ id, index, value: valueAt(index), shape, color: colorOf(rule), title });
    eventsByIndex.set(index, [...(eventsByIndex.get(index) ?? []), title]);
  };
  trades.forEach((trade, position) => {
    mark(`entry-${position}`, trade.entryDate, trade.rule, "up", `${trade.rule} entered on ${trade.entryDate}`);
    mark(`exit-${position}`, trade.exitDate, trade.rule, "down",
      `${trade.rule} exited on ${trade.exitDate}: ${trade.exitReason || "no reason recorded"}`);
  });
  const marked = new Set(trades.map((trade) => trade.rule));

  const ranges = selected.map((name, position) => {
    const values = columns[position]!.filter(isFiniteNumber);
    return values.length === 0
      ? `${name} has no values`
      : `${name} between ${formatSeriesValue(Math.min(...values))} and ${formatSeriesValue(Math.max(...values))}`;
  });
  const entries = markers.filter((marker) => marker.shape === "up").length;
  const exits = markers.length - entries;
  const first = selected[0];
  const seriesAt = (date: string | null): string => {
    const index = date === null ? undefined : indexOfDate.get(date);
    return index === undefined ? NOT_AVAILABLE : formatSeriesValue(valueAt(index));
  };
  return {
    labels: [...dates],
    timestamps: dates.map((date) => Date.parse(`${date}T00:00:00Z`)),
    lines,
    thresholds,
    markers,
    ruleLegend: ruleOrder.filter((rule) => marked.has(rule)).map((rule) => ({ rule, color: colorOf(rule) })),
    eventsByIndex,
    rightGutter: thresholds.length === 0 ? 12 : Math.min(200, 16 + Math.max(...thresholds.map((threshold) => threshold.label.length)) * 7.5),
    description:
      `${pluralizeCount(dates.length, "trading day")} from ${dates[0]} to ${dates[dates.length - 1]}. ` +
      (ranges.length > 0 ? `${ranges.join("; ")}. ` : "No series is selected. ") +
      (thresholds.length > 0 ? `Thresholds: ${thresholds.map((threshold) => threshold.label).join(", ")}. ` : "") +
      `${pluralizeCount(entries, "trade entry", { plural: "trade entries" })} and ${pluralizeCount(exits, "exit")} are marked.`,
    accessibleData: {
      caption: first ? `Trades marked on the signal chart, with ${first} on the day` : "Trades marked on the signal chart",
      columns: ["Rule", "Entered", ...(first ? [`${first} at entry`] : []), "Exited", "Exit reason", ...(first ? [`${first} at exit`] : [])],
      rows: trades.map((trade) => [
        trade.rule,
        trade.entryDate,
        ...(first ? [seriesAt(trade.entryDate)] : []),
        trade.exitDate ?? NOT_AVAILABLE,
        trade.exitReason ?? NOT_AVAILABLE,
        ...(first ? [seriesAt(trade.exitDate)] : [])
      ])
    }
  };
}

export interface ClosePaneModel {
  id: string;
  /** `Alias · SYMBOL`. */
  label: string;
  line: TimeSeriesLine;
  /** Days without a bar. */
  missingDays: number;
  accessibleData: ChartAccessibleData;
  description: string;
}

function instrumentOrder(daily: StrategyBuilderDailySeries, instruments: ReadonlyArray<{ alias: string; symbol: string }>) {
  const present = Object.keys(daily.closes ?? {});
  const declared = instruments.filter((instrument) => present.includes(instrument.alias));
  return [
    ...declared.map((instrument) => ({ alias: instrument.alias, label: `${instrument.alias} · ${instrument.symbol}` })),
    ...present.filter((alias) => !declared.some((instrument) => instrument.alias === alias)).map((alias) => ({ alias, label: alias }))
  ];
}

/** One close pane per instrument, on the same day axis as the signal chart. */
export function buildClosePanes(
  daily: StrategyBuilderDailySeries | null | undefined,
  instruments: ReadonlyArray<{ alias: string; symbol: string }> = [],
  maxBuckets = MAX_DRAWN_BUCKETS
): ClosePaneModel[] {
  if (!daily || (daily.dates ?? []).length === 0) return [];
  return instrumentOrder(daily, instruments).map(({ alias, label }, position) => {
    const closes = daily.closes[alias] ?? [];
    const printed = closes.filter(isFiniteNumber);
    const missingDays = daily.dates.length - printed.length;
    const points = downsampleSeries(closes, maxBuckets);
    return {
      id: alias,
      label,
      line: { label: `${label} close`, color: SERIES_COLORS[position === 0 ? 0 : 2]!, points },
      missingDays,
      accessibleData: {
        caption: `${label} close as drawn`,
        columns: ["Date", "Close"],
        rows: points.map((point) => [daily.dates[point.index] ?? NOT_AVAILABLE, formatDecimal(point.value, 2, { fallback: "no bar" })])
      },
      description: printed.length === 0
        ? `${label} printed no bar in the run.`
        : `${label} close from ${formatDecimal(printed[0], 2)} to ${formatDecimal(printed[printed.length - 1], 2)}, between ` +
          `${formatDecimal(Math.min(...printed), 2)} and ${formatDecimal(Math.max(...printed), 2)}; ` +
          `${pluralizeCount(missingDays, "day")} without a bar ${missingDays === 1 ? "is a gap" : "are gaps"} in the line.`
    };
  });
}

// --- Trade distribution ---

export interface HistogramModel {
  bins: HistogramBin[];
  /** Pass to the histogram so an edge label is drawn every `labelEvery` bins and the last edge never crowds its neighbour. */
  xTicks: number;
  mean: number;
  count: number;
  description: string;
  accessibleData: ChartAccessibleData;
}

/** A step of 1, 2, 2.5 or 5 times a power of ten that splits `span` into about `target` parts. */
export function niceStep(span: number, target: number): number {
  if (!(span > 0) || !(target > 0)) return 1;
  const raw = span / target;
  const magnitude = Math.pow(10, Math.floor(Math.log10(raw)));
  const normalized = raw / magnitude;
  const factor = normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 2.5 ? 2.5 : normalized <= 5 ? 5 : 10;
  return factor * magnitude;
}

const tidy = (value: number) => Number(value.toPrecision(12));

/**
 * Bins of `step` width whose edges are multiples of it, so zero is always an edge and no bar
 * mixes gains with losses. Empty bins are added at the top until the count divides evenly into
 * labelled groups.
 */
export function buildBins(values: readonly number[], step: number): { bins: HistogramBin[]; xTicks: number } {
  if (values.length === 0 || !(step > 0)) return { bins: [], xTicks: 1 };
  const start = Math.floor(tidy(Math.min(...values) / step)) * step;
  const top = Math.max(...values);
  let count = Math.max(1, Math.floor(tidy((top - start) / step)) + 1);
  const labelEvery = Math.max(1, Math.ceil(count / 7));
  while (count % labelEvery !== 0) count += 1;
  const bins: HistogramBin[] = Array.from({ length: count }, (_, index) => ({
    x0: tidy(start + index * step),
    x1: tidy(start + (index + 1) * step),
    count: 0
  }));
  for (const value of values) {
    const index = Math.min(count - 1, Math.max(0, Math.floor(tidy((value - start) / step))));
    bins[index]!.count += 1;
  }
  return { bins, xTicks: count / labelEvery };
}

function closedTrades(trades: readonly StrategyBuilderTrade[] | null | undefined): StrategyBuilderTrade[] {
  return (trades ?? []).filter((trade) => trade.status === "Closed");
}

const mean = (values: readonly number[]) => values.reduce((sum, value) => sum + value, 0) / values.length;

/** Closed trades by return (a fraction of notional). Null when no closed trade has a return. */
export function buildReturnHistogram(trades: readonly StrategyBuilderTrade[] | null | undefined): HistogramModel | null {
  const values = closedTrades(trades).map((trade) => trade.return).filter(isFiniteNumber);
  if (values.length === 0) return null;
  const { bins, xTicks } = buildBins(values, niceStep(Math.max(...values) - Math.min(...values), 20));
  const average = mean(values);
  const losses = values.filter((value) => value < 0).length;
  return {
    bins,
    xTicks,
    mean: average,
    count: values.length,
    description:
      `${pluralizeCount(values.length, "closed trade")}: returns from ${formatTradeReturn(Math.min(...values))} to ${formatTradeReturn(Math.max(...values))}, ` +
      `mean ${formatTradeReturn(average)}; ${formatCount(losses)} lost and ${formatCount(values.length - losses)} did not.`,
    accessibleData: {
      caption: "Closed trades by return",
      columns: ["Return from", "Up to", "Closed trades"],
      rows: bins.map((bin) => [formatTradeReturn(bin.x0), formatTradeReturn(bin.x1), formatCount(bin.count)])
    }
  };
}

/** Closed trades by trading days held. Null when no closed trade has a holding period. */
export function buildHoldingDaysHistogram(trades: readonly StrategyBuilderTrade[] | null | undefined): HistogramModel | null {
  const values = closedTrades(trades).map((trade) => trade.holdingDays).filter(isFiniteNumber);
  if (values.length === 0) return null;
  const low = Math.min(...values);
  const high = Math.max(...values);
  const step = Math.max(1, Math.ceil((high - low + 1) / 20));
  const { bins, xTicks } = buildBins(values, step);
  const average = mean(values);
  return {
    bins,
    xTicks,
    mean: average,
    count: values.length,
    description:
      `${pluralizeCount(values.length, "closed trade")}: held ${formatCount(low)} to ${pluralizeCount(high, "trading day")}, ` +
      `${formatDecimal(average, 1)} on average.`,
    accessibleData: {
      caption: "Closed trades by trading days held",
      columns: ["Days held", "Closed trades"],
      rows: bins.map((bin) => [
        step === 1 ? formatCount(bin.x0) : `${formatCount(bin.x0)} to ${formatCount(bin.x1 - 1)}`,
        formatCount(bin.count)
      ])
    }
  };
}

export interface CumulativePnlModel {
  /** Running total after each closed trade, in close order. */
  points: number[];
  /** The day each trade closed. */
  labels: string[];
  description: string;
  accessibleData: ChartAccessibleData;
}

/** Null when fewer than two closed trades have a result. */
export function buildCumulativePnl(trades: readonly StrategyBuilderTrade[] | null | undefined): CumulativePnlModel | null {
  const closed = closedTrades(trades)
    .filter((trade) => isFiniteNumber(trade.relativePnl))
    .map((trade) => ({ date: trade.closedDate ?? trade.exitDate ?? trade.entryDate, pnl: trade.relativePnl as number }))
    .sort((left, right) => left.date.localeCompare(right.date));
  if (closed.length < 2) return null;
  let total = 0;
  const points = closed.map((trade) => (total += trade.pnl));
  const low = Math.min(...points);
  const high = Math.max(...points);
  const sampled = sampleRows(closed.map((_, index) => index));
  return {
    points,
    labels: closed.map((trade) => trade.date),
    description:
      `Running total of ${pluralizeCount(closed.length, "closed trade")}' relative P&L, from ${closed[0]!.date} to ${closed[closed.length - 1]!.date}: ` +
      `ends at ${formatDecimal(total, 2, { signed: true })}, between ${formatDecimal(low, 2, { signed: true })} and ${formatDecimal(high, 2, { signed: true })}.`,
    accessibleData: {
      caption: sampled.step > 1 ? `Cumulative closed-trade P&L, every ${sampled.step} trades` : "Cumulative closed-trade P&L by trade",
      columns: ["Closed", "Trade P&L", "Cumulative P&L"],
      rows: sampled.rows.map((index) => [
        closed[index]!.date,
        formatDecimal(closed[index]!.pnl, 2, { signed: true }),
        formatDecimal(points[index], 2, { signed: true })
      ])
    }
  };
}

export interface SignedBarsModel {
  rows: DivergingBarRow[];
  series?: DivergingBarSeries[];
  description: string;
  accessibleData: ChartAccessibleData;
}

/** Relative P&L by exit reason, largest gain first. Null when no trade closed. */
export function buildExitReasonBars(statistics: StrategyBuilderTradeStatistics | null | undefined): SignedBarsModel | null {
  const reasons = [...(statistics?.byExitReason ?? [])].sort((left, right) => right.relativePnl - left.relativePnl);
  if (reasons.length === 0) return null;
  const name = (reason: string) => reason || "No reason recorded";
  return {
    rows: reasons.map((entry, index) => ({
      id: `${index}:${entry.reason}`,
      label: name(entry.reason),
      values: [entry.relativePnl],
      valueLabels: [formatDecimal(entry.relativePnl, 2, { signed: true })]
    })),
    description: reasons
      .map((entry) => `${name(entry.reason)}: ${formatDecimal(entry.relativePnl, 2, { signed: true })} over ${pluralizeCount(entry.trades, "trade")}`)
      .join("; ") + ".",
    accessibleData: {
      caption: "Relative P&L by exit reason",
      columns: ["Exit reason", "Closed trades", "Relative P&L"],
      rows: reasons.map((entry) => [name(entry.reason), formatCount(entry.trades), formatDecimal(entry.relativePnl, 2, { signed: true })])
    }
  };
}

// --- Blocked signals ---

export interface RuleSignalsModel {
  id: string;
  rule: string;
  /** Entered plus blocked. */
  total: number;
  entered: number;
  blocked: number;
  /** Entered first, then each blocked reason, most frequent first. */
  bars: CategoryBar[];
  /** Names the top blocker when more signals were blocked than traded; otherwise null. */
  topBlocker: string | null;
  accessibleData: ChartAccessibleData;
}

const ENTERED_LABEL = "Entered a trade";

/** Null when the response has no breakdown (a service that predates it). */
export function buildBlockedSignals(breakdown: readonly StrategyBuilderRuleSignals[] | null | undefined): RuleSignalsModel[] | null {
  if (!Array.isArray(breakdown)) return null;
  return breakdown.map((entry, position) => {
    const reasons = [...(entry.blocked ?? [])]
      .filter((blocked) => blocked.count > 0)
      .sort((left, right) => right.count - left.count || left.reason.localeCompare(right.reason));
    const blocked = reasons.reduce((sum, reason) => sum + reason.count, 0);
    const entered = Math.max(0, entry.entered);
    const total = entered + blocked;
    const share = (count: number) => (total > 0 ? formatShare(count / total) : NOT_AVAILABLE);
    const top = reasons[0];
    return {
      id: `${position}:${entry.rule}`,
      rule: entry.rule,
      total,
      entered,
      blocked,
      bars: [
        { id: "entered", label: ENTERED_LABEL, value: entered, valueLabel: `${formatCount(entered)} · ${share(entered)}`, color: "var(--chart-equity, #2E7655)" },
        ...reasons.map((reason) => ({
          id: `blocked:${reason.reason}`,
          label: reason.reason,
          value: reason.count,
          valueLabel: `${formatCount(reason.count)} · ${share(reason.count)}`,
          color: "var(--chart-warning, #986717)"
        }))
      ],
      topBlocker: top && blocked > entered
        ? `${formatCount(blocked)} of this rule's ${pluralizeCount(total, "entry signal")} were blocked and ${formatCount(entered)} traded. ` +
          `The most frequent blocker was ${top.reason}: ${pluralizeCount(top.count, "signal")}, ${share(top.count)} of all.`
        : null,
      accessibleData: {
        caption: `Entry signals of ${entry.rule}`,
        columns: ["Outcome", "Signals", "Share of all signals"],
        rows: [
          [ENTERED_LABEL, formatCount(entered), share(entered)],
          ...reasons.map((reason) => [`Blocked: ${reason.reason}`, formatCount(reason.count), share(reason.count)])
        ]
      }
    };
  });
}

// --- Data coverage ---

/** Runs up to this many trading days are drawn a day per cell; longer runs a month per cell. */
export const COVERAGE_DAILY_LIMIT = 130;

export interface CoverageStripModel {
  granularity: "day" | "month";
  rows: CoverageStripRow[];
  ticks: CoverageStripTick[];
  description: string;
  accessibleData: ChartAccessibleData;
}

/** Longest run of consecutive missing values: its length and the index it starts at. */
export function longestGap(values: ReadonlyArray<number | null | undefined>): { length: number; start: number } {
  let best = { length: 0, start: -1 };
  let run = 0;
  values.forEach((value, index) => {
    run = isFiniteNumber(value) ? 0 : run + 1;
    if (run > best.length) best = { length: run, start: index - run + 1 };
  });
  return best;
}

/** Days with a bar against days without, per instrument: by day for a short run, by month for a long one. */
export function buildCoverageStrip(
  daily: StrategyBuilderDailySeries | null | undefined,
  instruments: ReadonlyArray<{ alias: string; symbol: string }> = [],
  dailyLimit = COVERAGE_DAILY_LIMIT
): CoverageStripModel | null {
  const dates = daily?.dates ?? [];
  if (!daily || dates.length === 0) return null;
  const order = instrumentOrder(daily, instruments);
  if (order.length === 0) return null;
  const granularity = dates.length <= dailyLimit ? "day" : "month";

  // Each period is a run of consecutive day indices.
  const periods: Array<{ label: string; key: string; from: number; to: number }> = [];
  dates.forEach((date, index) => {
    const key = granularity === "day" ? date : date.slice(0, 7);
    const last = periods[periods.length - 1];
    if (last && last.key === key) {
      last.to = index;
      return;
    }
    const month = MONTHS[Number(date.slice(5, 7)) - 1] ?? date.slice(5, 7);
    periods.push({ key, from: index, to: index, label: granularity === "day" ? date : `${month} ${date.slice(0, 4)}` });
  });

  const rows = order.map(({ alias, label }) => {
    const closes = daily.closes[alias] ?? [];
    return {
      id: alias,
      label,
      cells: periods.map((period) => {
        let covered = 0;
        for (let index = period.from; index <= period.to; index += 1) {
          if (isFiniteNumber(closes[index])) covered += 1;
        }
        return { label: period.label, covered, total: period.to - period.from + 1 };
      })
    };
  });

  let ticks: CoverageStripTick[];
  if (granularity === "day") {
    const step = Math.max(1, Math.ceil(periods.length / 6));
    ticks = periods.flatMap((period, index) => (index % step === 0 ? [{ index, label: formatTimeTickLabel(period.key, 0) }] : []));
  } else {
    const years = periods.flatMap((period, index) => (index === 0 || period.key.endsWith("-01") ? [{ index, label: period.key.slice(0, 4) }] : []));
    // A run that starts late in a year would print two year labels on top of each other.
    const spaced = years.filter((tick, position) => position !== 0 || years.length === 1 || years[1]!.index - tick.index >= 6);
    const step = Math.max(1, Math.ceil(spaced.length / 12));
    ticks = spaced.filter((_, position) => position % step === 0);
  }

  const totals = order.map(({ alias, label }) => {
    const closes = daily.closes[alias] ?? [];
    const printed = dates.reduce((sum, _, index) => sum + (isFiniteNumber(closes[index]) ? 1 : 0), 0);
    const gap = longestGap(dates.map((_, index) => closes[index]));
    return { label, printed, missing: dates.length - printed, gap };
  });
  return {
    granularity,
    rows,
    ticks,
    description:
      `Days with a bar by ${granularity}, ${dates[0]} to ${dates[dates.length - 1]}. ` +
      totals.map((entry) => `${entry.label}: ${formatCount(entry.printed)} of ${pluralizeCount(dates.length, "trading day")}`).join("; ") + ".",
    accessibleData: {
      caption: "Days with and without a bar by instrument",
      columns: ["Instrument", "Days with a bar", "Days without", "Coverage", "Longest run without a bar"],
      rows: totals.map((entry) => [
        entry.label,
        formatCount(entry.printed),
        formatCount(entry.missing),
        formatShare(entry.printed / dates.length),
        entry.gap.length === 0 ? "None" : `${pluralizeCount(entry.gap.length, "day")} from ${dates[entry.gap.start]}`
      ])
    }
  };
}

// --- Studies ---

/** Win rate cannot be negative; every other objective can, so its shading diverges around zero. */
export function objectiveIsSigned(objective: StrategyBuilderObjective | string | null | undefined): boolean {
  return objective !== "WinRate";
}

export interface SweepHeatmapModel {
  rowLabels: string[];
  columnLabels: string[];
  cells: Array<Array<ValueHeatmapCell | null>>;
  scale: ValueHeatmapScale;
}

export function buildSweepHeatmap(grid: SweepGrid, objective: StrategyBuilderObjective | string): SweepHeatmapModel {
  return {
    rowLabels: grid.rows.map((row) => formatParameterValue(row.value)),
    columnLabels: grid.columnValues.map(formatParameterValue),
    scale: objectiveIsSigned(objective) ? "diverging" : "sequential",
    cells: grid.rows.map((row) => row.cells.map((cell): ValueHeatmapCell | null => {
      if (!cell) return null;
      if (!isFiniteNumber(cell.objective)) return { value: null, text: cell.failed ? "Failed" : NOT_AVAILABLE, problem: true };
      return { value: cell.objective, text: formatObjective(objective, cell.objective), emphasis: cell.best, note: cell.best ? "best" : undefined };
    }))
  };
}

/** Training against test objective per walk-forward window. Null when no window has either figure. */
export function buildWalkForwardBars(rows: readonly WalkForwardRow[], objective: StrategyBuilderObjective | string): SignedBarsModel | null {
  const scored = rows.filter((row) => isFiniteNumber(row.trainObjective) || isFiniteNumber(row.testObjective));
  if (scored.length === 0) return null;
  const text = (value: number | null) => (isFiniteNumber(value) ? formatObjective(objective, value) : NOT_AVAILABLE);
  const lower = scored.filter((row) => isFiniteNumber(row.trainObjective) && isFiniteNumber(row.testObjective) && row.testObjective < row.trainObjective).length;
  const label = objectiveLabel(objective);
  return {
    series: [
      { label: "Training (chosen with hindsight)", color: "var(--chart-bench, #8C918F)" },
      { label: "Test (out of sample)", color: "var(--chart-primary, #29323A)" }
    ],
    rows: scored.map((row) => ({
      id: row.id,
      label: `Window ${formatNumber(row.position, { maximumFractionDigits: 0 })} · from ${row.testFrom}`,
      values: [row.trainObjective, row.testObjective],
      valueLabels: [text(row.trainObjective), text(row.testObjective)]
    })),
    description:
      `${label} in training and in the test period that follows, for ${pluralizeCount(scored.length, "window")}. ` +
      `The test figure was lower than training in ${formatCount(lower)} of them.`,
    accessibleData: {
      caption: `${label} by window, training against test`,
      columns: ["Window", "Test period", "Training objective", "Test objective"],
      rows: scored.map((row) => [formatCount(row.position), `${row.testFrom} to ${row.testTo}`, text(row.trainObjective), text(row.testObjective)])
    }
  };
}
