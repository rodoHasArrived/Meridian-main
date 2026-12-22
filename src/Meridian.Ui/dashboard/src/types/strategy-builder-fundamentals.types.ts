// Issuer-reported EDGAR values read by the Strategy Builder's discovery screens and comparisons.
import type { StrategyBuilderDiscoveryMetric } from "@/types/strategy-builder.types";

/** Shape of a reported period: fiscal year, fiscal quarter, or a balance at one date. */
export type EdgarReportingPeriod = "Annual" | "Quarterly" | "Instant";

/** Which issuer-reported EDGAR value a fundamental term reads. Nothing is converted or substituted. */
export interface StrategyBuilderDiscoveryFact {
  concept: string;
  /** Reported unit, e.g. "USD" or "USD/shares"; the threshold is in this unit. */
  unit: string;
  period?: EdgarReportingPeriod;
  taxonomy?: string;
  /** Days the latest period may have ended before the screen date; 456 annual / 200 otherwise when omitted. */
  maxPeriodAgeDays?: number | null;
  /** The value divided by; required for `ReportedRatio`, not allowed otherwise. Same unit as the numerator. */
  denominator?: StrategyBuilderDiscoveryFact | null;
}

/** One amount a calculated fundamental metric was worked out from. */
export interface StrategyBuilderDiscoveryInput {
  role: string;
  name: string;
  value: number;
  unit: string;
  date: string;
  reported?: StrategyBuilderDiscoveryReportedEvidence | null;
}

/** A fundamental metric to compare candidates on. */
export interface StrategyBuilderDiscoveryFundamental {
  metric: StrategyBuilderDiscoveryMetric;
  fact: StrategyBuilderDiscoveryFact;
}

/** The filing a reported value was read from. */
export interface StrategyBuilderDiscoveryReportedEvidence {
  cik: string;
  datasetId: string;
  form?: string | null;
  accessionNumber?: string | null;
  filedDate?: string | null;
  periodStart?: string | null;
  periodEnd: string;
  fiscalYear?: number | null;
  fiscalPeriod?: string | null;
}
