import type { ChartAccessibleData } from "@/components/charts/chart-a11y";
import type { TimeSeriesLine } from "@/components/charts/TimeSeriesChart";
import type { DesignSystemSeverity } from "@/design-system/status";
import { formatCount, formatNumber, formatRatioAsPercent, VALUE_STATE_LABELS } from "@/lib/format";
import type {
  BehaviourQuantiles,
  ExpectedBehaviourEnvelope,
  ExpectedBehaviourMeasureReading,
  StrategyRunExpectedBehaviour
} from "@/types/strategy-governance-evidence";

type MeasureUnit = "bps" | "fraction" | "hours";

const MEASURES: Record<string, { label: string; unit: MeasureUnit; sample: string }> = {
  "trade-return-bps": { label: "Return per trade", unit: "bps", sample: "trades" },
  "hit-rate": { label: "Hit rate", unit: "fraction", sample: "trades" },
  "mean-holding-period-hours": { label: "Mean holding period", unit: "hours", sample: "trades" },
  "daily-return-bps": { label: "Daily return", unit: "bps", sample: "days" },
  "mean-daily-turnover": { label: "Mean daily turnover", unit: "fraction", sample: "days" },
  "commission-cost-bps": { label: "Commission cost", unit: "bps", sample: "fills" }
};

const BANDS: Record<string, string> = {
  "below-p5": "Below the 5th percentile",
  "p5-p25": "5th to 25th percentile",
  "p25-p75": "25th to 75th percentile",
  "p75-p95": "75th to 95th percentile",
  "above-p95": "Above the 95th percentile"
};

const BASES: Record<string, string> = {
  "walk-forward-out-of-sample": "Out-of-sample walk-forward test windows",
  "in-sample-backtest": "In-sample backtest (the figures were seen when the strategy was chosen)",
  "detail-not-retained": "Summary figures only (no distributions were recorded)"
};

/** How a measure's reading shows. Placement is descriptive only, so no reading is "ready" or "blocked". */
const READINGS: Record<string, { label: string; severity: DesignSystemSeverity }> = {
  placed: { label: "Placed", severity: "info" },
  "insufficient-sample": { label: "Insufficient sample", severity: "review" },
  unavailable: { label: "Not available", severity: "info" }
};

export function expectedBehaviourReading(status: string): { label: string; severity: DesignSystemSeverity } {
  return READINGS[status] ?? { label: status, severity: "info" };
}

export function expectedBehaviourBasisLabel(basis: string): string {
  return BASES[basis] ?? basis;
}

export function formatEnvelopeValue(value: number | null | undefined, unit: MeasureUnit): string {
  if (value === null || value === undefined || !Number.isFinite(value)) return VALUE_STATE_LABELS.unavailable;
  if (unit === "fraction") return formatRatioAsPercent(value, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
  if (unit === "hours") return `${formatNumber(value, { maximumFractionDigits: 1 })} h`;
  return `${formatNumber(value, { maximumFractionDigits: 1 })} bps`;
}

function formatQuantiles(quantiles: BehaviourQuantiles | null | undefined, unit: MeasureUnit): string {
  if (!quantiles) return VALUE_STATE_LABELS.unavailable;
  return [quantiles.p5, quantiles.p25, quantiles.p50, quantiles.p75, quantiles.p95]
    .map((value) => formatEnvelopeValue(value, unit)).join(" · ");
}

export interface ExpectedBehaviourRow {
  id: string;
  label: string;
  realized: string;
  envelope: string;
  sample: string;
  reading: { label: string; severity: DesignSystemSeverity };
  placement: string;
  detail: string;
}

/**
 * One row per measure. A distribution measure shows its realized median and the envelope's five
 * percentiles; a single figure shows the envelope figure. Only a placed reading says where the
 * realized figure falls; an insufficient sample places nothing and says so.
 */
export function buildExpectedBehaviourRows(measures: readonly ExpectedBehaviourMeasureReading[]): ExpectedBehaviourRow[] {
  return measures.map((measure) => {
    const known = MEASURES[measure.measure] ?? { label: measure.measure, unit: "bps" as const, sample: "observations" };
    const placed = measure.status === "placed";
    const beyond = placed && measure.envelope && measure.realizedBelowP5Fraction != null && measure.realizedAboveP95Fraction != null
      ? `${formatRatioAsPercent(measure.realizedBelowP5Fraction, { maximumFractionDigits: 0 })} of realized ${known.sample} below the 5th, ${formatRatioAsPercent(measure.realizedAboveP95Fraction, { maximumFractionDigits: 0 })} above the 95th.`
      : "";
    return {
      id: measure.measure,
      label: known.label,
      realized: measure.envelope
        ? `Median ${formatEnvelopeValue(measure.realized, known.unit)}`
        : formatEnvelopeValue(measure.realized, known.unit),
      envelope: measure.envelope
        ? formatQuantiles(measure.envelope, known.unit)
        : formatEnvelopeValue(measure.expected, known.unit),
      sample: `${formatCount(measure.realizedSampleSize)} realized / ${formatCount(measure.envelopeSampleSize)} envelope ${known.sample}`,
      reading: expectedBehaviourReading(measure.status),
      placement: placed && measure.band ? BANDS[measure.band] ?? measure.band : placed ? "Side by side; no band applies" : "Not placed",
      detail: [measure.detail, beyond].filter(Boolean).join(" ")
    };
  });
}

/** What was recorded at promotion, in one line. */
export function describeEnvelope(envelope: ExpectedBehaviourEnvelope): string {
  return `${expectedBehaviourBasisLabel(envelope.basis)}: ${formatCount(envelope.tradeCount)} closed trades and ${formatCount(envelope.dayCount)} day-end observations from ${formatCount(envelope.sourceRunIds.length)} run(s); ${formatNumber(envelope.slippageAssumptionBps, { maximumFractionDigits: 1 })} bps slippage assumed.`;
}

export const EXPECTED_BEHAVIOUR_FAN_METHOD =
  "The envelope records the spread of daily returns, not a path. The bands spread its daily percentiles over elapsed days " +
  "in compounded (log) terms: the median compounds with the number of days and each band's distance from it grows with the " +
  "square root of that number, as if days were independent and alike. Both the bands and the realized path are equity " +
  "changes, so cash moved in or out of the run shows in them as it does in the daily returns. They show where the research's " +
  "daily behaviour would put a cumulative path; they are not a confidence interval or a test, and a path outside them is not " +
  "a statistical finding.";

export type ExpectedBehaviourFanState =
  | {
    state: "ready";
    labels: string[];
    series: TimeSeriesLine[];
    accessibleData: ChartAccessibleData;
    description: string;
    notes: string[];
  }
  | { state: "insufficient-sample"; reason: string }
  | { state: "unavailable"; reason: string };

const FAN_LINES: Array<{ key: keyof BehaviourQuantiles; label: string; color: string }> = [
  { key: "p95", label: "Envelope 95th percentile", color: "var(--chart-axis)" },
  { key: "p75", label: "Envelope 75th percentile", color: "var(--chart-series-3)" },
  { key: "p50", label: "Envelope median", color: "var(--chart-bench)" },
  { key: "p25", label: "Envelope 25th percentile", color: "var(--chart-series-3)" },
  { key: "p5", label: "Envelope 5th percentile", color: "var(--chart-axis)" }
];

/** A daily return in basis points as a log return; a loss of the whole equity or more is held just above it. */
function logReturn(bps: number): number {
  return Math.log1p(Math.max(bps, -9_999) / 10_000);
}

/**
 * The band value after `days` day-on-day observations, in basis points of starting equity. The
 * spread is taken in log returns and converted back, so it compounds as the realized equity path
 * does: a path that earns the median daily return every day stays on the median line.
 */
export function fanValue(quantiles: BehaviourQuantiles, key: keyof BehaviourQuantiles, days: number): number {
  if (days <= 0) return 0;
  const median = logReturn(quantiles.p50);
  return Math.expm1(days * median + Math.sqrt(days) * (logReturn(quantiles[key]) - median)) * 10_000;
}

/**
 * The realized cumulative path drawn against the envelope's daily spread. Nothing is drawn from
 * an envelope whose daily sample is below the comparison minimum: a spread of a handful of days
 * would look as certain as one of hundreds.
 */
export function buildExpectedBehaviourFan(reading: StrategyRunExpectedBehaviour): ExpectedBehaviourFanState {
  const envelope = reading.envelope;
  const comparison = reading.comparison;
  if (reading.status !== "compared" || !envelope || !comparison) {
    return { state: "unavailable", reason: reading.detail };
  }
  const quantiles = envelope.dailyReturnBps;
  if (!quantiles) {
    return { state: "unavailable", reason: "The envelope recorded no daily returns, so there is no spread to draw a path against." };
  }
  if (envelope.dayCount < comparison.minimumDays) {
    return {
      state: "insufficient-sample",
      reason: `Insufficient sample: the envelope recorded ${formatCount(envelope.dayCount)} day-end observations; at least ${formatCount(comparison.minimumDays)} are needed before a spread is drawn.`
    };
  }
  const days = reading.realizedPath?.days ?? [];
  if (days.length < 2) {
    return { state: "unavailable", reason: "The run has fewer than two retained day-ends, so there is no realized path to draw yet." };
  }

  const labels = days.map((day) => day.date);
  const series: TimeSeriesLine[] = [
    ...FAN_LINES.map((line) => ({
      label: line.label,
      color: line.color,
      dashed: true,
      points: days.map((day, index) => ({ index, value: fanValue(quantiles, line.key, day.dayIndex) }))
    })),
    {
      label: "Realized",
      color: "var(--chart-equity)",
      points: days.map((day, index) => ({ index, value: day.cumulativeReturnBps }))
    }
  ];
  const last = days[days.length - 1]!;
  const realizedDays = reading.realizedPath!.dayCount - 1;
  const notes: string[] = [];
  if (realizedDays < comparison.minimumDays) {
    notes.push(`Insufficient realized sample: ${formatCount(realizedDays)} day-on-day observations; at least ${formatCount(comparison.minimumDays)} are needed before the daily figures are placed. The path is shown, not placed.`);
  }
  if (reading.realizedPath!.thinned) {
    notes.push(`The path is thinned to ${formatCount(days.length)} of ${formatCount(reading.realizedPath!.dayCount)} day-ends, keeping the first and last.`);
  }
  if (envelope.isInSample) {
    notes.push("The envelope is in-sample: its figures were seen when the strategy was chosen.");
  }
  const bps = (value: number) => `${formatNumber(value, { maximumFractionDigits: 0 })} bps`;
  return {
    state: "ready",
    labels,
    series,
    notes,
    description: `${formatCount(days.length)} day-ends from ${labels[0]} to ${last.date}. The realized path ends at ${bps(last.cumulativeReturnBps)} after ${formatCount(last.dayIndex)} days; the envelope's 5th to 95th percentile spread for that many days is ${bps(fanValue(quantiles, "p5", last.dayIndex))} to ${bps(fanValue(quantiles, "p95", last.dayIndex))}.`,
    accessibleData: {
      caption: "Realized cumulative return against the envelope spread, basis points of first day-end equity, cash moved in or out included",
      columns: ["Date", "Realized", "5th", "25th", "Median", "75th", "95th"],
      rows: days.map((day) => [
        day.date,
        bps(day.cumulativeReturnBps),
        ...(["p5", "p25", "p50", "p75", "p95"] as const).map((key) => bps(fanValue(quantiles, key, day.dayIndex)))
      ])
    }
  };
}
