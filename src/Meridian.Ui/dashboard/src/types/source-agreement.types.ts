/** Mirrors Meridian.Contracts.Api.Quality.SourceAgreementResponse. Nulls are omitted on the wire. */
export type SourceAgreementStatus =
  | "no-observations"
  | "single-source"
  | "no-concurrent-observations"
  | "within-tolerance"
  | "disagreement-recorded";

export type SourceAgreementEventType = "Trade" | "Quote";

export interface SourceAgreementProvider {
  provider: string;
  observationCount: number;
  firstObservedAt: string;
  lastObservedAt: string;
  observedSpanSeconds: number;
  /** Consecutive observations further apart than the gap threshold; quiet markets also produce these. */
  intervalsOverGapThreshold: number;
}

/** In provider order. Event instants can fall outside the trigger day. */
export interface SourceAgreementInputs {
  triggerProvider: string;
  firstAt: string;
  secondAt: string;
  firstValue: string;
  secondValue: string;
  absoluteDifference: string;
  separationMilliseconds: string;
}

export interface SourceAgreementDisagreement {
  inputs?: SourceAgreementInputs | null;
  observedAt: string;
  field: string;
  provider1: string;
  /** As recorded by the monitor, four decimal places. */
  value1: string;
  provider2: string;
  value2: string;
  absoluteDifference: number;
  relativeDifferencePercent?: number | null;
  tolerancePercent?: number | null;
  assetClass?: string | null;
  severity: string;
  informational: boolean;
}

export interface SourceAgreementMethod {
  comparisonWindowSeconds: number;
  gapThresholdSeconds: number;
  retentionDays: number;
  priceTolerancePercent: number;
  quoteTolerancePercent: number;
  volumeTolerancePercent: number;
  volumeMode: string;
  assetClass?: string | null;
  retention: string;
}

export interface SourceAgreementResponse {
  symbol: string;
  utcDate: string;
  eventType: SourceAgreementEventType;
  status: SourceAgreementStatus;
  statusExplanation: string;
  /** Pairs of provider observations actually compared on the date; zero means nothing was compared. */
  comparisonsPerformed: number;
  alertingDisagreementCount: number;
  informationalDifferenceCount: number;
  disagreementsReturned: number;
  /** Detail scope only. Older hosts omit both fields. */
  utcHour?: number | null;
  hours?: { utcHour: number; alertCount: number; informationalCount: number }[];
  providers: SourceAgreementProvider[];
  disagreements: SourceAgreementDisagreement[];
  method: SourceAgreementMethod;
  comparedAt: string;
  /** Whole-day differences saved to disk. Absent when the host saves none. */
  saved?: SourceAgreementSavedHistory | null;
}

export interface SourceAgreementSavedHistory {
  rowCount: number;
  unreadableRows: number;
  rows: SourceAgreementSavedDifference[];
}

/** One pair's repeated difference in one field over about a minute, described by its largest difference. */
export interface SourceAgreementSavedDifference {
  symbol: string;
  field: string;
  provider1: string;
  provider2: string;
  firstAt: string;
  lastAt: string;
  occurrences: number;
  largestAt: string;
  value1: string;
  value2: string;
  relativeDifferencePercent?: number | null;
  tolerancePercent?: number | null;
  severity: string;
  informational: boolean;
}
