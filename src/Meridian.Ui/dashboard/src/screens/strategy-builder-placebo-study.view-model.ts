// Decisions for the placebo study: its two inputs, and the words and figures that say how the
// run's entry dates compare with random ones. Every statement is a figure from the response; the
// reading is the service's, never recomputed here.
import type { ChartAccessibleData, HistogramBin } from "@/components/charts";
import { formatCount, formatDecimal, formatRatioAsPercent } from "@/lib/format";
import type { StrategyBuilderPlaceboReading, StrategyBuilderPlaceboResponse, StrategyBuilderPlaceboResult } from "@/types";
import { NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";

export const MIN_PLACEBO_DRAWS = 100;
export const MAX_PLACEBO_DRAWS = 5_000;
export const DEFAULT_PLACEBO_DRAWS = "1000";
export const DEFAULT_PLACEBO_SEED = "20261220";

const MAX_SEED = 2_147_483_647;
const MIN_SEED = -2_147_483_648;

export interface WholeNumberPlan {
  /** The number to send; null while the text is not usable. */
  value: number | null;
  error: string | null;
}

function parseWholeNumber(text: string): number | null {
  const trimmed = text.trim();
  return /^[+-]?\d+$/.test(trimmed) ? Number(trimmed) : null;
}

export function parsePlaceboDraws(text: string): WholeNumberPlan {
  const value = parseWholeNumber(text);
  if (value === null || value < MIN_PLACEBO_DRAWS || value > MAX_PLACEBO_DRAWS) {
    return { value: null, error: `Enter a whole number of draws between ${MIN_PLACEBO_DRAWS} and ${formatCount(MAX_PLACEBO_DRAWS)}.` };
  }
  return { value, error: null };
}

export function parsePlaceboSeed(text: string): WholeNumberPlan {
  const value = parseWholeNumber(text);
  if (value === null || value < MIN_SEED || value > MAX_SEED) {
    return { value: null, error: "Enter the seed as a whole number that fits in 32 bits." };
  }
  return { value, error: null };
}

/** A return per trade as a signed percentage to two places, e.g. "+0.42%". */
export function formatPlaceboReturn(value: number | null | undefined): string {
  return formatRatioAsPercent(value, { signed: true, minimumFractionDigits: 2, maximumFractionDigits: 2, fallback: NOT_AVAILABLE });
}

/** A p-value to four places. It is never shown as zero: the service's add-one correction keeps it above. */
export function formatPValue(value: number | null | undefined): string {
  return formatDecimal(value, 4, { fallback: NOT_AVAILABLE });
}

/** The smallest p-value this many draws can give, in words. */
export function pValueFloorNote(draws: number): string {
  return `With ${formatCount(draws)} draws it cannot be lower than 1 in ${formatCount(draws + 1)} (${formatPValue(1 / (draws + 1))}).`;
}

export interface PlaceboHeadline {
  tone: "info" | "success" | "warning";
  title: string;
  text: string;
}

const READING_TITLES: Record<StrategyBuilderPlaceboReading, Pick<PlaceboHeadline, "tone" | "title">> = {
  BeatsRandomTiming: { tone: "success", title: "In this sample, the entry dates did better than random ones" },
  Inconclusive: { tone: "info", title: "The entry dates cannot be told apart from random ones" },
  WorseThanRandomTiming: { tone: "warning", title: "In this sample, the entry dates did worse than random ones" }
};

/** The study in one statement; null when it did not run. */
export function placeboHeadline(response: StrategyBuilderPlaceboResponse): PlaceboHeadline | null {
  const result = response.result;
  if (!result) return null;
  return { ...READING_TITLES[result.reading], text: result.reason };
}

export interface PlaceboRow {
  id: string;
  label: string;
  value: string;
  note: string;
}

/** The figures as rows of a two-column table, in reading order. */
export function buildPlaceboRows(result: StrategyBuilderPlaceboResult): PlaceboRow[] {
  return [
    {
      id: "actual", label: "Actual mean return per trade", value: formatPlaceboReturn(result.actualMeanReturn),
      note: "Close to close over the sessions each trade was held, starting the session after its entry decision, before costs."
    },
    {
      id: "placebo", label: "Random-timing mean return per trade", value: formatPlaceboReturn(result.placeboMeanReturn),
      note: `Mean of ${formatCount(result.draws)} draws. It carries whatever the instruments earned by drifting.`
    },
    {
      id: "range", label: "Random-timing 5th to 95th percentile",
      value: `${formatPlaceboReturn(result.placeboP05)} to ${formatPlaceboReturn(result.placeboP95)}`,
      note: `Nearest rank; the median is ${formatPlaceboReturn(result.placeboMedian)} and the standard deviation ${formatRatioAsPercent(result.placeboStandardDeviation, { minimumFractionDigits: 2, maximumFractionDigits: 2 })}.`
    },
    {
      id: "timing", label: "Timing contribution", value: formatPlaceboReturn(result.timingContribution),
      note: "Actual less the random-timing mean: what is left after drift."
    },
    {
      id: "pValue", label: "p-value (one-sided)", value: formatPValue(result.pValue),
      note: `${formatCount(result.drawsAtOrAboveActual)} of ${formatCount(result.draws)} draws did at least as well. ${pValueFloorNote(result.draws)}`
    },
    {
      id: "trades", label: "Trades compared", value: formatCount(result.tradesCompared),
      note: result.excludedTrades > 0
        ? `${formatCount(result.excludedTrades)} closed ${result.excludedTrades === 1 ? "trade was" : "trades were"} left out because ${result.excludedTrades === 1 ? "it" : "they"} could not be priced close to close. ${result.excludedTrades === 1 ? "It is" : "They are"} not counted as a zero return.`
        : `No closed trade was left out. Random entries fall on ${formatCount(result.sessions)} sessions.`
    },
    {
      id: "realized", label: "Realized net mean return per trade", value: formatPlaceboReturn(result.realizedNetMeanReturn),
      note: "For reference only: the run's own figure at its fills, after slippage and commission. It is not part of the comparison."
    }
  ];
}

export interface PlaceboHistogramModel {
  bins: HistogramBin[];
  mean: number;
  /** The actual figure as a rule on the chart. */
  reference: { value: number; label: string };
  description: string;
  accessibleData: ChartAccessibleData;
}

/**
 * The draws as chart bins with the actual marked. When the actual lies outside every draw the
 * axis is widened with one empty bin so its rule can still be drawn; null when there are no bins.
 */
export function buildPlaceboHistogram(result: StrategyBuilderPlaceboResult): PlaceboHistogramModel | null {
  const source = result.histogram ?? [];
  if (source.length === 0) return null;
  const bins: HistogramBin[] = source.map((bin) => ({ x0: bin.lower, x1: bin.upper, count: bin.count }));
  const low = bins[0]!.x0;
  const high = bins[bins.length - 1]!.x1;
  const actual = result.actualMeanReturn;
  // A single bin of identical draws has no width; give the axis one so the bar and the rule show.
  const width = Math.max((high - low) / bins.length, Math.abs(actual - result.placeboMeanReturn) * 0.1, 1e-6);
  if (high === low) {
    bins[0] = { x0: low - width, x1: high + width, count: bins[0]!.count };
  }
  if (actual < bins[0]!.x0) bins.unshift({ x0: actual - width, x1: bins[0]!.x0, count: 0 });
  if (actual > bins[bins.length - 1]!.x1) bins.push({ x0: bins[bins.length - 1]!.x1, x1: actual + width, count: 0 });

  const where = result.actualPosition === "AboveRange" ? "above every draw"
    : result.actualPosition === "BelowRange" ? "below every draw"
    : "inside the range of the draws";
  return {
    bins,
    mean: result.placeboMeanReturn,
    reference: { value: actual, label: `Actual ${formatPlaceboReturn(actual)}` },
    description:
      `${formatCount(result.draws)} random-timing draws, from ${formatPlaceboReturn(low)} to ${formatPlaceboReturn(high)} per trade with a mean of `
      + `${formatPlaceboReturn(result.placeboMeanReturn)}. The actual ${formatPlaceboReturn(actual)} lies ${where}.`,
    accessibleData: {
      caption: "Random-timing draws by mean return per trade",
      columns: ["Mean return from", "Up to", "Draws", "Holds the actual"],
      rows: source.map((bin, index) => [
        formatPlaceboReturn(bin.lower), formatPlaceboReturn(bin.upper), formatCount(bin.count), result.actualBin === index ? "Yes" : "No"
      ])
    }
  };
}
