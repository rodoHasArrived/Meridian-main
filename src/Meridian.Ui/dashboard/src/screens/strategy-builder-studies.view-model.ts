// Pure logic for the Strategy Builder's research studies: parameter ranges, the run counts the
// service limits, and the rows, grid and chart built from each study's response. Nothing here
// touches React, the DOM or the network.
import type { ChartAccessibleData } from "@/components/charts/chart-a11y";
import { formatDecimal, formatNumber, formatRatioAsPercent, pluralizeCount } from "@/lib/format";
import type {
  StrategyBuilderCostSensitivityResponse,
  StrategyBuilderObjective,
  StrategyBuilderParameterRange,
  StrategyBuilderResearchRun,
  StrategyBuilderSweepResponse,
  StrategyBuilderWalkForwardResponse,
  StrategyDefinition
} from "@/types";
import { formatAmount, isRealDate, parseNumberText } from "@/screens/strategy-builder-screen.view-model";

// --- Limits the service enforces (StrategyBuilderResearchService) ---

export const MAX_SWEEP_COMBINATIONS = 200;
/** Windows × (combinations + 1): every combination in training, then the chosen one in testing. */
export const MAX_WALK_FORWARD_RUNS = 1_000;
export const MAX_COST_LEVELS = 12;
export const MAX_SLIPPAGE_BASIS_POINTS = 1_000;
export const DEFAULT_SLIPPAGE_LEVELS = "0, 2, 5, 10, 20, 50";

// --- Objectives ---

export const OBJECTIVE_OPTIONS: ReadonlyArray<{ value: StrategyBuilderObjective; label: string; hint: string }> = [
  { value: "RuleContribution", label: "Rule contribution", hint: "Net P&L less the same definition with its trade rules off." },
  { value: "NetPnl", label: "Net P&L", hint: "Net profit or loss of the run." },
  { value: "TotalReturn", label: "Total return", hint: "Total return of the run." },
  { value: "SharpeRatio", label: "Sharpe ratio", hint: "Sharpe ratio of the run." },
  { value: "ClosedTradePnl", label: "Closed-trade P&L", hint: "Sum of the closed trades' gains against not having traded." },
  { value: "WinRate", label: "Win rate", hint: "Share of closed trades that gained." },
  { value: "ReturnOverDrawdown", label: "Return over drawdown", hint: "Total return divided by the largest drawdown." }
];

export const DEFAULT_OBJECTIVE: StrategyBuilderObjective = "RuleContribution";

export function objectiveLabel(objective: StrategyBuilderObjective | string | null | undefined): string {
  return OBJECTIVE_OPTIONS.find((option) => option.value === objective)?.label ?? "Objective";
}

export function isObjective(value: string): value is StrategyBuilderObjective {
  return OBJECTIVE_OPTIONS.some((option) => option.value === value);
}

/** An objective value in the unit of what it measures: an amount, a share or a plain ratio. */
export function formatObjective(objective: StrategyBuilderObjective | string | null | undefined, value: number | null | undefined): string {
  switch (objective) {
    case "RuleContribution":
    case "NetPnl":
    case "ClosedTradePnl":
      return formatDecimal(value, 2, { signed: true });
    case "TotalReturn":
      return formatRatioAsPercent(value, { signed: true, minimumFractionDigits: 2, maximumFractionDigits: 2 });
    case "WinRate":
      return formatRatioAsPercent(value, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
    default:
      return formatDecimal(value, 2);
  }
}

/** Parameter values are shown as entered: no grouping, no rounding. */
export function formatParameterValue(value: number): string {
  return String(value);
}

export function formatParameterSet(parameters: Record<string, number> | null | undefined): string {
  const entries = Object.entries(parameters ?? {});
  return entries.map(([name, value]) => `${name} = ${formatParameterValue(value)}`).join(", ");
}

export function formatBasisPoints(value: number | null | undefined): string {
  return `${formatNumber(value, { maximumFractionDigits: 2 })} bp`;
}

function isFiniteNumber(value: number | null | undefined): value is number {
  return typeof value === "number" && Number.isFinite(value);
}

// --- Parameter ranges ---

/** What the operator typed for one parameter: a list, a from–to–step range, or both. */
export interface ParameterRangeDraft {
  selected: boolean;
  /** Comma-separated values. */
  values: string;
  from: string;
  to: string;
  step: string;
}

export type ParameterRangeDrafts = Record<string, ParameterRangeDraft>;

export function createParameterRangeDraft(): ParameterRangeDraft {
  return { selected: false, values: "", from: "", to: "", step: "" };
}

/** Most values one from–to–step range may generate; a sweep cannot use more combinations anyway. */
const MAX_RANGE_VALUES = MAX_SWEEP_COMBINATIONS;

export interface ParsedParameterValues {
  /** Distinct values, ascending. Empty when there is an error. */
  values: number[];
  error: string | null;
}

/** The values a draft describes: its list and its range together, distinct and ascending. */
export function parseParameterValues(draft: Pick<ParameterRangeDraft, "values" | "from" | "to" | "step">): ParsedParameterValues {
  const fail = (error: string): ParsedParameterValues => ({ values: [], error });
  const collected: number[] = [];

  for (const token of draft.values.split(/[,;\s]+/).filter(Boolean)) {
    const value = parseNumberText(token);
    if (value === null) return fail(`"${token}" is not a number.`);
    collected.push(value);
  }

  const rangeTexts = [draft.from, draft.to, draft.step];
  if (rangeTexts.some((text) => text.trim() !== "")) {
    const [from, to, step] = rangeTexts.map(parseNumberText);
    if (from === null || to === null || step === null) return fail("Enter from, to and step as numbers, or leave all three blank.");
    if (step <= 0) return fail("The step must be greater than zero.");
    if (to < from) return fail("The range's end must be at or above its start.");
    const count = Math.floor((to - from) / step + 1e-9) + 1;
    if (count > MAX_RANGE_VALUES) return fail(`The range makes ${count} values; use a larger step (at most ${MAX_RANGE_VALUES}).`);
    for (let index = 0; index < count; index++) {
      // Steps such as 0.1 do not add exactly; twelve significant digits removes the drift.
      collected.push(Number((from + index * step).toPrecision(12)));
    }
  }

  if (collected.length === 0) return fail("Enter at least one value, as a list or as from, to and step.");
  return { values: [...new Set(collected)].sort((left, right) => left - right), error: null };
}

export interface ParameterPlan {
  /** The chosen parameters with their values, in the definition's order. Only error-free ones. */
  ranges: StrategyBuilderParameterRange[];
  /** What is wrong with a chosen parameter's values, by parameter name. */
  errors: Record<string, string>;
  /** Number of chosen parameters, valid or not. */
  selectedCount: number;
  /** Backtests one pass over the grid needs: the product of the value counts, 1 when nothing varies. */
  combinations: number;
}

/** Only the definition's own parameters can be varied; drafts for names it no longer declares are ignored. */
export function planParameterRanges(definition: Pick<StrategyDefinition, "parameters">, drafts: ParameterRangeDrafts): ParameterPlan {
  const ranges: StrategyBuilderParameterRange[] = [];
  const errors: Record<string, string> = {};
  let selectedCount = 0;
  let combinations = 1;
  for (const name of Object.keys(definition.parameters)) {
    const draft = drafts[name];
    if (!draft?.selected) continue;
    selectedCount += 1;
    const parsed = parseParameterValues(draft);
    if (parsed.error) {
      errors[name] = parsed.error;
      continue;
    }
    ranges.push({ name, values: parsed.values });
    combinations *= parsed.values.length;
  }
  return { ranges, errors, selectedCount, combinations };
}

export interface StudyPlan {
  /** What the study will run, for the line beside the button; null when it cannot be worked out yet. */
  text: string | null;
  /** Why the study cannot be started, or null. */
  blocker: string | null;
}

function parameterBlocker(plan: ParameterPlan): string | null {
  return Object.keys(plan.errors).length > 0 ? "Fix the values of the parameters you chose to vary." : null;
}

export function planSweep(plan: ParameterPlan): StudyPlan {
  if (plan.selectedCount === 0) return { text: null, blocker: "Choose at least one parameter to vary." };
  const invalid = parameterBlocker(plan);
  if (invalid) return { text: null, blocker: invalid };
  const text = `${pluralizeCount(plan.combinations, "combination")} of at most ${MAX_SWEEP_COMBINATIONS}`;
  return {
    text,
    blocker: plan.combinations > MAX_SWEEP_COMBINATIONS
      ? `The ranges make ${plan.combinations} combinations; a sweep runs at most ${MAX_SWEEP_COMBINATIONS}. Use fewer values.`
      : null
  };
}

// --- Walk-forward ---

export interface WalkForwardForm {
  trainingDays: string;
  testDays: string;
  /** Blank or 0 means the test length. */
  stepDays: string;
  anchoredTraining: boolean;
}

export function createWalkForwardForm(): WalkForwardForm {
  return { trainingDays: "365", testDays: "90", stepDays: "", anchoredTraining: false };
}

const DAY_MS = 86_400_000;

function dayNumber(date: string): number {
  return Math.round(Date.parse(`${date}T00:00:00Z`) / DAY_MS);
}

/**
 * How many train-then-test windows fit between two days, the way the service lays them out: each
 * window starts one step after the last, and the final test period is cut short at the end date.
 * Anchoring moves where training starts, not how many windows there are.
 */
export function countWalkForwardWindows(from: string, to: string, trainingDays: number, testDays: number, stepDays: number): number {
  const first = dayNumber(from);
  const last = dayNumber(to);
  const step = stepDays > 0 ? stepDays : testDays;
  let windows = 0;
  for (let index = 0; ; index++) {
    const testFrom = first + index * step + trainingDays;
    if (testFrom > last) break;
    windows += 1;
    if (testFrom + testDays - 1 >= last) break;
  }
  return windows;
}

export interface WalkForwardSettings {
  trainingDays: number;
  testDays: number;
  stepDays: number;
  anchoredTraining: boolean;
}

export interface WalkForwardPlan extends StudyPlan {
  /** By form field: `trainingDays`, `testDays`, `stepDays`. */
  errors: Record<string, string>;
  /** Null while a field is wrong. */
  settings: WalkForwardSettings | null;
  windows: number | null;
  /** Backtests the study needs: windows × (combinations + 1). */
  runs: number | null;
}

function wholeDays(text: string, blankValue: number | null): number | null {
  if (text.trim() === "") return blankValue;
  const value = parseNumberText(text);
  return value !== null && Number.isInteger(value) ? value : null;
}

export function planWalkForward(form: WalkForwardForm, from: string, to: string, parameters: ParameterPlan): WalkForwardPlan {
  const errors: Record<string, string> = {};
  const trainingDays = wholeDays(form.trainingDays, null);
  const testDays = wholeDays(form.testDays, null);
  const stepDays = wholeDays(form.stepDays, 0);
  if (trainingDays === null || trainingDays < 1) errors.trainingDays = "Enter the training period as a whole number of days, at least 1.";
  if (testDays === null || testDays < 1) errors.testDays = "Enter the test period as a whole number of days, at least 1.";
  if (stepDays === null || stepDays < 0) {
    errors.stepDays = "Enter the step as a whole number of days, or leave it blank to use the test period.";
  } else if (stepDays > 0 && testDays !== null && testDays >= 1 && stepDays < testDays) {
    errors.stepDays = "A step shorter than the test period would make test periods overlap and count days twice. Use at least the test period, or leave it blank.";
  }
  if (Object.keys(errors).length > 0 || trainingDays === null || testDays === null || stepDays === null) {
    return { errors, settings: null, windows: null, runs: null, text: null, blocker: "Fix the walk-forward periods." };
  }

  const settings: WalkForwardSettings = { trainingDays, testDays, stepDays, anchoredTraining: form.anchoredTraining };
  const invalid = parameterBlocker(parameters);
  if (invalid) return { errors, settings, windows: null, runs: null, text: null, blocker: invalid };

  const start = from.trim();
  const end = to.trim();
  if (!isRealDate(start) || !isRealDate(end) || start > end) {
    // The backtest settings report their own errors when the study is started.
    return { errors, settings, windows: null, runs: null, text: "Choose the backtest window above to see how many windows this makes.", blocker: null };
  }

  const windows = countWalkForwardWindows(start, end, trainingDays, testDays, stepDays);
  if (windows === 0) {
    return { errors, settings, windows, runs: 0, text: null, blocker: "The backtest window is too short for one training period followed by a test period." };
  }
  const runs = windows * (parameters.combinations + 1);
  const text = `${pluralizeCount(windows, "window")} × (${pluralizeCount(parameters.combinations, "combination")} in training + 1 test run) = ` +
    `${pluralizeCount(runs, "backtest")} of at most ${formatNumber(MAX_WALK_FORWARD_RUNS, { maximumFractionDigits: 0 })}`;
  return {
    errors, settings, windows, runs, text,
    blocker: runs > MAX_WALK_FORWARD_RUNS
      ? `${pluralizeCount(windows, "window")} of ${pluralizeCount(parameters.combinations, "combination")} would need ${runs} backtests; the limit is ` +
        `${MAX_WALK_FORWARD_RUNS}. Use fewer values, longer test periods or a shorter window.`
      : null
  };
}

// --- Cost sensitivity ---

export interface ParsedSlippageLevels {
  /** Distinct levels, cheapest first. Empty when there is an error. */
  levels: number[];
  error: string | null;
}

export function parseSlippageLevels(text: string): ParsedSlippageLevels {
  const fail = (error: string): ParsedSlippageLevels => ({ levels: [], error });
  const collected: number[] = [];
  for (const token of text.split(/[,;\s]+/).filter(Boolean)) {
    const value = parseNumberText(token);
    if (value === null) return fail(`"${token}" is not a number.`);
    if (value < 0 || value > MAX_SLIPPAGE_BASIS_POINTS) return fail(`Each level must be between 0 and ${MAX_SLIPPAGE_BASIS_POINTS} basis points.`);
    collected.push(value);
  }
  const levels = [...new Set(collected)].sort((left, right) => left - right);
  if (levels.length === 0) return fail("Enter at least one slippage level.");
  if (levels.length > MAX_COST_LEVELS) return fail(`At most ${MAX_COST_LEVELS} slippage levels can be tested at once; ${levels.length} are listed.`);
  return { levels, error: null };
}

// --- Results shared by every study ---

/** The figures a study's tables show for one run. Missing figures stay null. */
export interface RunFigures {
  objective: number | null;
  ruleContribution: number | null;
  netPnl: number | null;
  closedTrades: number | null;
  /** Fraction of closed trades that gained. */
  winRate: number | null;
  /** Mean closed-trade return, as a fraction of notional. */
  averageReturn: number | null;
  fills: number | null;
  commissions: number | null;
  error: string | null;
}

export function readRunFigures(run: StrategyBuilderResearchRun | null | undefined): RunFigures {
  return {
    objective: run?.objective ?? null,
    ruleContribution: run?.ruleContribution ?? null,
    netPnl: run?.summary?.netPnl ?? null,
    closedTrades: run?.tradeStatistics?.closedTrades ?? null,
    winRate: run?.tradeStatistics?.winRate ?? run?.summary?.winRate ?? null,
    averageReturn: run?.tradeStatistics?.averageReturn ?? null,
    fills: run?.summary?.fillCount ?? null,
    commissions: run?.summary?.totalCommissions ?? null,
    error: run?.error?.trim() || null
  };
}

// --- Sweep results ---

export interface SweepRow extends RunFigures {
  id: string;
  /** Position in the response's grid order, from 1. */
  position: number;
  parameters: Record<string, number>;
  best: boolean;
}

export function buildSweepRows(response: Pick<StrategyBuilderSweepResponse, "runs" | "bestRun">): SweepRow[] {
  return (response.runs ?? []).map((run, index) => ({
    ...readRunFigures(run),
    id: `run-${index}`,
    position: index + 1,
    parameters: run.parameters ?? {},
    best: response.bestRun === index
  }));
}

/** The parameters the runs varied, in first-seen order. */
export function sweepParameterNames(rows: readonly Pick<SweepRow, "parameters">[]): string[] {
  const names: string[] = [];
  for (const row of rows) {
    for (const name of Object.keys(row.parameters)) {
      if (!names.includes(name)) names.push(name);
    }
  }
  return names;
}

export interface SweepGridCell {
  objective: number | null;
  best: boolean;
  failed: boolean;
  /** 0 (lowest objective in the grid) to 1 (highest); null when the cell has no objective. */
  share: number | null;
}

export interface SweepGridRow {
  id: string;
  value: number;
  /** Aligned to the grid's `columnValues`; null where the sweep has no run. */
  cells: Array<SweepGridCell | null>;
}

export interface SweepGrid {
  rowParameter: string;
  columnParameter: string;
  columnValues: number[];
  rows: SweepGridRow[];
}

/** The objective laid out by two parameters; null unless exactly two were varied. */
export function buildSweepGrid(rows: readonly SweepRow[]): SweepGrid | null {
  const names = sweepParameterNames(rows);
  if (names.length !== 2) return null;
  const [rowParameter, columnParameter] = names as [string, string];
  const distinct = (name: string) =>
    [...new Set(rows.map((row) => row.parameters[name]).filter(isFiniteNumber))].sort((left, right) => left - right);
  const rowValues = distinct(rowParameter);
  const columnValues = distinct(columnParameter);
  const scored = rows.map((row) => row.objective).filter(isFiniteNumber);
  const low = Math.min(...scored);
  const span = Math.max(...scored) - low;
  return {
    rowParameter,
    columnParameter,
    columnValues,
    rows: rowValues.map((value) => ({
      id: `${rowParameter}-${value}`,
      value,
      cells: columnValues.map((columnValue) => {
        const run = rows.find((row) => row.parameters[rowParameter] === value && row.parameters[columnParameter] === columnValue);
        if (!run) return null;
        return {
          objective: run.objective,
          best: run.best,
          failed: run.error !== null,
          share: isFiniteNumber(run.objective) ? (span > 0 ? (run.objective - low) / span : 1) : null
        };
      })
    }))
  };
}

// --- Walk-forward results ---

export interface WalkForwardRow {
  id: string;
  /** Position in the walk, from 1. */
  position: number;
  trainFrom: string;
  trainTo: string;
  testFrom: string;
  testTo: string;
  parameters: Record<string, number> | null;
  trainObjective: number | null;
  testObjective: number | null;
  testRuleContribution: number | null;
  testTrades: number | null;
  trainRunsFailed: number;
  error: string | null;
}

export function buildWalkForwardRows(response: Pick<StrategyBuilderWalkForwardResponse, "windows">): WalkForwardRow[] {
  return (response.windows ?? []).map((window, index) => {
    const test = readRunFigures(window.test);
    return {
      id: `window-${index}`,
      position: index + 1,
      trainFrom: window.trainFrom,
      trainTo: window.trainTo,
      testFrom: window.testFrom,
      testTo: window.testTo,
      parameters: window.selectedParameters ?? null,
      trainObjective: window.trainObjective ?? null,
      testObjective: test.objective,
      testRuleContribution: test.ruleContribution,
      testTrades: test.closedTrades,
      trainRunsFailed: window.trainRunsFailed > 0 ? window.trainRunsFailed : 0,
      error: window.error?.trim() || test.error
    };
  });
}

/** One sentence on how far the objective fell (or rose) from training to testing; null when either mean is missing. */
export function describeDropOff(
  objective: StrategyBuilderObjective | string,
  meanTrain: number | null | undefined,
  meanTest: number | null | undefined
): string | null {
  if (!isFiniteNumber(meanTrain) || !isFiniteNumber(meanTest)) return null;
  const subject = `the mean objective (${objectiveLabel(objective)})`;
  const difference = meanTest - meanTrain;
  if (difference === 0) return `Out of sample, ${subject} matched training.`;
  const change = formatObjective(objective, Math.abs(difference)).replace(/^[+-]/, "");
  const kept = meanTrain > 0
    ? ` The chosen parameters kept ${formatRatioAsPercent(meanTest / meanTrain, { maximumFractionDigits: 0 })} of their training score.`
    : "";
  return difference < 0
    ? `Out of sample, ${subject} was ${change} lower than in training.${kept}`
    : `Out of sample, ${subject} was ${change} higher than in training.`;
}

// --- Cost sensitivity results ---

export interface CostRow extends RunFigures {
  id: string;
  slippageBasisPoints: number;
}

export function buildCostRows(response: Pick<StrategyBuilderCostSensitivityResponse, "runs">): CostRow[] {
  return (response.runs ?? []).map((entry, index) => ({
    ...readRunFigures(entry.run),
    id: `level-${index}`,
    slippageBasisPoints: entry.slippageBasisPoints
  }));
}

export interface CostChartModel {
  /** What the line shows: rule contribution, or net P&L for a definition with no trade rules. */
  seriesLabel: string;
  points: number[];
  labels: string[];
  description: string;
  accessibleData: ChartAccessibleData;
}

/** Null when fewer than two levels produced a figure to draw. */
export function buildCostChart(rows: readonly CostRow[]): CostChartModel | null {
  const completed = rows.filter((row) => row.error === null);
  const byRules = completed.length > 0 && completed.every((row) => isFiniteNumber(row.ruleContribution));
  const seriesLabel = byRules ? "Rule contribution" : "Net P&L";
  const drawn = completed
    .map((row) => ({ level: row.slippageBasisPoints, value: byRules ? row.ruleContribution : row.netPnl }))
    .filter((point): point is { level: number; value: number } => isFiniteNumber(point.value));
  if (drawn.length < 2) return null;
  const first = drawn[0]!;
  const last = drawn[drawn.length - 1]!;
  return {
    seriesLabel,
    points: drawn.map((point) => point.value),
    labels: drawn.map((point) => formatBasisPoints(point.level)),
    description: `${seriesLabel} from ${formatAmount(first.value)} at ${formatBasisPoints(first.level)} to ${formatAmount(last.value)} at ${formatBasisPoints(last.level)}.`,
    accessibleData: {
      caption: `${seriesLabel} by slippage level`,
      columns: ["Slippage", seriesLabel],
      rows: drawn.map((point) => [formatBasisPoints(point.level), formatAmount(point.value)])
    }
  };
}
