import type { BondDecimal } from "./bond-analytics.types";
import type { ContractualCashFlowResult, RateScenario } from "./contractual-cash-flow.types";

/** Mirrors Meridian.Contracts.CashFlows.Arrangements; every arrangement is hypothetical. */
export type ArrangementRateUnit = "Fraction" | "Percent" | "BasisPoints";
export type ArrangementRepaymentKind = "Bullet" | "EqualPrincipal" | "LevelPayment" | "InterestOnlyThenEqualPrincipal" | "ExplicitSchedule";
export type ArrangementFeeKind = "Upfront" | "PeriodicFixed" | "Exit" | "Commitment" | "AnnualOpeningBalance";
export type ArrangementFeeBasis = "FixedAmount" | "PercentOfOriginalPrincipal" | "AnnualRateOnLoanAccrualPeriods";
export type ArrangementPerspective = "Lender" | "Borrower";
export type ArrangementDiagnosticSeverity = "Info" | "Warning" | "Unsupported" | "Error";
export type ArrangementSupportLevel = "Supported" | "Partial" | "Unsupported" | "NotApplicable";
export type ArrangementCashFlowComponent = "Interest" | "CapitalizedInterest" | "Principal" | "Fee";
export const ARRANGEMENT_DAY_COUNTS = ["Actual360", "Actual365", "Thirty360", "ActualActualIsda", "ActualActualIcma"] as const;

export interface FinancialArrangementTemplate {
  templateId: string;
  title: string;
  description: string;
  floatingRate: boolean;
  repayments: ArrangementRepaymentKind[];
  calculableFees: ArrangementFeeKind[];
  allowsCalls: boolean;
  limitations: string[];
}

export interface ArrangementFee { feeId: string; kind: ArrangementFeeKind; basis: ArrangementFeeBasis; amount: string | number }
export interface ArrangementRateFixing { resetDate: string; rate: string | number; source: string }
export interface ArrangementFloatingRateTerms {
  indexName: string;
  spread: string | number;
  floor?: string | number | null;
  cap?: string | number | null;
  floorCapBasis?: "AllInRate" | "ReferenceRate";
  fixings?: ArrangementRateFixing[] | null;
}

export interface FinancialArrangementDefinition {
  templateId: string;
  name: string;
  currency: string;
  startDate: string;
  maturityDate: string;
  principal: string | number;
  paymentMonths: number;
  dayCount: string;
  rateUnit: ArrangementRateUnit | null;
  repayment: { kind: ArrangementRepaymentKind; interestOnlyPeriods?: number | null };
  fixedRate?: string | number | null;
  floating?: ArrangementFloatingRateTerms | null;
  fees?: ArrangementFee[] | null;
  perspective?: ArrangementPerspective;
  schemaVersion?: number;
}

export interface ArrangementDiagnostic { code: string; severity: ArrangementDiagnosticSeverity; field: string; message: string }
export interface ArrangementCapability { capability: string; level: ArrangementSupportLevel; reason: string }
export interface ArrangementCashFlowLine {
  date: string;
  component: ArrangementCashFlowComponent;
  componentId: string;
  amount: BondDecimal;
  accrualStart: string | null;
  accrualEnd: string | null;
  openingBalance: BondDecimal | null;
  closingBalance: BondDecimal | null;
  rateBasis: string;
  feeAccrual?: {
    periodId: string;
    annualRate: BondDecimal;
    rateUnit: ArrangementRateUnit;
    dayCount: string;
    yearFraction: BondDecimal;
  } | null;
}
export interface ArrangementCashFlowTotals {
  interest: BondDecimal;
  capitalizedInterest: BondDecimal;
  principal: BondDecimal;
  fees: BondDecimal;
  totalPayments: BondDecimal;
  finalBalance: BondDecimal;
  weightedAverageLifeYears: BondDecimal | null;
  firstPaymentDate: string | null;
  lastPaymentDate: string | null;
}

export interface FinancialArrangementPreview {
  definition: FinancialArrangementDefinition;
  definitionHash: string;
  asOfDate: string;
  diagnostics: ArrangementDiagnostic[];
  capabilities: ArrangementCapability[];
  cashFlows: ArrangementCashFlowLine[];
  totals: ArrangementCashFlowTotals | null;
  engineResult: ContractualCashFlowResult | null;
  assumptions: string[];
  isHypothetical: boolean;
  isPostable: boolean;
  grantsTransactionAuthority: boolean;
  isValid: boolean;
  isCalculated: boolean;
}

export interface FinancialArrangementPreviewRequest {
  definition: FinancialArrangementDefinition;
  asOfDate?: string | null;
  rateScenario?: RateScenario;
}

export interface ArrangementComparisonRow {
  name: string;
  templateId: string;
  definitionHash: string;
  calculated: boolean;
  totals: ArrangementCashFlowTotals | null;
  presentValue: BondDecimal | null;
  effectiveAnnualCost: BondDecimal | null;
  totalPaymentsDelta: BondDecimal | null;
  interestDelta: BondDecimal | null;
  feesDelta: BondDecimal | null;
  presentValueDelta: BondDecimal | null;
  diagnostics: ArrangementDiagnostic[];
}

export interface FinancialArrangementComparison {
  currency: string | null;
  asOfDate: string | null;
  discountRateFraction: BondDecimal | null;
  methodology: string;
  rows: ArrangementComparisonRow[];
  diagnostics: ArrangementDiagnostic[];
  isFairValue: boolean;
}

export interface FinancialArrangementComparisonRequest {
  alternatives: FinancialArrangementDefinition[];
  discountRate?: string | number | null;
  discountRateUnit?: ArrangementRateUnit | null;
  rateScenario?: RateScenario;
}
