// Strategy run comparison (UX Phase E). Split out of strategy-screen.view-model.ts as it was touched:
// the selection rule for compare and diff, and the overlay model for the selected runs' equity and
// drawdown. Pure functions only; the view model owns state and requests.
import { buildStrategyEquityPathCompareItem } from "./strategy-screen.equity-paths.view-model";
import { parseExactDecimal } from "@/lib/exact-decimal";
import type { ChartAccessibleData } from "@/components/charts/chart-a11y";
import { formatText } from "@/screens/strategy-screen.formatters";
import type { StrategyCommand, StrategyCommandState } from "@/screens/strategy-screen.view-model";
import type { PromoteState } from "@/screens/strategy-screen.promotion-review";
import type { EquityCurvePoint, RunComparisonRow, StrategyRunRecord } from "@/types";

/** Compare holds at most this many runs. Diff stays two-run. */
export const RUN_COMPARE_MAX = 4;

/**
 * Adds or removes a run from the comparison selection. A run past the limit is refused, not swapped
 * in for the oldest: the selection only changes when the operator removes a run.
 */
export function toggleRunSelection(currentIds: readonly string[], runId: string, max = RUN_COMPARE_MAX): string[] {
  if (currentIds.includes(runId)) return currentIds.filter((id) => id !== runId);
  if (currentIds.length >= max) return [...currentIds];
  return [...currentIds, runId];
}

/** The message shown when a run is refused because the selection is full; null when it fits. */
export function describeRunSelectionRefusal(currentIds: readonly string[], runId: string, runLabel: string, max = RUN_COMPARE_MAX): string | null {
  if (currentIds.includes(runId) || currentIds.length < max) return null;
  return `Compare holds ${max} runs. Remove one from the selection to add ${runLabel}.`;
}

/** One selected run's loaded equity curve, or the reason it could not be loaded. */
export interface RunCurveInput {
  initialEquityValue?: import("@/types").EquityCurveSummary["initialEquityValue"];
  runId: string;
  label: string;
  points: readonly EquityCurvePoint[] | null;
  error: string | null;
  comparison?: RunComparisonRow;
}

export interface RunComparisonSeries {
  runId: string;
  label: string;
  points: number[];
  slot: number;
}

export interface WindowPoint {
  observed: string;
  index: number;
  drawdown: number;
  peakIndex: number;
}

export interface WindowPath {
  runId: string;
  label: string;
  comparison?: RunComparisonRow;
  values: WindowPoint[];
  carries: number;
  decline: { peak: number; trough: number; recovery: number | null } | null;
}

export interface RunComparisonOverlay {
  /** All alignment dates. Plot indices and episode indices refer to this axis. */
  days: string[];
  paths: WindowPath[];
  plotted: number[];
  labels: string[];
  equity: RunComparisonSeries[];
  drawdown: RunComparisonSeries[];
  window: { start: string; end: string };
  omitted: string[];
  equityTable: ChartAccessibleData;
  drawdownTable: ChartAccessibleData;
}

export const RUN_OVERLAY_MAX_POINTS = 120;

interface Observation { day: string; equity: number }

function readCurve(input: RunCurveInput): Observation[] | string {
  if (input.error === "identity") return "curve identity mismatch";
  if (input.error === "denied") return "access denied";
  if (input.error) return "equity curve unavailable";
  if (!input.points || input.points.length < 2) return "fewer than two equity points";

  // DateOnly on the wire. Accept legacy midnight timestamps without shifting calendar days.
  const points: Observation[] = [];
  for (const point of input.points) {
    const date = point?.date;
    if (typeof date !== "string" || !/^\d{4}-\d{2}-\d{2}(?:T00:00:00(?:\.0+)?Z)?$/.test(date)
      || !Number.isFinite(Date.parse(date)) || new Date(date).toISOString().slice(0, 10) !== date.slice(0, 10)) {
      return "invalid observation date";
    }
    if (!Number.isFinite(point.totalEquity)) return "missing or invalid equity";
    points.push({ day: date.slice(0, 10), equity: point.totalEquity });
  }
  points.sort((a, b) => a.day < b.day ? -1 : a.day > b.day ? 1 : 0);
  if (points.some((point, i) => point.day === points[i - 1]?.day)) return "duplicate observation date";
  return points;
}

function openingIndex(points: Observation[], start: string) {
  let i = 0;
  while (i + 1 < points.length && points[i + 1]!.day <= start) i++;
  return i;
}

// Compare ratios using the decimal representations available from the JSON client.
// Rounding two ratios separately can move a tied loss to a later, unrecovered episode.
function isDeeper(equity: number, peak: number, worstEquity: number, worstPeak: number) {
  if (peak === worstPeak) return equity < worstEquity;
  const a = parseExactDecimal(equity)!;
  const b = parseExactDecimal(peak)!;
  const c = parseExactDecimal(worstEquity)!;
  const d = parseExactDecimal(worstPeak)!;
  const left = (a.negative ? -a.units : a.units) * d.units * 10n ** BigInt(c.scale + b.scale);
  const right = (c.negative ? -c.units : c.units) * b.units * 10n ** BigInt(a.scale + d.scale);
  return left < right;
}

// Compare only within a run. Cash and the service's whole-run drawdown are different measures.
function align(input: RunCurveInput, points: Observation[], days: string[]): WindowPath {
  let cursor = openingIndex(points, days[0]!);
  const base = points[cursor]!.equity;
  let peak = base;
  let peakIndex = 0;
  let trough = 0;
  let worstEquity = base;
  let worstPeak = base;
  let carries = 0;
  const values = days.map((day, i) => {
    if (cursor + 1 < points.length && points[cursor + 1]!.day === day) cursor++;
    const { day: observed, equity } = points[cursor]!;
    if (observed !== day) carries++;
    // Keep the last actual high before the first deepest decline. A carry cannot reset it.
    if (observed === day && equity >= peak) {
      peak = equity;
      peakIndex = i;
    }
    const drawdown = ((equity - peak) / peak) * 100;
    if (observed === day && equity < peak && isDeeper(equity, peak, worstEquity, worstPeak)) {
      worstEquity = equity;
      worstPeak = peak;
      trough = i;
    }
    return { observed, index: (equity / base) * 100, drawdown, peakIndex };
  });
  const recovery = values.findIndex((value, i) => i > trough && value.drawdown === 0);
  return {
    runId: input.runId, label: input.label, comparison: input.comparison, values, carries,
    decline: trough === 0 ? null : { peak: values[trough]!.peakIndex, trough, recovery: recovery < 0 ? null : recovery }
  };
}

/** Preserve both ends, index extrema and the worst episode of each of at most four runs. */
function plotIndices(days: string[], paths: WindowPath[]) {
  const indices = days.map((_, i) => i);
  if (days.length <= RUN_OVERLAY_MAX_POINTS) return indices;
  const keep = new Set([0, days.length - 1]);
  for (const { values, decline } of paths) {
    let low = 0;
    let high = 0;
    values.forEach((v, i) => {
      if (v.index < values[low]!.index) low = i;
      if (v.index > values[high]!.index) high = i;
    });
    keep.add(low).add(high);
    if (decline) {
      keep.add(decline.peak).add(decline.trough);
      if (decline.recovery !== null) keep.add(decline.recovery);
    }
  }
  const rest = indices.filter((i) => !keep.has(i));
  const slots = RUN_OVERLAY_MAX_POINTS - keep.size;
  for (let i = 0; i < slots; i++) keep.add(rest[Math.floor((i + 0.5) * rest.length / slots)]!);
  return [...keep].sort((a, b) => a - b);
}

export function buildRunComparisonOverlay(inputs: readonly RunCurveInput[]): RunComparisonOverlay | { unavailable: string; omitted: string[] } {
  const omitted: string[] = [];
  let runs = inputs.flatMap((input) => {
    const points = readCurve(input);
    if (typeof points !== "string") return [{ input, points }];
    omitted.push(`${input.label}: ${points}`);
    return [];
  });

  const bounds = () => ({
    start: runs.map(({ points }) => points[0]!.day).sort().at(-1)!,
    end: runs.map(({ points }) => points.at(-1)!.day).sort()[0]!
  });
  // A rejected short series must not continue to constrain the usable window.
  while (runs.length >= 2) {
    const { start, end } = bounds();
    if (start > end) return { unavailable: "The selected runs share no dates, so their curves cannot be overlaid.", omitted };
    const eligible = runs.filter(({ input, points }) => {
      const opening = openingIndex(points, start);
      if (start < end && points[opening]!.day < start && points[opening + 1]!.day > end) {
        omitted.push(`${input.label}: no observations inside the shared window`);
        return false;
      }
      if (points[opening]!.equity > 0) return true;
      omitted.push(`${input.label}: equity at the window start is not positive`);
      return false;
    });
    if (eligible.length === runs.length) break;
    runs = eligible;
  }
  if (runs.length < 2) return { unavailable: "Select at least two runs with retained equity curves to overlay them.", omitted };
  const { start, end } = bounds();
  if (start === end) return { unavailable: "Only one shared date. Comparing changes requires at least two dates.", omitted };

  const days = [...new Set(runs.flatMap(({ points }) => points.map((point) => point.day)))].filter((day) => day >= start && day <= end).sort();
  const paths = runs.map(({ input, points }) => align(input, points, days));
  const plotted = plotIndices(days, paths);
  const labels = plotted.map((i) => days[i]!);
  const series = (field: "index" | "drawdown") => paths.map(({ runId, label, values }) => ({
    runId, label, slot: inputs.findIndex((input) => input.runId === runId), points: plotted.map((i) => values[i]![field])
  }));
  const equity = series("index");
  const drawdown = series("drawdown");
  const table = (entries: RunComparisonSeries[], caption: string): ChartAccessibleData => ({
    caption,
    columns: ["Date", ...entries.map((entry) => entry.label)],
    rows: labels.map((day, i) => [day, ...entries.map((entry, j) => {
      const observed = paths[j]!.values[plotted[i]!]!.observed;
      const value = Math.round(entry.points[i]! * 10000) / 10000;
      return observed === day ? value : `${value} carried from ${observed}`;
    })])
  });
  return {
    days, paths, plotted, labels, equity, drawdown, window: { start, end }, omitted,
    equityTable: table(equity, `Plotted equity rebased to 100 on ${start}, ${start} to ${end}`),
    drawdownTable: table(drawdown, `Plotted drawdown from each run's peak within ${start} to ${end}, percent`)
  };
}

/** Comparison controls can name an older run without fabricating a promotable library record. */
export function comparisonItems(ids: readonly string[], selectedRuns: StrategyRunRecord[], rows: RunComparisonRow[]) {
  return ids.map((id) => {
    const run = selectedRuns.find((item) => item.id === id);
    if (run) {
      return { id, strategyName: run.strategyName, title: buildStrategyEquityPathCompareItem(run, selectedRuns).title };
    }
    const name = rows.find((row) => row.runId === id)?.strategyName?.trim();
    const title = name ? `${name} (${id})` : id;
    return { id, strategyName: title, title };
  });
}

/** The selection as the controls name it, e.g. "A vs B vs C". */
export function buildSelectionText(selectedRuns: Pick<StrategyRunRecord, "strategyName">[]): string {
  if (selectedRuns.length === 0) {
    return "No runs selected";
  }

  if (selectedRuns.length === 1) {
    return `Selected ${selectedRuns[0].strategyName}`;
  }

  return selectedRuns.map((run) => run.strategyName).join(" vs ");
}

/** Compare, diff, promote and history command states for the current selection. */
export function buildStrategyCommandStates({
  selectedRuns,
  hasTwoRuns,
  hasOneBacktestRun,
  busy,
  activeCommand,
  promoteState,
  promoteBusy
}: {
  selectedRuns: Pick<StrategyRunRecord, "strategyName">[];
  hasTwoRuns: boolean;
  hasOneBacktestRun: boolean;
  busy: boolean;
  activeCommand: StrategyCommand | null;
  promoteState: PromoteState;
  promoteBusy: boolean;
}): {
  promotionHistory: StrategyCommandState;
  compare: StrategyCommandState;
  diff: StrategyCommandState;
  promote: StrategyCommandState;
} {
  const pairLabel = selectedRuns.length === 2
    ? `${formatText(selectedRuns[0].strategyName)} and ${formatText(selectedRuns[1].strategyName)}`
    : null;
  const compareCount = selectedRuns.length;
  const canCompareSelection = compareCount >= 2 && compareCount <= RUN_COMPARE_MAX;
  const compareNames = canCompareSelection ? selectedRuns.map((run) => formatText(run.strategyName)).join(", ") : null;
  const compareDisabledReason = busy
    ? "Wait for the current Strategy command to finish."
    : canCompareSelection
      ? null
      : `Select two to ${RUN_COMPARE_MAX} runs before comparing. ${compareCount} selected.`;
  const compareLabel = canCompareSelection ? `Compare ${compareCount} runs` : "Compare candidates";
  const selectedRun = selectedRuns[0] ?? null;
  const pairDisabledReason = busy
    ? "Wait for the current Strategy command to finish."
    : hasTwoRuns
      ? null
      : `Select exactly two runs before using this command. ${selectedRuns.length} selected.`;
  const promoteLabel = promoteState === "evaluating"
    ? "Evaluating..."
    : promoteState === "approving"
      ? "Approving promotion..."
      : promoteState === "done"
        ? "Promotion approved"
        : "Review for paper";
  const promoteDisabledReason = busy
    ? "Wait for the current Strategy command to finish."
    : promoteBusy
      ? "Paper-promotion workflow is already running."
      : promoteState === "done"
        ? "A durable Paper promotion was already approved for this run."
        : hasOneBacktestRun
          ? null
          : selectedRuns.length === 1
            ? "Select one completed backtest run before promoting to paper."
            : `Select one completed backtest run before promoting to paper. ${selectedRuns.length} selected.`;

  return {
    promotionHistory: {
      label: activeCommand === "history" ? "Loading history..." : "Promotion history",
      ariaLabel: activeCommand === "history" ? "Promotion history: loading" : "Promotion history",
      disabled: busy,
      disabledReason: busy ? "Wait for the current Strategy command to finish." : null,
      busy: activeCommand === "history"
    },
    compare: {
      label: activeCommand === "compare" ? "Comparing..." : compareLabel,
      ariaLabel: activeCommand === "compare"
        ? `Comparing selected runs: ${compareNames ?? "current selection"}`
        : compareNames
          ? `${compareLabel}: ${compareNames}`
          : `${compareLabel} unavailable`,
      disabled: !canCompareSelection || busy,
      disabledReason: compareDisabledReason,
      busy: activeCommand === "compare"
    },
    diff: {
      label: activeCommand === "diff" ? "Diffing..." : "Inspect differences",
      ariaLabel: activeCommand === "diff"
        ? `Diffing selected runs: ${pairLabel ?? "current selection"}`
        : pairLabel
          ? `Inspect differences: ${pairLabel}`
          : "Inspect differences unavailable",
      disabled: !hasTwoRuns || busy,
      disabledReason: pairDisabledReason,
      busy: activeCommand === "diff"
    },
    promote: {
      label: promoteLabel,
      ariaLabel: selectedRun
        ? `${promoteLabel}: evaluate ${formatText(selectedRun.strategyName)} for paper trading`
        : `${promoteLabel} unavailable`,
      disabled: !hasOneBacktestRun || busy || promoteBusy || promoteState === "done",
      disabledReason: promoteDisabledReason,
      busy: promoteBusy
    }
  };
}

/** Query key for a linked comparison: `/strategy/promotions?compare=run-a,run-b`. */
export const LINKED_COMPARISON_QUERY_KEY = "compare";

export function parseLinkedComparisonRunIds(
  runIds: readonly string[]
): { ok: true; runIds: string[] } | { ok: false; message: string } {
  const unique = Array.from(new Set(runIds.map((id) => id.trim()).filter(Boolean)));
  if (unique.length < 2 || unique.length > RUN_COMPARE_MAX) {
    return { ok: false, message: `A comparison link must name two to ${RUN_COMPARE_MAX} different runs.` };
  }
  return { ok: true, runIds: unique };
}

/** Selection notice for a linked comparison, naming how many runs are outside the recent library. */
export function describeLinkedComparison(runIds: readonly string[], libraryRunIds: readonly string[]): string {
  const outside = runIds.filter((id) => !libraryRunIds.includes(id)).length;
  return outside > 0
    ? `Comparing ${runIds.length} runs from a link. ${outside} of them ${outside === 1 ? "is" : "are"} not among the recent runs listed here.`
    : `Comparing ${runIds.length} runs from a link.`;
}

export function buildComparisonEvidenceText(row: RunComparisonRow): string {
  const ledgerText = row.hasLedger ? "Ledger linked" : "Ledger missing";
  const auditText = row.hasAuditTrail ? "Audit linked" : "Audit missing";
  return `${ledgerText}; ${auditText}`;
}

export function formatArtifactCompleteness(completeness: RunComparisonRow["artifactCompleteness"]): string {
  if (!completeness) {
    return "Artifact completeness unavailable";
  }

  const ready = [
    completeness.hasPortfolio ? "portfolio" : null,
    completeness.hasLedger ? "ledger" : null,
    completeness.hasCashFlow ? "cash-flow" : null,
    completeness.hasFills ? "fills" : null,
    completeness.hasAuditTrail ? "audit" : null
  ].filter(Boolean);
  const missing = [
    completeness.hasPortfolio ? null : "portfolio",
    completeness.hasLedger ? null : "ledger",
    completeness.hasCashFlow ? null : "cash-flow",
    completeness.hasFills ? null : "fills",
    completeness.hasAuditTrail ? null : "audit"
  ].filter(Boolean);

  return `Ready ${ready.length}/5 (${ready.join(", ") || "none"}); missing ${missing.join(", ") || "none"}`;
}

const COMPATIBILITY_LEVELS: Record<string, string> = {
  Compatible: "Same basis",
  CrossStrategy: "Different strategies",
  CrossEngine: "Different engines",
  DifferentBasis: "Different dates, instruments, capital, data, currency, costs or fills",
  EvidenceLimited: "Limited evidence",
  NotEstablished: "Not established"
};

/** A run diff's compatibility in words. A level this client does not know is shown as sent; none at all is not established. */
export function describeCompatibilityLevel(level: string | null | undefined): string {
  const value = level?.trim();
  return value ? COMPATIBILITY_LEVELS[value] ?? value : COMPATIBILITY_LEVELS.NotEstablished!;
}

export function formatCompatibilityWarnings(warnings: string[] | null | undefined): string {
  return warnings && warnings.length > 0
    ? warnings.join(" | ")
    : "No compatibility warnings";
}
