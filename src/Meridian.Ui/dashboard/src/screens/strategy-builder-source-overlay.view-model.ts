// The source comparison's overlay: each source's equity curve on one day axis, with a marker on
// each day one source's run entered a trade the other's did not. Every value is the service's;
// the closes behind a divergence are shown only when the study retained them.
import type { TimeSeriesLine, TimeSeriesMarker } from "@/components/charts";
import { formatDecimal } from "@/lib/format";
import type {
  StrategyBuilderProviderComparison,
  StrategyBuilderProviderDayClose,
  StrategyBuilderProviderDifferenceCause,
  StrategyBuilderProviderSensitivityResponse
} from "@/types";

const SOURCE_COLORS = [
  "var(--chart-series-1)",
  "var(--chart-equity)",
  "var(--chart-warning)",
  "var(--chart-drawdown)",
  "var(--chart-compare-1)",
  "var(--chart-series-2)"
] as const;

const MAX_ACCESSIBLE_ROWS = 60;

/** One trade entered on one source's run only, placed on the overlay's day axis. */
export interface SourceDivergence {
  id: string;
  /**
   * Position on the overlay's day axis: the entry day on the curve of the source that entered, or,
   * when that curve was thinned past it, that curve's nearest earlier drawn day.
   */
  index: number;
  /** True when `index` is the entry day itself. */
  exact: boolean;
  date: string;
  rule: string;
  takenBy: string;
  /** The pair's other source, which did not enter. */
  other: string;
  first: string;
  second: string;
  cause: StrategyBuilderProviderDifferenceCause;
  relativePnl: number | null;
  /** The pair's closes that day; null when the study predates retaining them. */
  closes: StrategyBuilderProviderDayClose[] | null;
}

export interface SourceOverlayPair {
  key: string;
  label: string;
}

export interface SourceOverlayModel {
  labels: string[];
  lines: TimeSeriesLine[];
  markers: TimeSeriesMarker[];
  pairs: SourceOverlayPair[];
  /** The key of the pair whose divergences are marked; null when there is none. */
  selectedPair: string | null;
  /** The selected pair's divergences, earliest first. */
  divergences: SourceDivergence[];
  /** Sources whose curve the service thinned to fit its point budget. */
  sampledSources: string[];
  /** Divergences drawn on an earlier day than their entry day, because that day was thinned away. */
  shiftedMarkers: number;
  description: string;
  accessibleData: { columns: string[]; rows: Array<Array<string | number>> };
}

export const pairKey = (pair: Pick<StrategyBuilderProviderComparison, "first" | "second">) => `${pair.first}\u0000${pair.second}`;

// Of a source's drawn positions (ascending), the last whose label is on or before `date`; the
// first when every one is later. A thinned curve has no value on most axis days, so a marker is
// placed only where its own source's curve is drawn.
function drawnOnOrBefore(drawn: readonly number[], labels: readonly string[], date: string): number {
  let low = 0;
  let high = drawn.length - 1;
  let found = drawn[0] ?? 0;
  while (low <= high) {
    const middle = (low + high) >> 1;
    if (labels[drawn[middle]] <= date) {
      found = drawn[middle];
      low = middle + 1;
    } else {
      high = middle - 1;
    }
  }
  return found;
}

/**
 * Null unless at least two source runs carry an equity curve (an older service returns none).
 * `selectedPair` picks the comparison whose divergences are marked; the first pair by default.
 */
export function buildSourceOverlay(
  result: StrategyBuilderProviderSensitivityResponse,
  selectedPair?: string | null
): SourceOverlayModel | null {
  const runs = (result.runs ?? []).filter((run) => run.status === "Ran" && (run.equity?.length ?? 0) > 0);
  if (runs.length < 2) return null;

  const labels = [...new Set(runs.flatMap((run) => run.equity!.map((point) => point.date)))].sort();
  const position = new Map(labels.map((label, index) => [label, index]));
  const bySource = new Map<string, Map<number, number>>();
  const drawnBySource = new Map<string, number[]>();
  const lines: TimeSeriesLine[] = runs.map((run, order) => {
    const values = new Map<number, number>();
    for (const point of run.equity!) values.set(position.get(point.date)!, point.equity);
    bySource.set(run.source, values);
    const points = [...values.entries()].sort((a, b) => a[0] - b[0]).map(([index, value]) => ({ index, value }));
    drawnBySource.set(run.source, points.map((point) => point.index));
    return { label: run.source, color: SOURCE_COLORS[order % SOURCE_COLORS.length], points };
  });
  const colorOf = new Map(lines.map((line) => [line.label, line.color]));

  const comparisons = (result.comparisons ?? []).filter((pair) => bySource.has(pair.first) && bySource.has(pair.second));
  const pairs = comparisons.map((pair) => ({ key: pairKey(pair), label: `${pair.first} against ${pair.second}` }));
  const chosen = comparisons.find((pair) => pairKey(pair) === selectedPair) ?? comparisons[0];

  const divergences: SourceDivergence[] = (chosen?.entryDifferences ?? []).map((difference) => {
    const index = drawnOnOrBefore(drawnBySource.get(difference.takenBy) ?? [], labels, difference.entryDate);
    return {
      id: `${difference.takenBy}|${difference.rule}|${difference.entryDate}`,
      index,
      exact: labels[index] === difference.entryDate,
      date: difference.entryDate,
      rule: difference.rule,
      takenBy: difference.takenBy,
      other: difference.takenBy === chosen!.first ? chosen!.second : chosen!.first,
      first: chosen!.first,
      second: chosen!.second,
      cause: difference.cause,
      relativePnl: difference.relativePnl ?? null,
      closes: difference.closes ?? null
    };
  });

  const markers: TimeSeriesMarker[] = divergences.map((divergence) => ({
    id: divergence.id,
    index: divergence.index,
    value: bySource.get(divergence.takenBy)?.get(divergence.index) ?? null,
    shape: "up",
    color: colorOf.get(divergence.takenBy) ?? SOURCE_COLORS[0],
    title: `${divergence.date}: ${divergence.rule} entered on ${divergence.takenBy} only`
      + (divergence.exact ? "" : `; drawn on ${labels[divergence.index]}, the nearest earlier day on that source's thinned curve`)
  }));

  const sampledSources = runs
    .filter((run) => run.equityDays != null && run.equityDays > run.equity!.length)
    .map((run) => run.source);
  const step = Math.max(1, Math.ceil(labels.length / MAX_ACCESSIBLE_ROWS));
  const rows: Array<Array<string | number>> = [];
  for (let index = 0; index < labels.length; index += step) {
    rows.push([labels[index], ...runs.map((run) => {
      const value = bySource.get(run.source)!.get(index);
      return value === undefined ? "No value" : formatDecimal(value, 2);
    })]);
  }

  const description = `Equity at each day's close on ${runs.map((run) => run.source).join(", ")}, ${labels[0]} to ${labels[labels.length - 1]}.`
    + (chosen ? ` ${divergences.length} marked day(s) where ${chosen.first} and ${chosen.second} entered different trades.` : "");

  return {
    labels,
    lines,
    markers,
    pairs,
    selectedPair: chosen ? pairKey(chosen) : null,
    divergences,
    sampledSources,
    shiftedMarkers: divergences.filter((divergence) => !divergence.exact).length,
    description,
    accessibleData: { columns: ["Date", ...runs.map((run) => run.source)], rows }
  };
}

export interface DayCloseRow {
  id: string;
  instrument: string;
  firstClose: string;
  secondClose: string;
  difference: string;
  disputed: boolean;
}

/** The closes behind one divergence, one row per instrument. */
export function buildDayCloseRows(divergence: SourceDivergence): DayCloseRow[] {
  return (divergence.closes ?? []).map((close) => ({
    id: close.alias,
    instrument: `${close.symbol} (${close.alias})`,
    firstClose: close.firstClose == null ? "No bar" : formatDecimal(close.firstClose, 4),
    secondClose: close.secondClose == null ? "No bar" : formatDecimal(close.secondClose, 4),
    difference: close.differenceBasisPoints == null ? "Not comparable" : `${formatDecimal(close.differenceBasisPoints, 2)} bp`,
    disputed: close.disputed
  }));
}
