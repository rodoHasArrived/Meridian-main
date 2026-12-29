import type { AccountingPreparerAttestationDisclosure } from "./ledger-amount-proof";
import type { EvidenceStatus } from "./workstation-2";

/** The Number Passport contract version this client understands. */
export const NUMBER_PASSPORT_SCHEMA_VERSION = 1;

export type AmountPassportKind = "ledger-amount" | "position-valuation";
export type AmountOrigin = "sourced" | "calculated" | "overridden" | "estimated" | "unavailable";

export interface AmountPassportScope {
  tenantId: string;
  companyId: string;
  basis: string;
  fundProfileId?: string | null;
  ledgerBookId?: string | null;
  periodId?: string | null;
  entityId?: string | null;
  accountId?: string | null;
  organizationId?: string | null;
}

export interface AmountPassportIdentity {
  subjectKind: AmountPassportKind;
  subjectId: string;
  scope: AmountPassportScope;
  asOf: string;
  revision: string;
}

export interface AmountPassportReference {
  identity: AmountPassportIdentity;
  currency: string | null;
  unit: string;
  origin: AmountOrigin;
  isZero: boolean;
  freshness?: string | null;
  exactValue?: string | null;
}

export interface AmountPassportRecord {
  kind: string;
  id: string;
  label: string;
  href?: string | null;
  passport?: AmountPassportIdentity | null;
  contentHash?: string | null;
}

/** The retained prior-period figure for the same statement row, the exact delta, and its close snapshot. */
export interface AmountPassportChange {
  basis: string;
  priorExactValue: string;
  changeExactValue: string;
  priorPeriodId: string;
  priorStartDate: string;
  priorEndDate: string;
  closeSnapshotVersion: number;
  closeSnapshotHashSha256: string;
  priorPassport: AmountPassportIdentity;
}

/** Number Passport v1. `status` is the detailed lifecycle; `evidenceStatus` is the shared evidence verdict. */
export interface AmountPassport {
  schemaVersion: number;
  evidenceStatus: EvidenceStatus;
  reference: AmountPassportReference;
  label: string;
  exactValue: string | null;
  status: "complete" | "review-required" | "stale" | "blocked" | "superseded" | "unavailable";
  effectiveDate: string | null;
  calculation: string | null;
  exchangeRateRule: string | null;
  freshness: {
    status: string;
    evaluatedAt: string;
    policy: string;
    detail: string;
    observedAt?: string | null;
    ageMinutes?: number | null;
  };
  permissions: { view: string; amend: string; detail: string; periodStatus?: string | null };
  components: { component: string; status: string; detail: string }[];
  sources: AmountPassportRecord[];
  evidence: AmountPassportRecord[];
  history: AmountPassportRecord[];
  gaps: string[];
  /** Retained accounting decisions with their classification; a record is not independent approval. */
  approvals: AmountPassportRecord[];
  /** Reconciliation evidence linked by identifier; empty means no link was resolved. */
  reconciliations: AmountPassportRecord[];
  /** Period-over-period change read from retained data only; absent when no retained comparative exists. */
  change?: AmountPassportChange | null;
  accountingPreparerAttestations?: AccountingPreparerAttestationDisclosure[] | null;
}
