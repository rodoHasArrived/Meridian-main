/**
 * Host-scoped statement reconciliation tolerance profiles (`/api/reconciliation/tolerance-profiles`).
 * A profile is a named, versioned set of cash, position and transaction thresholds; statement runs
 * record the profile id and version they were matched with.
 */

/**
 * Cash rule: amounts in the currency the run compares in (US dollars for broker and custodian runs, the
 * account's own currency for a bank-statement run), basis points of the expected amount, settlement window
 * in days.
 */
export interface StatementCashToleranceRule {
  ruleId: string;
  absoluteCashTolerance: number;
  basisPointCashTolerance?: number | null;
  settlementDateToleranceDays: number;
}

/** Position rule: quantity in native units, market value in the run's comparison currency, price per unit. */
export interface StatementPositionToleranceRule {
  ruleId: string;
  quantityTolerance: number;
  marketValueTolerance: number;
  /** Basis points of the expected value. The larger allowance applies; a stated price may differ by the same basis points. */
  basisPointMarketValueTolerance?: number | null;
  priceTolerance: number;
}

/** Transaction rule: amount in the run's comparison currency, settlement window in days, price per unit. */
export interface StatementTransactionToleranceRule {
  ruleId: string;
  absoluteCashTolerance: number;
  settlementDateToleranceDays: number;
  priceTolerance: number;
}

export interface StatementToleranceRules {
  cashRules: StatementCashToleranceRule[];
  positionRules: StatementPositionToleranceRule[];
  transactionRules: StatementTransactionToleranceRule[];
  /**
   * Business days either side of a trade date within which an unmatched transaction pair is still
   * offered for review. Null means the default of 2; valid 0 to 31. Widening it loosens matching.
   */
  candidateDateWindowDays?: number | null;
  /**
   * The most one run may accept inside tolerance in total (base currency), summed over the absolute
   * amount differences of its within-tolerance matches. Null means no limit. Exceeding it raises one
   * `TOLERANCE_AGGREGATE_EXCEEDED` review break; raising or removing it loosens matching. A bank-statement
   * run converts its total from the account currency first, or raises
   * `TOLERANCE_AGGREGATE_NOT_COMPARABLE` when no dated rate is available.
   */
  absorbedVarianceCap?: number | null;
}

/** `BuiltIn`, `ImportedFromLegacyFile` or `Edited`. */
export type StatementToleranceProfileOrigin = "BuiltIn" | "ImportedFromLegacyFile" | "Edited" | string;

export interface StatementToleranceProfileVersion {
  version: number;
  rules: StatementToleranceRules;
  changedBy: string;
  changedAtUtc: string;
  reason: string;
  origin: StatementToleranceProfileOrigin;
  /** Who approved a loosening that became this version, when one was needed. */
  approvedBy?: string | null;
  approvedAtUtc?: string | null;
  /** ISO date (yyyy-mm-dd): the first statement period end this version applies to. */
  effectiveFrom?: string | null;
}

/** A loosening waiting for a second person to approve or withdraw it; the current version stays in use. */
export interface StatementTolerancePendingRevision {
  proposedVersion: number;
  /** Digest of this exact proposal; send it back to approve or withdraw it. */
  proposalId: string;
  baseVersion: number;
  rules: StatementToleranceRules;
  proposedBy: string;
  proposedAtUtc: string;
  reason: string;
  changes: StatementToleranceChange[];
  /** The version in force today, when it is not `baseVersion`. */
  inForceVersion?: number | null;
  /** The change from `inForceVersion`: what today's limits would become if approved from today. */
  changesFromInForce?: StatementToleranceChange[] | null;
  /** ISO date an approval without a date gets: the later of today and the date `baseVersion` starts. */
  defaultEffectiveFrom?: string | null;
  /** The version in force for each span of period ends, earliest first, with the change from it. */
  inForcePeriods?: StatementToleranceInForcePeriod[] | null;
}

/** One span of statement period ends governed by the same version, from `from` until the next span starts. */
export interface StatementToleranceInForcePeriod {
  version: number;
  /** ISO date; null for the earliest span. */
  from?: string | null;
  changes: StatementToleranceChange[];
}

export interface StatementToleranceProfile {
  profileId: string;
  isBuiltIn: boolean;
  current: StatementToleranceProfileVersion;
  history: StatementToleranceProfileVersion[];
  pending?: StatementTolerancePendingRevision | null;
}

export interface StatementToleranceProfileCatalog {
  schemaVersion: number;
  defaultProfileId: string;
  profiles: StatementToleranceProfile[];
  compatibilityNotes: string[];
}

export interface CreateStatementToleranceProfileRequest {
  profileId: string;
  rules: StatementToleranceRules;
  reason: string;
}

/**
 * Refused with 409 when `expectedVersion` is stale or a loosening is already pending, and with 400 when
 * it loosens without `acknowledgeLoosening`. An acknowledged loosening is not saved as a version: the
 * host returns the profile with `pending` set and the current version unchanged.
 */
export interface ReviseStatementToleranceProfileRequest {
  expectedVersion: number;
  rules: StatementToleranceRules;
  reason: string;
  acknowledgeLoosening: boolean;
}

/**
 * Approves the pending loosening. Refused with 403 `self_approval` when the approver proposed it, 409
 * `stale_pending_revision` when `proposedVersion` or `proposalId` no longer matches, 404 `no_pending_revision`, and
 * 400 `effective_date_in_past` or `effective_date_before_current_version` when `effectiveFrom` is before
 * today, or before the current version starts, without `acknowledgeEarlierPeriods`. A null `effectiveFrom`
 * means the later of those two dates.
 */
export interface ApproveStatementToleranceRevisionRequest {
  proposedVersion: number;
  proposalId: string;
  reason: string;
  effectiveFrom?: string | null;
  acknowledgeEarlierPeriods?: boolean;
}

export interface WithdrawStatementToleranceRevisionRequest {
  proposedVersion: number;
  proposalId: string;
  reason: string;
}

export interface PreviewStatementToleranceProfileRequest {
  rules: StatementToleranceRules;
}

/** `Tighter`, `Looser`, `Added` or `Removed`. */
export interface StatementToleranceChange {
  category: string;
  ruleId: string;
  setting: string;
  unit: string;
  before?: number | null;
  after?: number | null;
  direction: string;
}

export interface StatementToleranceImpactPreview {
  profileId: string;
  isNewProfile: boolean;
  currentVersion?: number | null;
  proposedVersion: number;
  changes: StatementToleranceChange[];
  loosens: boolean;
  problems: string[];
  retainedImportCount: number;
  affectedScheduleIds: string[];
  consequences: string[];
  notEstablished: string[];
}
