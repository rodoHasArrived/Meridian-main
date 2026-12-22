/**
 * Browser mirrors of the loan servicing commands and records in
 * `src/Meridian.Contracts/DirectLending/` (`DirectLendingDtos.cs`, `DirectLendingWorkflowDtos.cs`,
 * `LoanPaymentPreviewDtos.cs`).
 *
 * The host writes enums as numbers; named enums stay readable. Dates are `YYYY-MM-DD` strings.
 */
import type { LoanCurrency, LoanStatusName } from "@/types/direct-lending.types";

export interface LoanBalances {
  principalOutstanding: number;
  interestAccruedUnpaid: number;
  commitmentFeeAccruedUnpaid: number;
  feesAccruedUnpaid: number;
  penaltyAccruedUnpaid: number;
  /** Owed to the borrower, not by them. */
  prepaidInterest: number;
  /** Owed to the borrower, not by them. */
  unappliedCash: number;
}

export interface LoanServicingState {
  loanId: string;
  status: LoanStatusName;
  currentCommitment: number;
  totalDrawn: number;
  availableToDraw: number;
  balances: LoanBalances;
  lastAccrualDate: string | null;
  lastPaymentDate: string | null;
  servicingRevision: number;
  isPikToggled?: boolean;
  collateral?: LoanCollateral[] | null;
}

export interface LoanCollateral {
  collateralId: string;
  collateralType: string | number;
  description: string;
  estimatedValue: number;
  currency: LoanCurrency;
  appraisalDate: string;
}

/** Terms are sent back whole, so fields this client does not show survive a restructure. */
export interface RestructureLoanRequest {
  restructuringType: number;
  reason: string;
  effectiveDate: string;
  newTerms: LoanContractDetail["currentTerms"] | null;
  haircutAmount: number | null;
  /** The server refuses the restructure if the terms changed after this version was read. */
  expectedTermsVersion: number;
}

export interface LoanTermsRequest {
  originationDate: string;
  maturityDate: string;
  commitmentAmount: number;
  baseCurrency: number;
  rateTypeKind: number;
  fixedAnnualRate: number | null;
  interestIndexName: string | null;
  spreadBps: number | null;
  dayCountBasis: number;
  paymentFrequency: number;
  amortizationType: number;
  commitmentFeeRate: number | null;
  prepaymentAllowed: boolean;
  securityMasterReference?: LoanSecurityReference | null;
}

export interface LoanSecurityReference {
  securityId: string;
  symbol: string;
  provenance: string;
  approvalReference: string;
  ledgerMappingReference: string;
}

export interface CreateLoanRequest {
  loanId: string;
  facilityName: string;
  borrower: { borrowerId: string; borrowerName: string; legalEntityId: string | null };
  effectiveDate: string;
  terms: LoanTermsRequest;
}

export interface LoanContractDetail {
  loanId: string;
  facilityName: string;
  status: LoanStatusName;
  effectiveDate: string;
  activationDate: string | null;
  borrower: { borrowerName: string };
  currentTermsVersion: number;
  currentTerms: Omit<LoanTermsRequest, "baseCurrency"> & { baseCurrency: LoanCurrency };
}

export interface BookDrawdownRequest {
  amount: number;
  tradeDate: string;
  settleDate: string;
  externalRef: string | null;
}

export interface LoanPaymentRequest {
  amount: number;
  effectiveDate: string;
  /** Null applies the loan's automatic waterfall. */
  breakdown: null;
  externalRef: string | null;
}

export interface LoanPaymentResolution {
  breakdown: {
    toInterest: number;
    toCommitmentFee: number;
    toFees: number;
    toPenalty: number;
    toPrincipal: number;
  };
  resolutionBasis: string;
  ruleVersion: string | null;
  unappliedAmount: number;
  excessToPrincipal: number;
  excessToPrepaidInterest: number;
  excessRuleNote: string | null;
  prepaymentPenaltyCharged: number;
}

export interface LoanPaymentPreview {
  loanId: string;
  currency: LoanCurrency;
  servicingRevision: number;
  amount: number;
  effectiveDate: string;
  externalRef: string | null;
  resolution: LoanPaymentResolution;
  balancesBefore: LoanBalances;
  balancesAfter: LoanBalances;
  availableToDrawAfter: number;
  warnings: Array<{ code: string; message: string }>;
}

export interface LoanDailyAccrual {
  accrualEntryId: string;
  accrualDate: string;
  interestAmount: number;
  commitmentFeeAmount: number;
  penaltyAmount: number;
  annualRateApplied: number;
}

export interface LoanCashTransaction {
  cashTransactionId: string;
  transactionType: string;
  effectiveDate: string;
  settlementDate: string;
  amount: number;
  currency: LoanCurrency;
  externalRef: string | null;
  recordedAt: string;
  isVoided: boolean;
}

export interface LoanPaymentAllocation {
  allocationId: string;
  cashTransactionId: string;
  allocationSequenceNumber: number;
  targetType: string;
  allocatedAmount: number;
}

export interface LoanJournalLine {
  journalLineId: string;
  lineNumber: number;
  accountCode: string;
  debitAmount: number;
  creditAmount: number;
  currency: LoanCurrency;
}

export interface LoanJournal {
  journalEntryId: string;
  accountingDate: string;
  entryType: string;
  ledgerBasis: string;
  description: string;
  recordedAt: string;
  postedAt: string | null;
  status: string | number;
  lines: LoanJournalLine[];
}

export interface LoanProjectionRun {
  projectionRunId: string;
  servicingRevision: number;
  projectionAsOf: string;
  generatedAt: string;
}

export interface LoanReconciliationRun {
  reconciliationRunId: string;
  projectionRunId?: string | null;
  requestedAt: string;
  completedAt: string | null;
  status: string;
  asOfDate?: string | null;
  amountTolerance?: number | null;
  dateToleranceDays?: number | null;
}

export interface LoanReconciliationResult {
  reconciliationResultId: string;
  matchStatus: string;
  expectedAmount: number | null;
  actualAmount: number | null;
  varianceAmount: number | null;
  expectedDate: string | null;
  actualDate: string | null;
  notes: string[];
  measurementKind?: string | null;
  currency?: string | null;
}

export interface LoanReconciliationException {
  exceptionId: string;
  reconciliationResultId: string;
  exceptionType: string;
  severity: string;
  status: string;
  assignedTo: string | null;
  resolutionNote: string | null;
  createdAt: string;
  resolvedAt: string | null;
}
