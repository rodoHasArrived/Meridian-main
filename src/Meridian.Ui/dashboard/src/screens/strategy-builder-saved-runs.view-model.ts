// Pure logic for the Strategy Builder's saved runs: turning a saved request back into the
// backtest form, choosing two runs, and the side-by-side comparison (figures, what differs
// between the two requests, and both equity curves on one axis). Nothing here touches React, the
// DOM or the network.
import type { TimeSeriesLine } from "@/components/charts";
import type { ChartAccessibleData } from "@/components/charts/chart-a11y";
import { formatCount, formatDecimal, formatNumber, formatRatioAsPercent, pluralizeCount } from "@/lib/format";
import type { StrategyBuilderBacktestRequest, StrategyBuilderSavedRun, StrategyDefinition } from "@/types";
import {
  CORPORATE_ACTION_OPTIONS,
  createBacktestForm,
  formatAmount,
  formatShare,
  formatTradeReturn,
  NOT_AVAILABLE,
  type BacktestForm
} from "@/screens/strategy-builder-screen.view-model";
import { formatMeanReturn } from "@/screens/strategy-builder-trust.view-model";

function isFiniteNumber(value: number | null | undefined): value is number {
  return typeof value === "number" && Number.isFinite(value);
}

// --- A saved request back into the form ---

/** The backtest form that would send `request` again; settings the request omits keep the form's defaults. */
export function backtestFormFromRequest(request: StrategyBuilderBacktestRequest): BacktestForm {
  const defaults = createBacktestForm();
  const text = (value: number | null | undefined, fallback: string) => (isFiniteNumber(value) ? String(value) : fallback);
  return {
    from: request.from ?? "",
    to: request.to ?? "",
    initialCash: text(request.initialCash, defaults.initialCash),
    maxParticipationRate: text(request.maxParticipationRate, defaults.maxParticipationRate),
    slippageBasisPoints: text(request.slippageBasisPoints, defaults.slippageBasisPoints),
    commissionPerShare: text(request.commissionPerShare, defaults.commissionPerShare),
    commissionMinimum: text(request.commissionMinimum, defaults.commissionMinimum),
    cashEvents: (request.cashEvents ?? []).map((event) => ({ symbol: event.symbol, date: event.date, cashPerShare: String(event.cashPerShare) })),
    corporateActions: request.corporateActions ?? defaults.corporateActions,
    requireSecurityMaster: request.requireSecurityMaster === true,
    useStoredDividends: request.useStoredDividends !== false,
    regimeSeries: request.regimeSeries ?? ""
  };
}

// --- Choosing two runs ---

export const MAX_COMPARED_RUNS = 2;

/** Ticks or unticks a run. At most two stay chosen: choosing a third lets go of the one chosen first. */
export function toggleRunSelection(selected: readonly string[], runId: string): string[] {
  if (selected.includes(runId)) return selected.filter((id) => id !== runId);
  return [...selected, runId].slice(-MAX_COMPARED_RUNS);
}

// --- Figures side by side ---

type FigureKind = "amount" | "ratio" | "share" | "tradeReturn" | "meanReturn" | "count" | "number";

export interface RunComparisonRow {
  id: string;
  /** "Summary", "Attribution", "Trade statistics" or "Significance". */
  group: string;
  label: string;
  a: string;
  b: string;
  /** B less A, in the figure's unit (percentage points for a share or a return); "Not available" when either is missing. */
  difference: string;
}

const POINTS = "pts";

function formatFigure(kind: FigureKind, value: number | null | undefined): string {
  switch (kind) {
    case "amount": return formatAmount(value);
    case "ratio": return formatRatioAsPercent(value, { signed: true, minimumFractionDigits: 2, maximumFractionDigits: 2 });
    case "share": return formatShare(value);
    case "tradeReturn": return formatTradeReturn(value);
    case "meanReturn": return formatMeanReturn(value);
    case "count": return formatCount(value);
    default: return formatDecimal(value, 2);
  }
}

function formatFigureDifference(kind: FigureKind, a: number | null | undefined, b: number | null | undefined): string {
  if (!isFiniteNumber(a) || !isFiniteNumber(b)) return NOT_AVAILABLE;
  const difference = b - a;
  switch (kind) {
    case "count": return formatCount(difference, { signed: true });
    case "ratio":
    case "share":
    case "tradeReturn":
      return `${formatDecimal(difference * 100, 2, { signed: true })} ${POINTS}`;
    case "meanReturn":
      return `${formatDecimal(difference * 100, 3, { signed: true })} ${POINTS}`;
    default: return formatDecimal(difference, 2, { signed: true });
  }
}

/** Summary, attribution, trade statistics and significance of two saved runs, with B less A. */
export function buildRunComparisonRows(a: StrategyBuilderSavedRun, b: StrategyBuilderSavedRun): RunComparisonRow[] {
  const rows: RunComparisonRow[] = [];
  const add = (group: string, id: string, label: string, kind: FigureKind, read: (run: StrategyBuilderSavedRun) => number | null | undefined) => {
    const left = read(a);
    const right = read(b);
    rows.push({
      id: `${group}:${id}`,
      group,
      label,
      a: formatFigure(kind, left),
      b: formatFigure(kind, right),
      difference: formatFigureDifference(kind, left, right)
    });
  };

  add("Summary", "netPnl", "Net P&L", "amount", (run) => run.result.summary.netPnl);
  add("Summary", "totalReturn", "Total return", "ratio", (run) => run.result.summary.totalReturn);
  add("Summary", "annualizedReturn", "Annualized return", "ratio", (run) => run.result.summary.annualizedReturn);
  add("Summary", "sharpeRatio", "Sharpe ratio", "number", (run) => run.result.summary.sharpeRatio);
  add("Summary", "maxDrawdown", "Max drawdown", "share", (run) => run.result.summary.maxDrawdownPercent);
  add("Summary", "finalEquity", "Final equity", "amount", (run) => run.result.summary.finalEquity);
  add("Summary", "fills", "Fills", "count", (run) => run.result.summary.fillCount);
  add("Summary", "commissions", "Commissions", "amount", (run) => run.result.summary.totalCommissions);
  add("Summary", "cashEventIncome", "Cash event income", "amount", (run) => run.result.summary.cashEventIncome);

  add("Attribution", "baselineNetPnl", "Baseline net P&L", "amount", (run) => run.result.attribution?.baselineNetPnl);
  add("Attribution", "ruleContribution", "Rule contribution", "amount", (run) => run.result.attribution?.ruleContribution);
  add("Attribution", "closedTradePnl", "Closed-trade P&L", "amount", (run) => run.result.attribution?.closedTradePnl);

  add("Trade statistics", "closedTrades", "Closed trades", "count", (run) => run.result.tradeStatistics?.closedTrades);
  add("Trade statistics", "unfinishedTrades", "Unfinished trades", "count", (run) => run.result.tradeStatistics?.unfinishedTrades);
  add("Trade statistics", "winRate", "Win rate", "share", (run) => run.result.tradeStatistics?.winRate);
  add("Trade statistics", "averageReturn", "Average return", "tradeReturn", (run) => run.result.tradeStatistics?.averageReturn);
  add("Trade statistics", "medianReturn", "Median return", "tradeReturn", (run) => run.result.tradeStatistics?.medianReturn);
  add("Trade statistics", "bestReturn", "Best trade", "tradeReturn", (run) => run.result.tradeStatistics?.bestReturn);
  add("Trade statistics", "worstReturn", "Worst trade", "tradeReturn", (run) => run.result.tradeStatistics?.worstReturn);
  add("Trade statistics", "averageHoldingDays", "Average holding days", "number", (run) => run.result.tradeStatistics?.averageHoldingDays);

  add("Significance", "meanReturn", "Mean return per trade", "meanReturn", (run) => run.result.tradeSignificance?.meanReturn);
  add("Significance", "meanReturnLow", "95% interval, low end", "meanReturn", (run) => run.result.tradeSignificance?.meanReturnLow);
  add("Significance", "meanReturnHigh", "95% interval, high end", "meanReturn", (run) => run.result.tradeSignificance?.meanReturnHigh);
  add("Significance", "tStatistic", "t-statistic", "number", (run) => run.result.tradeSignificance?.tStatistic);
  add("Significance", "shareOfResamplesPositive", "Resamples above zero", "share", (run) => run.result.tradeSignificance?.shareOfResamplesPositive);
  return rows;
}

// --- What differs between the two requests ---

export interface RunDifference {
  id: string;
  /** "Parameter", "Setting" or "Definition". */
  kind: string;
  label: string;
  a: string;
  b: string;
}

const CORPORATE_ACTION_LABELS = new Map<string, string>(CORPORATE_ACTION_OPTIONS.map((option) => [option.value, option.label]));

const yesNo = (value: boolean | null | undefined) => (value ? "Yes" : "No");
const plain = (value: number | null | undefined) => (isFiniteNumber(value) ? String(value) : NOT_AVAILABLE);

const DEFINITION_PARTS: ReadonlyArray<{ key: keyof StrategyDefinition; label: string; describe: (definition: StrategyDefinition) => string }> = [
  { key: "name", label: "Name", describe: (definition) => definition.name || NOT_AVAILABLE },
  { key: "version", label: "Version", describe: (definition) => definition.version || NOT_AVAILABLE },
  {
    key: "instruments", label: "Instruments",
    describe: (definition) => (definition.instruments ?? []).map((instrument) => `${instrument.alias} ${instrument.symbol}`).join(", ") || "None"
  },
  { key: "series", label: "Series", describe: (definition) => pluralizeCount((definition.series ?? []).length, "series", { plural: "series" }) },
  { key: "baseAllocations", label: "Base allocations", describe: (definition) => pluralizeCount((definition.baseAllocations ?? []).length, "allocation") },
  { key: "rules", label: "Trade rules", describe: (definition) => pluralizeCount((definition.rules ?? []).length, "rule") },
  { key: "rebalances", label: "Rebalances", describe: (definition) => pluralizeCount((definition.rebalances ?? []).length, "rebalance") },
  { key: "halts", label: "Halts", describe: (definition) => pluralizeCount((definition.halts ?? []).length, "halt") },
  { key: "data", label: "Data policy", describe: (definition) => `Max stale days ${plain(definition.data?.maxStaleDays)}` },
  { key: "maxOpenTrades", label: "Max open trades", describe: (definition) => plain(definition.maxOpenTrades) },
  { key: "allowShort", label: "Allow short positions", describe: (definition) => yesNo(definition.allowShort) }
];

/**
 * Everything that differs between what the two runs were asked to do: the definition's named
 * parameters first, then the request settings, then other parts of the definition. Where a part
 * of the definition differs in content but reads the same in summary, it says so.
 */
export function buildRunDifferences(a: StrategyBuilderSavedRun, b: StrategyBuilderSavedRun): RunDifference[] {
  const differences: RunDifference[] = [];
  const left = a.request;
  const right = b.request;

  const leftParameters = left.definition?.parameters ?? {};
  const rightParameters = right.definition?.parameters ?? {};
  for (const name of [...new Set([...Object.keys(leftParameters), ...Object.keys(rightParameters)])]) {
    if (leftParameters[name] === rightParameters[name]) continue;
    differences.push({
      id: `parameter:${name}`, kind: "Parameter", label: name,
      a: name in leftParameters ? plain(leftParameters[name]) : "Not declared",
      b: name in rightParameters ? plain(rightParameters[name]) : "Not declared"
    });
  }

  const setting = (id: string, label: string, read: (request: StrategyBuilderBacktestRequest) => string) => {
    const before = read(left);
    const after = read(right);
    if (before !== after) differences.push({ id: `setting:${id}`, kind: "Setting", label, a: before, b: after });
  };
  setting("from", "From date", (request) => request.from);
  setting("to", "To date", (request) => request.to);
  setting("initialCash", "Initial cash", (request) => plain(request.initialCash));
  setting("maxParticipationRate", "Max participation rate", (request) => plain(request.maxParticipationRate));
  setting("slippageBasisPoints", "Slippage (bps)", (request) => plain(request.slippageBasisPoints));
  setting("commissionPerShare", "Commission per share", (request) => plain(request.commissionPerShare));
  setting("commissionMinimum", "Minimum commission per order", (request) => plain(request.commissionMinimum));
  setting("corporateActions", "Corporate actions",
    (request) => CORPORATE_ACTION_LABELS.get(request.corporateActions ?? "SecurityMaster") ?? String(request.corporateActions));
  setting("requireSecurityMaster", "Require the Security Master", (request) => yesNo(request.requireSecurityMaster));
  setting("useStoredDividends", "Use imported dividend histories", (request) => yesNo(request.useStoredDividends !== false));
  setting("regimeSeries", "Split trades by series", (request) => request.regimeSeries || "None");
  setting("cashEvents", "Cash events", (request) => {
    const events = request.cashEvents ?? [];
    return events.length === 0 ? "None" : events.map((event) => `${event.symbol} ${event.date} ${event.cashPerShare}`).join(", ");
  });

  for (const part of DEFINITION_PARTS) {
    if (JSON.stringify(left.definition?.[part.key]) === JSON.stringify(right.definition?.[part.key])) continue;
    const before = part.describe(left.definition);
    const after = part.describe(right.definition);
    const same = before === after;
    differences.push({
      id: `definition:${part.key}`, kind: "Definition", label: part.label,
      a: same ? `${before} (contents differ)` : before,
      b: same ? `${after} (contents differ)` : after
    });
  }
  return differences;
}

// --- Both equity curves on one axis ---

/** Points drawn per curve at most; longer runs are thinned evenly, keeping the last day. */
export const MAX_COMPARISON_POINTS = 1500;
const MAX_ACCESSIBLE_ROWS = 60;
const RUN_A_COLOR = "var(--chart-primary, #29323A)";
const RUN_B_COLOR = "var(--chart-crosshair, #C56343)";

export interface EquityComparisonModel {
  /** Every day either run has a value, ascending. */
  labels: string[];
  series: TimeSeriesLine[];
  /** True when the runs started with different cash, so each curve is a percentage of its own start. */
  normalised: boolean;
  description: string;
  accessibleData: ChartAccessibleData;
}

/** Starting cash of a saved run: what was requested, or what the summary reports. */
export function runInitialCash(run: StrategyBuilderSavedRun): number | null {
  const requested = run.request.initialCash;
  if (isFiniteNumber(requested) && requested > 0) return requested;
  const reported = run.result.summary.initialCapital;
  return isFiniteNumber(reported) && reported > 0 ? reported : null;
}

/** A tick on the comparison chart's value axis: whole units, since the axis spans thousands. */
export function formatComparisonAxis(value: number): string {
  return formatNumber(value, { maximumFractionDigits: 0 });
}

/** An equity figure in the comparison chart's unit. */
export function formatComparisonEquity(value: number, normalised: boolean): string {
  return normalised ? formatDecimal(value, 1) : formatAmount(value);
}

/** Null when neither run has two days of equity to draw. */
export function buildEquityComparison(a: StrategyBuilderSavedRun, b: StrategyBuilderSavedRun, maxPoints = MAX_COMPARISON_POINTS): EquityComparisonModel | null {
  const runs = [a, b];
  const labels = [...new Set(runs.flatMap((run) => run.result.equity.map((point) => point.date)))].sort();
  if (labels.length < 2) return null;
  const position = new Map(labels.map((date, index) => [date, index]));
  const cash = runs.map(runInitialCash);
  const normalised = cash[0] !== cash[1] && cash.every(isFiniteNumber);
  const scale = (run: number, equity: number) => (normalised ? (equity / (cash[run] as number)) * 100 : equity);

  const lines = runs.map((run, index) => {
    const all = run.result.equity
      .filter((point) => isFiniteNumber(point.equity))
      .map((point) => ({ index: position.get(point.date) as number, value: scale(index, point.equity) }));
    const step = Math.max(1, Math.ceil(all.length / maxPoints));
    const points = all.filter((_, at) => at % step === 0 || at === all.length - 1);
    return { all, points };
  });

  const letter = ["A", "B"];
  const series: TimeSeriesLine[] = runs.map((run, index) => ({
    label: `${letter[index]}: ${run.name}`,
    color: index === 0 ? RUN_A_COLOR : RUN_B_COLOR,
    dashed: index === 1,
    points: lines[index]!.points
  }));

  const byDate = lines.map((line) => new Map(line.all.map((point) => [point.index, point.value])));
  const step = Math.max(1, Math.ceil(labels.length / MAX_ACCESSIBLE_ROWS));
  const cell = (run: number, index: number) => {
    const value = byDate[run]!.get(index);
    return value === undefined ? NOT_AVAILABLE : formatComparisonEquity(value, normalised);
  };
  const unit = normalised ? "as a percentage of its starting equity" : "in the currency of the stored prices";
  const ends = lines.map((line, index) => {
    const last = line.all[line.all.length - 1];
    return last ? `${letter[index]} ends at ${formatComparisonEquity(last.value, normalised)}` : `${letter[index]} has no equity`;
  });
  return {
    labels,
    series,
    normalised,
    description: `Equity of the two runs from ${labels[0]} to ${labels[labels.length - 1]}, ${unit}. ${ends.join("; ")}.`,
    accessibleData: {
      caption: normalised ? "Equity of both runs, each as a percentage of its starting equity" : "Equity of both runs",
      columns: ["Date", series[0]!.label, series[1]!.label],
      rows: labels
        .map((date, index) => ({ date, index }))
        .filter((entry) => entry.index % step === 0 || entry.index === labels.length - 1)
        .map((entry) => [entry.date, cell(0, entry.index), cell(1, entry.index)])
    }
  };
}
