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
export type ArrangementCashFlowComponent = "Interest" | "CapitalizedInterest" | "Principal" | "Fee" | "RedemptionPremium" | "Drawdown";
export const ARRANGEMENT_DAY_COUNTS = ["Actual360", "Actual365", "Thirty360", "ActualActualIsda", "ActualActualIcma"] as const;

export interface FinancialArrangementTemplate {
  templateId: string;
  title: string;
  description: string;
  floatingRate: boolean;
  repayments: ArrangementRepaymentKind[];
  calculableFees: ArrangementFeeKind[];
  allowsCalls: boolean;
  /** Whether a voluntary prepayment right and its early-repayment fee are accepted. */
  allowsPrepayment: boolean;
  /** Whether payment-in-kind (capitalized) interest is accepted, with bullet repayment only. */
  allowsCapitalizedInterest?: boolean;
  /** Whether holder put rights are accepted. */
  allowsPuts?: boolean;
  /** Whether delayed-draw terms are accepted, with bullet, explicit or interest-only-then-amortizing repayment. */
  allowsDrawdowns?: boolean;
  limitations: string[];
}

/** Bermudan issuer call from the first call date at a clean price in percent of par; never assumed exercised. */
export interface ArrangementCallProvision { firstCallDate: string; cleanPricePercentOfPar: string | number }
/** Bermudan holder put from the first put date at a clean price in percent of par; never assumed exercised. */
export interface ArrangementPutProvision { firstPutDate: string; cleanPricePercentOfPar: string | number }
export interface ArrangementFee { feeId: string; kind: ArrangementFeeKind; basis: ArrangementFeeBasis; amount: string | number }
/** Voluntary prepayment right on scheduled payment dates; feeRate is on prepaid principal in the definition's rate unit. Never assumed exercised. */
export interface ArrangementPrepaymentTerms { feeRate?: string | number | null; feeId?: string | null }
/** A planned advance after the start date; the borrower elects each draw, so it is an assumption. */
export interface ArrangementPlannedDraw { date: string; amount: string | number }
/** Non-revolving commitment, including the start-date principal. Undrawn commitment lapses on the availability end date. */
export interface ArrangementDrawdownTerms { commitmentAmount: string | number; availabilityEndDate: string; draws?: ArrangementPlannedDraw[] | null }
export interface ArrangementCapitalizedInterestTerms { capitalizedSharePercent: string | number }
export interface ArrangementRateFixing { resetDate: string; rate: string | number; source: string }
/** What a stated floor and cap bound: reference plus spread, or the reference rate alone before the spread is added. */
export type ArrangementFloorCapBasis = "AllInRate" | "ReferenceRate";
/** A contractual spread effective from an accrual period start until the next step, in the definition's rate unit. */
export interface ArrangementSpreadStep { effectiveDate: string; spread: string | number; reason: string }
export interface ArrangementFloatingRateTerms {
  indexName: string;
  spread: string | number;
  floor?: string | number | null;
  cap?: string | number | null;
  floorCapBasis?: ArrangementFloorCapBasis;
  fixings?: ArrangementRateFixing[] | null;
  /** Omitted when no step is stated, so earlier definitions keep their JSON and hash. */
  spreadSteps?: ArrangementSpreadStep[];
}

/** One explicit scheduled principal repayment; the amount stays an exact decimal string. */
export interface ArrangementPrincipalRepayment { paymentDate: string; amount: string | number }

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
  /** `schedule` lists explicit principal repayments (ExplicitSchedule only); any unscheduled principal is a balloon at maturity. */
  repayment: { kind: ArrangementRepaymentKind; interestOnlyPeriods?: number | null; schedule?: ArrangementPrincipalRepayment[] | null };
  fixedRate?: string | number | null;
  floating?: ArrangementFloatingRateTerms | null;
  fees?: ArrangementFee[] | null;
  calls?: ArrangementCallProvision[] | null;
  /** Omitted when no prepayment right is stated, so earlier definitions keep their hashes. */
  prepayment?: ArrangementPrepaymentTerms | null;
  /** Payment-in-kind: percent (above 0, at most 100) of each period's interest added to principal. Omitted when absent. */
  capitalizedInterest?: ArrangementCapitalizedInterestTerms | null;
  /** Omitted when no put right is stated, so earlier definitions keep their hashes. */
  puts?: ArrangementPutProvision[] | null;
  /** Omitted when the principal is fully advanced on the start date. */
  drawdowns?: ArrangementDrawdownTerms | null;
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
    /** The undrawn commitment a commitment fee accrued on; absent for other fees. */
    undrawnCommitment?: BondDecimal;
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
  /** Present only for a hypothetical call scenario; included in totalPayments. */
  redemptionPremium?: BondDecimal;
  /** Principal advanced by planned draws after the start date; excluded from totalPayments. Absent without draws. */
  drawdowns?: BondDecimal;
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

export interface ArrangementCallScenarioRequest {
  definition: FinancialArrangementDefinition;
  asOfDate?: string | null;
  exerciseDates?: string[] | null;
  discountRate?: string | number | null;
  discountRateUnit?: ArrangementRateUnit | null;
}

export interface ArrangementCallScenario {
  scenarioId: string;
  exerciseDate: string | null;
  callEntryStartDate: string | null;
  callPricePercentOfPar: BondDecimal | null;
  cashFlows: ArrangementCashFlowLine[];
  totals: ArrangementCashFlowTotals;
  presentValue: BondDecimal | null;
  effectiveAnnualRate: BondDecimal | null;
  interestDeltaVsMaturity: BondDecimal | null;
  totalPaymentsDeltaVsMaturity: BondDecimal | null;
  engineOutputHash: string;
  isHypothetical: boolean;
  isConfirmedRedemption: boolean;
}

/** The to-maturity base case beside each hypothetical call; never option value or a confirmed redemption. */
export interface FinancialArrangementCallScenarios {
  definitionHash: string;
  asOfDate: string;
  discountRateFraction: BondDecimal | null;
  methodology: string;
  toMaturity: ArrangementCallScenario | null;
  calls: ArrangementCallScenario[];
  lowestEffectiveRateScenarioId: string | null;
  diagnostics: ArrangementDiagnostic[];
  isHypothetical: boolean;
  isOptionValue: boolean;
  isFairValue: boolean;
  grantsTransactionAuthority: boolean;
}

export type ArrangementFixingStatus = "Observed" | "MissingObservation" | "ForwardCurveAvailable" | "ForwardCurveRequired";

export interface ArrangementFixingRequirement {
  periodId: string;
  accrualStart: string;
  accrualEnd: string;
  paymentDate: string;
  resetDate: string;
  status: ArrangementFixingStatus;
  observedRate: BondDecimal | null;
  source: string | null;
  allInRateFraction: BondDecimal | null;
  boundApplied: string | null;
  paymentInView: boolean;
  reason: string;
}

/** Every reference-rate observation a floating arrangement needs; zero is never substituted. */
export interface FinancialArrangementFixingInventory {
  definitionHash: string;
  asOfDate: string;
  indexName: string | null;
  methodology: string;
  requirements: ArrangementFixingRequirement[];
  unusedFixings: ArrangementRateFixing[];
  diagnostics: ArrangementDiagnostic[];
  observedCount: number;
  missingObservationCount: number;
  forwardCurveRequiredCount: number;
  complete: boolean;
}

export type ArrangementPrepaymentApplication = "PreserveInstallments" | "RecastInstallments";
export interface ArrangementPrepaymentElection { date: string; amount: string | number }

export interface ArrangementPrepaymentScenarioRequest {
  definition: FinancialArrangementDefinition;
  prepayments: ArrangementPrepaymentElection[];
  /** Required: the agreement's election is never assumed. */
  application: ArrangementPrepaymentApplication | null;
  asOfDate?: string | null;
  discountRate?: string | number | null;
  discountRateUnit?: ArrangementRateUnit | null;
}

export interface ArrangementPrepaymentProjection {
  cashFlows: ArrangementCashFlowLine[];
  totals: ArrangementCashFlowTotals;
  presentValue: BondDecimal | null;
  effectiveAnnualRate: BondDecimal | null;
  engineOutputHash: string;
}

export interface ArrangementPrepaymentApplied {
  date: string;
  amount: BondDecimal;
  balanceBefore: BondDecimal;
  balanceAfter: BondDecimal;
  fee: BondDecimal;
  repaysInFull: boolean;
}

export interface ArrangementCashDelta {
  date: string;
  component: ArrangementCashFlowComponent;
  original: BondDecimal;
  amended: BondDecimal;
  delta: BondDecimal;
}

/** The contractual projection beside stated hypothetical prepayments; never a confirmed prepayment. */
export interface FinancialArrangementPrepaymentScenario {
  definitionHash: string;
  asOfDate: string;
  application: ArrangementPrepaymentApplication | null;
  discountRateFraction: BondDecimal | null;
  methodology: string;
  contractual: ArrangementPrepaymentProjection | null;
  prepaid: ArrangementPrepaymentProjection | null;
  applied: ArrangementPrepaymentApplied[];
  deltas: ArrangementCashDelta[];
  interestDelta: BondDecimal | null;
  feesDelta: BondDecimal | null;
  totalPaymentsDelta: BondDecimal | null;
  presentValueDelta: BondDecimal | null;
  weightedAverageLifeDeltaYears: BondDecimal | null;
  contractualFinalPaymentDate: string | null;
  prepaidFinalPaymentDate: string | null;
  diagnostics: ArrangementDiagnostic[];
  isHypothetical: boolean;
  isConfirmedPrepayment: boolean;
  isFairValue: boolean;
  isPostable: boolean;
  grantsTransactionAuthority: boolean;
  isCalculated: boolean;
}
