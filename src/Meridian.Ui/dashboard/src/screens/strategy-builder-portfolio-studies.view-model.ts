// Decisions for the period and combination studies: what the forms will send, why they cannot
// run yet, and how the responses read as rows, sentences and chart series. No React, no I/O.
import type { ChartAccessibleData } from "@/components/charts";
import { formatDecimal, formatNumber, formatRatioAsPercent, pluralizeCount } from "@/lib/format";
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderCombinationRequest,
  StrategyBuilderCombinationResponse,
  StrategyBuilderDefinitionSummary,
  StrategyBuilderPeriodLength,
  StrategyBuilderPeriodResponse,
  StrategyDefinition
} from "@/types";

// Mirror StrategyBuilderResearchService.MinSleeves / MaxSleeves.
export const MIN_SLEEVES = 2;
export const MAX_SLEEVES = 8;

export const PERIOD_OPTIONS: ReadonlyArray<{ value: StrategyBuilderPeriodLength; label: string }> = [
  { value: "Year", label: "Calendar year" },
  { value: "Quarter", label: "Calendar quarter" },
  { value: "Month", label: "Calendar month" }
];

export function isPeriodLength(value: string): value is StrategyBuilderPeriodLength {
  return PERIOD_OPTIONS.some((option) => option.value === value);
}

const signedAmount = (value: number | null | undefined) => formatDecimal(value, 2, { signed: true });
const share = (value: number | null | undefined) => formatRatioAsPercent(value, { minimumFractionDigits: 1, maximumFractionDigits: 1 });

// --- Period study ---

export interface PeriodRow {
  id: string;
  label: string;
  from: string;
  to: string;
  isPartial: boolean;
  best: boolean;
  worst: boolean;
  /** The figure the study ranks periods by. */
  measure: number;
  netPnl: number;
  baselineNetPnl: number | null;
  periodReturn: number | null;
  maxDrawdownPercent: number;
  closedTrades: number;
  wins: number;
  closedTradePnl: number;
}

/** What the study measures each period by, as a column and sentence label. */
export function periodMeasureLabel(response: Pick<StrategyBuilderPeriodResponse, "concentration">): string {
  return response.concentration?.measure === "NetPnl" ? "Net P&L" : "Rule contribution";
}

export function buildPeriodRows(response: Pick<StrategyBuilderPeriodResponse, "periods" | "concentration">): PeriodRow[] {
  const concentration = response.concentration;
  const several = (response.periods?.length ?? 0) > 1;
  return (response.periods ?? []).map((period, index) => ({
    id: period.label,
    label: period.label,
    from: period.from,
    to: period.to,
    isPartial: period.isPartial,
    best: several && concentration?.bestPeriod === index,
    worst: several && concentration?.worstPeriod === index && concentration.worstPeriod !== concentration.bestPeriod,
    measure: concentration?.measure === "NetPnl" ? period.netPnl : period.ruleContribution ?? period.netPnl,
    netPnl: period.netPnl,
    baselineNetPnl: period.baselineNetPnl ?? null,
    periodReturn: period.return ?? null,
    maxDrawdownPercent: period.maxDrawdownPercent,
    closedTrades: period.closedTrades,
    wins: period.wins,
    closedTradePnl: period.closedTradePnl
  }));
}

export interface PeriodHeadline {
  tone: "info" | "warning" | "success";
  title: string;
  text: string;
}

/** One sentence on how much the result leans on its best period; null when there is nothing to compare. */
export function describePeriodConcentration(response: Pick<StrategyBuilderPeriodResponse, "periods" | "concentration" | "period">): PeriodHeadline | null {
  const { concentration, periods } = response;
  if (!concentration || !periods || periods.length < 2) return null;
  const unit = response.period.toLowerCase();
  const measure = periodMeasureLabel(response).toLowerCase();
  const best = periods[concentration.bestPeriod];
  const gained = `${concentration.positivePeriods} of ${pluralizeCount(periods.length, unit)} gained`;
  if (concentration.total <= 0) {
    return {
      tone: "info",
      title: `No gain to spread: ${measure} is ${signedAmount(concentration.total)}`,
      text: `${gained}.`
    };
  }
  const leans = concentration.totalWithoutBest <= 0;
  return {
    tone: leans ? "warning" : "success",
    title: leans ? `One ${unit} carries the result` : `The result does not rest on one ${unit}`,
    text: `${gained}. The best, ${best?.label ?? "unknown"}, made ${share(concentration.bestShareOfGains)} of what the gaining ${unit}s made; ` +
      `without it ${measure} is ${signedAmount(concentration.totalWithoutBest)} of ${signedAmount(concentration.total)}.`
  };
}

// --- Combination study ---

/** One added sleeve as typed: a saved definition and the capital it is given. */
export interface SleeveDraft {
  key: number;
  definitionId: string;
  capital: string;
}

export interface PlannedSleeve {
  /** Null for the definition in the editor. */
  definitionId: string | null;
  label: string;
  /** Null until a usable amount is entered; a missing amount is never treated as zero. */
  capital: number | null;
}

export interface CombinationPlan {
  /** Why the study cannot start; null when it can. */
  blocker: string | null;
  /** What it will run. */
  text: string | null;
  /** Per added sleeve key: what is wrong with it. */
  errors: Record<number, string>;
  /** What is wrong with the editor sleeve's capital. */
  ownCapitalError: string | null;
  sleeves: PlannedSleeve[];
}

const CAPITAL_ERROR = "Enter the capital for this sleeve: a number above zero, without separators.";

/** A plain number above zero, read the way the backtest form reads its starting cash: no separators. */
function parseCapital(text: string): number | null {
  const value = Number(text.trim());
  return text.trim() !== "" && Number.isFinite(value) && value > 0 ? value : null;
}

/** Labels must differ, so a saved definition that shares a name with another sleeve is told apart by its identifier. */
function uniqueLabel(preferred: string, fallback: string, taken: Set<string>): string {
  let label = preferred.trim() || fallback;
  if (taken.has(label.toLowerCase())) label = `${label} (${fallback})`;
  for (let n = 2; taken.has(label.toLowerCase()); n++) label = `${preferred.trim() || fallback} (${n})`;
  taken.add(label.toLowerCase());
  return label;
}

export function planCombination(
  definition: Pick<StrategyDefinition, "name">,
  ownCapital: string,
  drafts: readonly SleeveDraft[],
  saved: readonly StrategyBuilderDefinitionSummary[] | null
): CombinationPlan {
  const errors: Record<number, string> = {};
  const taken = new Set<string>();
  const sleeves: PlannedSleeve[] = [];
  const own = parseCapital(ownCapital);
  const ownCapitalError = own === null ? CAPITAL_ERROR : null;
  sleeves.push({ definitionId: null, label: uniqueLabel(definition.name, "This definition", taken), capital: own });

  for (const draft of drafts) {
    const summary = saved?.find((item) => item.definitionId === draft.definitionId);
    const capital = parseCapital(draft.capital);
    if (!summary) errors[draft.key] = "Choose a saved definition.";
    else if (capital === null) errors[draft.key] = CAPITAL_ERROR;
    sleeves.push({
      definitionId: summary?.definitionId ?? null,
      label: uniqueLabel(summary?.name ?? "", draft.definitionId || `Sleeve ${sleeves.length + 1}`, taken),
      capital
    });
  }

  const blocker = sleeves.length < MIN_SLEEVES ? "Add at least one saved definition to combine with this one."
    : sleeves.length > MAX_SLEEVES ? `A combination takes at most ${MAX_SLEEVES} sleeves.`
    : ownCapitalError || Object.keys(errors).length > 0 ? "Fix the sleeves marked above."
    : null;
  const amounts = sleeves.map((sleeve) => sleeve.capital).filter((capital): capital is number => capital !== null);
  const total = amounts.reduce((sum, capital) => sum + capital, 0);
  return {
    blocker,
    text: blocker || amounts.length !== sleeves.length
      ? null
      : `${sleeves.length} sleeves on ${formatDecimal(total, 2)} in total: ${sleeves.map((sleeve, index) => `${sleeve.label} ${share(amounts[index]! / total)}`).join(", ")}`,
    errors,
    ownCapitalError,
    sleeves
  };
}

/**
 * The request for a plan: every sleeve reuses the backtest settings (window, costs, corporate
 * actions) with its own definition and capital. `definitions` holds the saved definitions fetched
 * for the plan, by identifier; a sleeve whose definition is missing from it throws.
 */
export function buildCombinationRequest(
  backtest: StrategyBuilderBacktestRequest,
  plan: Pick<CombinationPlan, "sleeves">,
  definitions: ReadonlyMap<string, StrategyDefinition>
): StrategyBuilderCombinationRequest {
  return {
    sleeves: plan.sleeves.map((sleeve) => {
      const definition = sleeve.definitionId === null ? backtest.definition : definitions.get(sleeve.definitionId);
      // Running the editor's definition under another sleeve's name would be a wrong answer that looks right.
      if (!definition) throw new Error(`The saved definition for "${sleeve.label}" could not be read, so the combination was not sent.`);
      if (sleeve.capital === null) throw new Error(`"${sleeve.label}" has no capital entered, so the combination was not sent.`);
      return { label: sleeve.label, backtest: { ...backtest, definition, initialCash: sleeve.capital } };
    })
  };
}

export interface SleeveRow {
  id: string;
  label: string;
  capital: number;
  capitalShare: number;
  netPnl: number | null;
  pnlShare: number | null;
  riskShare: number | null;
  annualizedVolatility: number | null;
  annualizedSharpe: number | null;
  maxDrawdownAmount: number | null;
  symbols: string;
  error: string | null;
}

export function buildSleeveRows(response: Pick<StrategyBuilderCombinationResponse, "sleeves">): SleeveRow[] {
  return (response.sleeves ?? []).map((sleeve) => ({
    id: sleeve.label,
    label: sleeve.label,
    capital: sleeve.capital,
    capitalShare: sleeve.capitalShare,
    netPnl: sleeve.summary?.netPnl ?? null,
    pnlShare: sleeve.pnlShare ?? null,
    riskShare: sleeve.riskShare ?? null,
    annualizedVolatility: sleeve.annualizedVolatility ?? null,
    annualizedSharpe: sleeve.returnStatistics?.annualizedSharpe ?? null,
    maxDrawdownAmount: sleeve.maxDrawdownAmount ?? null,
    symbols: sleeve.symbols.join(", "),
    error: sleeve.error ?? null
  }));
}

export interface CorrelationRow {
  id: string;
  first: string;
  second: string;
  correlation: number | null;
  observations: number;
}

export function buildCorrelationRows(response: Pick<StrategyBuilderCombinationResponse, "sleeves" | "correlations">): CorrelationRow[] {
  const labels = (response.sleeves ?? []).map((sleeve) => sleeve.label);
  return (response.correlations ?? []).map((pair) => ({
    id: `${pair.first}-${pair.second}`,
    first: labels[pair.first] ?? `Sleeve ${pair.first + 1}`,
    second: labels[pair.second] ?? `Sleeve ${pair.second + 1}`,
    correlation: pair.correlation ?? null,
    observations: pair.observations
  }));
}

export function formatCorrelation(value: number | null | undefined): string {
  return formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 2, signed: true });
}

export function formatRatio(value: number | null | undefined): string {
  return formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

/** What holding the sleeves together did to risk, in one sentence; null when it was not measured. */
export function describeDiversification(response: Pick<StrategyBuilderCombinationResponse, "combined">): PeriodHeadline | null {
  const combined = response.combined;
  if (!combined || typeof combined.diversificationRatio !== "number" || typeof combined.annualizedVolatility !== "number") return null;
  const removed = 1 - 1 / combined.diversificationRatio;
  const little = removed < 0.05;
  return {
    tone: little ? "warning" : "info",
    title: little ? "Holding these together removed almost no risk" : `Holding these together removed ${share(removed)} of the volatility`,
    text: `Weighted by the share of the whole each made up day to day, the sleeves' volatilities average ${share(combined.weightedSleeveVolatility)} a year; together they ran at ${share(combined.annualizedVolatility)}. ` +
      (typeof combined.drawdownOverlap === "number"
        ? `The combined drawdown was ${share(combined.drawdownOverlap)} of the sleeves' own worst falls added up` +
          `${combined.drawdownOverlap > 0.95 ? ": their worst stretches came together." : "."}`
        : "")
  };
}

export interface CombinationChartModel {
  labels: string[];
  series: Array<{ label: string; points: number[] }>;
  description: string;
  accessibleData: ChartAccessibleData;
}

const MAX_ACCESSIBLE_ROWS = 60;

/** Combined value first, then each sleeve; null with fewer than two days. */
export function buildCombinationChart(response: Pick<StrategyBuilderCombinationResponse, "equity" | "sleeves">): CombinationChartModel | null {
  const equity = (response.equity ?? []).filter((point) => Number.isFinite(point.equity));
  if (equity.length < 2) return null;
  const labels = (response.sleeves ?? []).map((sleeve) => sleeve.label);
  const first = equity[0]!;
  const last = equity[equity.length - 1]!;
  const step = Math.max(1, Math.ceil(equity.length / MAX_ACCESSIBLE_ROWS));
  const sampled = equity.filter((_, index) => index % step === 0 || index === equity.length - 1);
  return {
    labels: equity.map((point) => point.date),
    series: [
      { label: "Combined", points: equity.map((point) => point.equity) },
      // A sleeve missing a day's value is left off the chart: its line is never drawn at zero.
      ...labels.flatMap((label, index) => {
        const points = equity.map((point) => point.sleeves[index]);
        return points.every((value): value is number => typeof value === "number" && Number.isFinite(value)) ? [{ label, points }] : [];
      })
    ],
    description: `Combined value from ${formatDecimal(first.equity, 2)} on ${first.date} to ${formatDecimal(last.equity, 2)} on ${last.date}, with each sleeve's value beneath it.`,
    accessibleData: {
      caption: step > 1 ? `Combined and sleeve values, every ${step} days` : "Combined and sleeve values by day",
      columns: ["Date", "Combined", ...labels],
      rows: sampled.map((point) => [point.date, formatDecimal(point.equity, 2), ...labels.map((_, index) => formatDecimal(point.sleeves[index], 2))])
    }
  };
}
