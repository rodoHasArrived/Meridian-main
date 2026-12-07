import { formatCurrency, formatDecimal, formatNumber, formatRatioAsPercent, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import type { StrategyRunBehaviourMeasure, StrategyRunBehaviourReading, StrategyRunBehaviourUnit, StrategyRunBehaviourWindow } from "@/types";

const TWO_DECIMALS = { minimumFractionDigits: 2, maximumFractionDigits: 2 } as const;

/** A measure's figure in its own unit. A missing figure reads "Not available", never 0. */
export function formatBehaviourValue(value: number | null | undefined, unit: StrategyRunBehaviourUnit): string {
  if (value == null || !Number.isFinite(value)) return VALUE_STATE_LABELS.unavailable;
  switch (unit) {
    case "fraction": return formatRatioAsPercent(value, TWO_DECIMALS);
    case "fraction-of-capital-per-day": return `${formatRatioAsPercent(value, TWO_DECIMALS)} per day`;
    case "bps": return `${formatDecimal(value, 1)} bps`;
    case "currency": return formatCurrency(value);
    case "per-day": return formatDecimal(value, 2);
    default: return formatNumber(value);
  }
}

/** Observed divided by research, e.g. "1.8x". */
export function formatBehaviourRatio(ratio: number | null | undefined): string {
  return ratio == null || !Number.isFinite(ratio) ? VALUE_STATE_LABELS.unavailable : `${formatNumber(ratio)}x`;
}

/** The observed values read as within range, in the measure's unit. "n/a" when no range applies. */
export function formatBehaviourRange(measure: Pick<StrategyRunBehaviourMeasure, "lowerBound" | "upperBound" | "unit">): string {
  const { lowerBound, upperBound, unit } = measure;
  if (lowerBound != null && upperBound != null) return `${formatBehaviourValue(lowerBound, unit)} to ${formatBehaviourValue(upperBound, unit)}`;
  if (upperBound != null) return `up to ${formatBehaviourValue(upperBound, unit)}`;
  if (lowerBound != null) return `at least ${formatBehaviourValue(lowerBound, unit)}`;
  return VALUE_STATE_LABELS.notApplicable;
}

const READINGS: Record<StrategyRunBehaviourReading, { label: string; severity: "ready" | "review" | "info" }> = {
  "within-range": { label: "Within range", severity: "ready" },
  "above-range": { label: "Above range", severity: "review" },
  "below-range": { label: "Below range", severity: "review" },
  "small-sample": { label: "Too little observed", severity: "info" },
  "not-judged": { label: "Not judged", severity: "info" },
  // placeholder-vocabulary-ignore: label for the server's "unavailable" reading
  unavailable: { label: "Unavailable", severity: "info" }
};

/** The reading as words. An unrecognised reading is shown as not judged, so it is never read as within range. */
export function behaviourReading(reading: string): { label: string; severity: "ready" | "review" | "info" } {
  return READINGS[reading as StrategyRunBehaviourReading] ?? READINGS["not-judged"];
}

/** "Run: 2026-11-02 to 2026-11-20, 15 weekdays, 42 fills". */
export function formatBehaviourWindow(name: string, window: StrategyRunBehaviourWindow): string {
  const fills = window.fillCount == null ? "fill count not available" : pluralizeCount(window.fillCount, "fill");
  return `${name}: ${window.from} to ${window.to}, ${pluralizeCount(window.weekdays, "weekday")}, ${fills}`;
}
