import { formatDecimal, formatRatioAsPercent, VALUE_STATE_LABELS } from "@/lib/format";
import type { BondDecimal } from "@/types/bond-analytics.types";
import type { BondOpportunityMetric, BondOpportunityStatus, BondQuoteCategory } from "@/types/bond-opportunity.types";

/** What a researcher types and reads for each figure; the server holds rates and spreads as fractions. */
export const BOND_OPPORTUNITY_METRICS: ReadonlyArray<{ metric: BondOpportunityMetric; label: string; unit: "%" | "years" | "price" }> = [
  { metric: "YieldToWorst", label: "Yield to worst", unit: "%" },
  { metric: "Yield", label: "Yield to maturity", unit: "%" },
  { metric: "YieldOverFunding", label: "Yield over funding", unit: "%" },
  { metric: "SpreadToCurve", label: "Spread to curve", unit: "%" },
  { metric: "Duration", label: "Duration", unit: "years" },
  { metric: "QuotedCleanPrice", label: "Quoted clean price", unit: "price" }
];

export const BOND_QUOTE_CATEGORIES: ReadonlyArray<{ category: BondQuoteCategory; label: string }> = [
  { category: "EvaluatedValuation", label: "Evaluated price" },
  { category: "IndicativeQuote", label: "Indicative quote" },
  { category: "ExecutableQuote", label: "Executable quote" },
  { category: "ReportedTrade", label: "Reported trade" }
];

export const BOND_STATUS_LABELS: Record<BondOpportunityStatus, string> = {
  Qualifies: "Qualifies",
  DoesNotQualify: "Does not qualify",
  DependsOnQuote: "Depends on the quote",
  Incomplete: "Not enough data",
  NotPriced: "No usable quote"
};

export function bondMetricUnit(metric: BondOpportunityMetric) {
  return BOND_OPPORTUNITY_METRICS.find((row) => row.metric === metric)!.unit;
}

/** Rounded for reading; the exact value stays in the retained result. */
export function bondMetricText(metric: BondOpportunityMetric, value: BondDecimal | null | undefined): string {
  if (value == null) return VALUE_STATE_LABELS.unavailable;
  const number = Number(value);
  const unit = bondMetricUnit(metric);
  return unit === "%" ? formatRatioAsPercent(number, { minimumFractionDigits: 3, maximumFractionDigits: 3 }) : unit === "years" ? `${formatDecimal(number, 2)} years` : String(value);
}
