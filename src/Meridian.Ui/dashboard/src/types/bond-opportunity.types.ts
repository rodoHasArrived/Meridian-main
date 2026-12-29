import type { BondCalculationInput, BondDecimal } from "./bond-analytics.types";
import type { BondMarketObservation, BondScreeningQuery } from "./bond-workflow.types";

export type BondOpportunityMetric = "Yield" | "YieldToWorst" | "YieldOverFunding" | "SpreadToCurve" | "Duration" | "QuotedCleanPrice";
export type BondOpportunityOutcome = "Met" | "NotMet" | "Unknown";
export type BondOpportunityStatus = "Qualifies" | "DoesNotQualify" | "DependsOnQuote" | "Incomplete" | "NotPriced";
export type BondQuoteCategory = "EvaluatedValuation" | "ReportedTrade" | "IndicativeQuote" | "ExecutableQuote";

export interface BondOpportunityCriterion { metric: BondOpportunityMetric; minimum?: BondDecimal | null; maximum?: BondDecimal | null }
export interface BondOpportunityRequest {
  terms: BondScreeningQuery;
  settlementDate: string;
  quotes: { categories: BondQuoteCategory[]; maxAgeDays: number; providerId?: string | null };
  criteria?: BondOpportunityCriterion[] | null;
  rankBy: BondOpportunityMetric;
  order: "HighestFirst" | "LowestFirst";
  missingData: "Exclude" | "KeepAsUnverified";
  /** Annual effective fraction, never a percentage. */
  funding?: { annualEffectiveRate: BondDecimal; currency: string } | null;
  excludedIssuers?: string[] | null;
}
export interface BondOpportunityMetricValue { metric: BondOpportunityMetric; value: BondDecimal | null; reason?: string | null }
export interface BondOpportunityReading {
  quote: BondMarketObservation;
  quotedAtUtc: string;
  yieldBasis: string | null;
  metrics: BondOpportunityMetricValue[];
  criteria: Array<{ criterion: BondOpportunityCriterion; outcome: BondOpportunityOutcome; value: BondDecimal | null; reason?: string | null }>;
  outcome: BondOpportunityOutcome;
  inputs: BondCalculationInput[];
}
export interface BondOpportunityRow {
  securityId: string; displayName: string; primaryIdentifier: string; issuerName: string | null; currency: string;
  maturityDate: string | null; couponKind: string | null; isCallable: boolean | null; termsVersion: number;
  ratings: Array<{ agency: string; rating: string; sourceName: string; economicDate: string }>;
  status: BondOpportunityStatus; statusReason: string | null; shortlisted: boolean; restrictions: string[];
  rank: { group: string | null; position: number | null; outOf: number | null; value: BondDecimal | null; reason: string | null };
  readings: BondOpportunityReading[];
}
export interface BondOpportunityResult {
  modelVersion: string; request: BondOpportunityRequest; economicAsOf: string; rows: BondOpportunityRow[];
  coverage: Array<{ status: BondOpportunityStatus; cause: string; bonds: number }>;
  termsGaps: Array<{ securityId: string; reason: string }>; limitations: string[]; contentSha256: string;
}
export interface BondOpportunityStudy { studyId: string; name: string; savedAtUtc: string; savedBy: string; result: BondOpportunityResult }
export interface BondOpportunityStudySummary {
  studyId: string; name: string; savedAtUtc: string; savedBy: string; asOf: string; bonds: number; shortlisted: number;
  monitored?: boolean; runsAwaitingReview?: number;
}
export interface BondOpportunityStudyList { studies: BondOpportunityStudySummary[]; unreadableStudies: number }
export interface BondOpportunityChange { securityId: string; displayName: string; reasons: string[] }
export interface BondOpportunityRecheck {
  study: BondOpportunityStudySummary; result: BondOpportunityResult;
  joined: BondOpportunityChange[]; left: BondOpportunityChange[]; unresolved: BondOpportunityChange[];
}
/** One scheduled recheck. Changes are since each bond could last be judged, so each is reported once. */
export interface BondOpportunityMonitorRun {
  ranAtUtc: string; asOf: string; settlementDate: string; shortlisted: number;
  joined: BondOpportunityChange[]; left: BondOpportunityChange[]; unresolved: BondOpportunityChange[];
  needsReview: boolean; error?: string | null;
}
export interface BondOpportunityMonitor {
  studyId: string; studyName: string; enabled: boolean; enabledBy: string; enabledAtUtc: string;
  runs: BondOpportunityMonitorRun[]; runsAwaitingReview: number; reviewedThroughUtc?: string | null; reviewedBy?: string | null;
}
export interface BondHeldPosition { securityId: string; displayName: string; currency: string; currentFace: BondDecimal }
export interface BondHoldingsOverlapRow {
  securityId: string; currency: string; issuerName: string | null; held: BondHeldPosition | null; sameIssuer: BondHeldPosition[];
  /** Fraction of the account's gross bond face in this currency. */
  issuerShare: BondDecimal | null; issuerShareReason: string | null; reachesIssuerLimit: boolean;
}
export interface BondHoldingsOverlapResult {
  accountId: string; holdingsAsOf: string | null; holdingsBatchId: string | null; holdingsContentHash: string | null;
  rows: BondHoldingsOverlapRow[]; notes: string[];
}
