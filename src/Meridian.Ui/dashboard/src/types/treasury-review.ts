/** The API sends exact decimal strings. Unknown amounts are never shown as zero. */
type Amount = string | null;
export type FacilityKind = "CreditLine" | "SecuritiesBackedLine" | "TermLoan" | "Repo" | "Other";

export interface FacilityInput {
  observationId: string;
  facilityId?: string | null;
  supersedesObservationId?: string | null;
  lenderName: string;
  facilityKind: FacilityKind;
  currency: string;
  asOfDate: string;
  source: "Manual" | "Statement";
  principalOutstanding?: Amount;
  committedLimit?: Amount;
  accruedInterest?: Amount;
  rateBasis?: "Fixed" | "Floating" | null;
  fixedRatePercent?: Amount;
  floatingIndex?: string | null;
  spreadPercent?: Amount;
  maturityDate?: string | null;
  nextRateResetDate?: string | null;
  collateralDescription?: string | null;
  collateralValue?: Amount;
  evidenceReference?: string | null;
  note?: string | null;
}

export interface FacilityObservation extends FacilityInput {
  facilityId: string;
  fundProfileId: string;
  supersededByObservationId?: string | null;
  recordedBy: string;
  recordedAt: string;
}
export interface Facility {
  facilityId: string;
  current: FacilityObservation;
  history: FacilityObservation[];
}
export interface LenderPreview { observation: FacilityInput; alreadyRecorded: boolean }

export interface OutsideTotal {
  currency: string;
  facilityCount: number;
  principalOutstanding?: Amount;
  facilitiesWithUnknownPrincipal: number;
  accruedInterest?: Amount;
  facilitiesWithUnknownAccruedInterest: number;
  oldestAsOfDate: string;
  latestAsOfDate: string;
  totalUnavailable?: boolean;
}

export interface TreasuryCash {
  snapshotId: string;
  cash?: Amount;
  pendingSettlement?: Amount;
  currency?: string | null;
  asOf: string;
  recordedAt: string;
  source: string;
  providerBalanceAt?: string | null;
  selectedLessRead?: Amount;
  fetchedAt?: string | null;
}
export interface CashTrace { accountId: string; selectedSnapshotId: string; reads: TreasuryCash[] }

export interface TreasuryHolding {
  holdingId: string;
  linkId: string;
  symbol: string;
  currency?: string | null;
  quantity: string;
  readAt: string;
  pledged: string;
  unpledged?: Amount;
  warning?: string | null;
}

export interface TreasuryAccount {
  isBank?: boolean;
  supportsPhysicalProfile?: boolean;
  accountId: string;
  name: string;
  accountCode: string;
  institutionHint?: string | null;
  subjectVersion: string;
  baseCurrency: string;
  balance?: TreasuryCash | null;
  cashExcluded?: string | null;
  broker?: string | null;
  environment?: string | null;
  margin?: Amount;
  marginCurrency?: string | null;
  reportedAt?: string | null;
  marginExcluded?: string | null;
  holdings: TreasuryHolding[];
  holdingsNote?: string | null;
}

interface Observation { observationId: string; reference: string; supersedes?: string | null }
export interface InstitutionConfirmation extends Observation {
  institutionId: string;
  legalName: string;
  accountId?: string | null;
  facilityId?: string | null;
  subjectVersion: string;
}

export interface Pledge extends Observation {
  accountId: string;
  linkId: string;
  holdingId: string;
  symbol: string;
  facilityId: string;
  asOf: string;
  quantity: string;
}

export interface FundingDate extends Observation {
  accountId: string;
  accountVersion: string;
  due: string;
  currency: string;
  description: string;
  amount: string;
  closed?: boolean;
}

export interface Entry<T> { fundProfileId: string; observation: T; recordedBy: string; recordedAt: string }
export interface PledgeReceipt { saved: Entry<Pledge>; warning?: string | null }
export interface TreasuryReviewData {
  fundProfileId: string;
  generatedAt: string;
  liabilities: { fundProfileId: string; facilities: Facility[] };
  outsideTotals: OutsideTotal[];
  register: {
    institutions: Entry<InstitutionConfirmation>[];
    pledges: Entry<Pledge>[];
    funding: Entry<FundingDate>[];
  };
  accounts: TreasuryAccount[];
  facilities: { facilityId: string; subjectVersion: string }[];
  byInstitution: {
    institutionId: string; legalName: string; measure: string; currency: string;
    knownAmount?: Amount; observations: number; unknown: number; firstAsOf?: string | null; lastAsOf?: string | null;
  }[];
  calendar: {
    entryId: string; due: string; event: string; subject: string; confirmedInstitution?: string | null;
    signedAmount?: Amount; currency?: string | null; reference?: string | null;
  }[];
  notes: string[];
}

export interface LedgerComparison {
  observationId: string;
  ledgerBookId: string;
  accountName: string;
  financialAccountId?: string | null;
  accountingBasis: string;
  currency: string;
  asOf: string;
  principal?: Amount;
  postedLiability?: Amount;
  difference?: Amount;
  lines: {
    periodId: string; journalId: string; lineId: string; effectiveDate: string; debit: string; credit: string;
  }[];
}
