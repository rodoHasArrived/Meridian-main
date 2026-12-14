import { formatCount as formatCountValue, formatDecimal, type SignableNumberFormatOptions, VALUE_STATE_LABELS, isUnavailableLabel } from "@/lib/format";

/** Signed two-decimal percent for `formatRatioAsPercent` (fraction units), e.g. 0.425 -> "+42.50%". */
export const STRATEGY_SIGNED_RETURN: SignableNumberFormatOptions = { signed: true, minimumFractionDigits: 2, maximumFractionDigits: 2, fallback: VALUE_STATE_LABELS.unavailable };

export function formatText(value: string | null | undefined): string {
  const trimmed = value?.trim();
  return trimmed ? trimmed : VALUE_STATE_LABELS.unavailable;
}

export function formatOptionalNotes(value: string | null | undefined): string {
  const trimmed = value?.trim();
  return trimmed ? trimmed : "No operator notes were recorded for this run.";
}

export function formatNullableNumber(value: number | null | undefined, digits: number): string {
  return formatDecimal(value, digits, { fallback: VALUE_STATE_LABELS.unavailable });
}

export function countBy<T>(items: T[], selector: (item: T) => string): Map<string, number> {
  const counts = new Map<string, number>();
  for (const item of items) {
    const key = selector(item);
    counts.set(key, (counts.get(key) ?? 0) + 1);
  }

  return counts;
}

export function distinctFormattedValues(values: Array<string | null | undefined>): string[] {
  return [...new Set(values.map((value) => formatText(value)).filter((value) => !isUnavailableLabel(value)))].sort();
}

export function isLiveAdjacentMode(mode: string | null | undefined): boolean {
  return mode?.toLowerCase() === "paper" || mode?.toLowerCase() === "live";
}

export function formatCount(value: number | null | undefined): string {
  if (typeof value !== "number" || !Number.isFinite(value)) {
    return VALUE_STATE_LABELS.unavailable;
  }

  return formatCountValue(value);
}

export function formatPromotionState(value: string | null | undefined): string {
  const text = formatText(value);
  if (isUnavailableLabel(text)) {
    return text;
  }

  const normalized = text
    .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
    .replace(/[_-]+/g, " ")
    .replace(/\s+/g, " ")
    .trim();

  return normalized
    ? `${normalized.charAt(0).toUpperCase()}${normalized.slice(1).toLowerCase()}`
    : VALUE_STATE_LABELS.unavailable;
}
