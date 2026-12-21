/**
 * Browser-side mirrors of the direct-lending read contract.
 *
 * These follow `LoanPortfolioSummaryDto` and `LoanSummaryDto` in
 * `src/Meridian.Contracts/DirectLending/DirectLendingDtos.cs`. Only the read surface is
 * mirrored: loan servicing commands (drawdowns, accruals, collateral, servicer statements)
 * remain desktop-owned, so nothing here describes a mutation.
 *
 * Money arrives as a decimal from the server and is typed `number` here to match the rest
 * of the dashboard's read models. Dates arrive as `DateOnly` and are carried as the raw
 * ISO strings the server emits rather than being parsed, so a malformed or absent date is
 * reported as sent instead of being coerced into a wrong day.
 */

/** Loan lifecycle state as the server reports it; unknown values are preserved verbatim. */
export type LoanStatusName = string | number;
/** The shared host currently writes enums as numbers; named-enum hosts remain supported. */
export type LoanCurrency = string | number;

export interface LoanSummary {
  loanId: string;
  facilityName: string;
  borrowerId: string;
  borrowerName: string;
  status: LoanStatusName;
  baseCurrency: LoanCurrency;
  commitmentAmount: number;
  principalOutstanding: number;
  interestAccruedUnpaid: number;
  penaltyAccruedUnpaid: number;
  /** PRD-115: owed to the borrower. Absent from hosts that predate it. */
  prepaidInterest?: number | null;
  /** PRD-115: excess cash held for the borrower. Absent from hosts that predate it. */
  unappliedCash?: number | null;
  availableToDraw: number;
  originationDate: string;
  maturityDate: string;
  /** Null when the loan has never accrued; distinct from an accrual dated today. */
  lastAccrualDate: string | null;
  /** Null when no payment has ever been received; distinct from a zero payment. */
  lastPaymentDate: string | null;
}

export interface LoanPortfolioSummary {
  totalLoans: number;
  activeLoans: number;
  defaultedLoans: number;
  nonPerformingLoans: number;
  workoutLoans: number;
  totalCommitment: number | null;
  totalPrincipalOutstanding: number | null;
  totalInterestAccruedUnpaid: number | null;
  totalPenaltyAccruedUnpaid: number | null;
  totalAvailableToDraw: number | null;
  totalCollateralValue: number | null;
  loans: LoanSummary[];
  /** No FX translation: totals are denominated separately in each retained currency. */
  currencyTotals?: LoanPortfolioCurrencyTotals[] | null;
  /** Legacy scalar totals have a currency only when the complete population has one. */
  totalCurrency?: LoanCurrency | null;
  /** Server decimal aggregation of current principal by contractual maturity, without FX. */
  maturityBuckets?: LoanMaturityBucket[] | null;
}

export interface LoanMaturityBucket {
  currency: LoanCurrency;
  year: number | null;
  quarter: number | null;
  principalOutstanding: string | null;
  loanIds: string[];
}

export interface LoanPortfolioCurrencyTotals {
  currency: LoanCurrency;
  totalCommitment: number | null;
  totalPrincipalOutstanding: number | null;
  totalInterestAccruedUnpaid: number | null;
  totalPenaltyAccruedUnpaid: number | null;
  totalAvailableToDraw: number | null;
  totalCollateralValue: number | null;
}

/**
 * Mirrors `LoanObligationFulfillmentDto` in
 * `src/Meridian.Contracts/DirectLending/LoanObligationFulfillmentDtos.cs`: a read-only view of a
 * loan's projected obligations beside the retained receipts attributed to them. An expected
 * amount is never received cash, and none of these figures is a posted accounting balance.
 */
export type LoanObligationViewStatus = "Current" | "Partial" | "Unavailable" | (string & {});
export type LoanObligationFulfillmentStatus = "Unfulfilled" | "Partial" | "Fulfilled" | "NothingDue" | (string & {});
export type LoanObligationTimingStatus = "Upcoming" | "DueToday" | "PastDue" | (string & {});

export interface LoanObligationProjectionBasis {
  projectionRunId: string;
  loanTermsVersion: number;
  termsHash: string;
  engineVersion: string;
  projectionAsOf: string;
  generatedAt: string;
}

export interface LoanObligationReceiptSlice {
  cashTransactionId: string;
  paymentAllocationId?: string | null;
  settlementDate: string;
  amount: number;
  source: "Receipt" | "HeldCashApplication" | (string & {});
  externalRef?: string | null;
}

export interface LoanObligation {
  projectedCashFlowId: string;
  flowSequenceNumber: number;
  flowType: string;
  component: string;
  dueDate: string;
  accrualStartDate?: string | null;
  accrualEndDate?: string | null;
  currency: string;
  expectedAmount: number;
  attributedAmount: number;
  outstandingAmount: number;
  fulfillmentStatus: LoanObligationFulfillmentStatus;
  timingStatus: LoanObligationTimingStatus;
  daysPastDue: number;
  daysLate?: number | null;
  annualRate?: number | null;
  principalBasis?: number | null;
  priorExpectedAmount?: number | null;
  receipts: LoanObligationReceiptSlice[];
}

export interface LoanObligationRetired {
  projectedCashFlowId: string;
  projectionRunId: string;
  flowType: string;
  dueDate: string;
  currency: string;
  expectedAmount: number;
}

export interface LoanObligationUnattributedReceipt {
  cashTransactionId: string;
  paymentAllocationId?: string | null;
  component?: string | null;
  settlementDate: string;
  currency: string;
  amount: number;
  reason: string;
  detail: string;
  externalRef?: string | null;
}

export interface LoanObligationComponentTotal {
  component: string;
  currency: string;
  obligationCount: number;
  expectedAmount: number;
  attributedAmount: number;
  outstandingAmount: number;
  pastDueOutstandingAmount: number;
  excessAmount: number;
}

export interface LoanObligationReconciliationContext {
  reconciliationRunId: string;
  projectionRunId?: string | null;
  asOfDate?: string | null;
  status: string;
  requestedAt: string;
  matchedCount: number;
  unmatchedCount: number;
  openExceptionCount: number;
  usesCurrentProjection: boolean;
}

export interface LoanObligationFulfillment {
  loanId: string;
  facilityName?: string | null;
  asOf: string;
  horizonDays: number;
  status: LoanObligationViewStatus;
  statusDetail: string;
  attributionMethod: string;
  basis?: LoanObligationProjectionBasis | null;
  priorBasis?: LoanObligationProjectionBasis | null;
  obligations: LoanObligation[];
  retiredObligations: LoanObligationRetired[];
  unattributedReceipts: LoanObligationUnattributedReceipt[];
  totals: LoanObligationComponentTotal[];
  reconciliation?: LoanObligationReconciliationContext | null;
  warnings: string[];
  generatedAt: string;
}

/**
 * Mirrors `LoanObligationAgendaDto` in
 * `src/Meridian.Contracts/DirectLending/LoanObligationAgendaDtos.cs`: every loan's obligation view
 * placed on one dated list. Totals are per component and currency and never combine currencies. A
 * loan whose obligations could not be established is listed in `loans`, never counted as zero.
 */
export type LoanObligationAgendaAttention = "PastDue" | "DueToday" | "DueSoon" | "Covered" | "Scheduled" | (string & {});

export interface LoanObligationAgendaItem {
  loanId: string;
  facilityName?: string | null;
  projectionRunId: string;
  loanTermsVersion: number;
  projectedCashFlowId: string;
  flowSequenceNumber: number;
  flowType: string;
  component: string;
  dueDate: string;
  currency: string;
  expectedAmount: number;
  attributedAmount: number;
  outstandingAmount: number;
  fulfillmentStatus: LoanObligationFulfillmentStatus;
  timingStatus: LoanObligationTimingStatus;
  daysPastDue: number;
  daysLate?: number | null;
  priorExpectedAmount?: number | null;
  receiptCount: number;
  attention: LoanObligationAgendaAttention;
}

export interface LoanObligationAgendaTotal {
  component: string;
  currency: string;
  loanCount: number;
  obligationCount: number;
  expectedAmount: number;
  attributedAmount: number;
  outstandingAmount: number;
  pastDueOutstandingAmount: number;
  excessAmount: number;
}

export interface LoanObligationAgendaLoan {
  loanId: string;
  facilityName?: string | null;
  loanStatus: string;
  viewStatus: LoanObligationViewStatus | "ReadFailed";
  statusDetail: string;
  basis?: LoanObligationProjectionBasis | null;
  obligationCount: number;
  pastDueCount: number;
  unattributedReceiptCount: number;
  possibleDuplicateReceiptCount: number;
  retiredObligationCount: number;
  reconciliation?: LoanObligationReconciliationContext | null;
  warnings: string[];
}

export interface LoanObligationAgenda {
  asOf: string;
  horizonDays: number;
  dueSoonDays: number;
  status: LoanObligationViewStatus;
  statusDetail: string;
  attributionMethod: string;
  items: LoanObligationAgendaItem[];
  totals: LoanObligationAgendaTotal[];
  loans: LoanObligationAgendaLoan[];
  warnings: string[];
  generatedAt: string;
}

export interface FacilityDraft {
  expectedVersion: number;
  expectedTermsHash: string;
  committedLimit: number;
  availableFrom: string;
  availableThrough: string;
  annualUnusedFeeRate: number;
  reason: string;
}

export interface FacilityPreview {
  reference: Pick<FacilityDraft, "committedLimit" | "availableFrom" | "availableThrough" | "annualUnusedFeeRate"> & {
    loanId: string;
    securityId?: string;
    borrower: { borrowerName: string };
    currency: string;
    version: number;
    termsHash: string;
    feeDayBasis: number;
  };
  asOf: string;
  knownAt: string;
  draftReason?: string;
  cancelled: number;
  fundedPrincipal: number;
  unusedCommitment: number;
  availableToDraw: number;
  dailyCommitmentFee: number;
  sourceEventIds: string[];
}
