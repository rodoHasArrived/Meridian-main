import type { BondDecimal } from "./bond-analytics.types";
import type { CashFlowCurvePin, RateScenario } from "./contractual-cash-flow.types";
import type {
  ArrangementCallScenario,
  ArrangementCashFlowLine,
  ArrangementCashFlowTotals,
  ArrangementDiagnostic,
  ArrangementRateUnit,
  FinancialArrangementDefinition
} from "./financial-arrangement.types";

/** Mirrors FinancialArrangementPutScenarios.cs and FinancialArrangementRateShifts.cs; every result is hypothetical. */
export interface ArrangementPutScenarioRequest {
  definition: FinancialArrangementDefinition;
  asOfDate?: string | null;
  exerciseDates?: string[] | null;
  discountRate?: string | number | null;
  discountRateUnit?: ArrangementRateUnit | null;
}

export interface ArrangementPutScenario {
  scenarioId: string;
  exerciseDate: string;
  putEntryStartDate: string;
  putPricePercentOfPar: BondDecimal;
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

/** The to-maturity base case beside each hypothetical holder put; never option value or a confirmed redemption. */
export interface FinancialArrangementPutScenarios {
  definitionHash: string;
  asOfDate: string;
  discountRateFraction: BondDecimal | null;
  methodology: string;
  toMaturity: ArrangementCallScenario | null;
  puts: ArrangementPutScenario[];
  diagnostics: ArrangementDiagnostic[];
  isHypothetical: boolean;
  isOptionValue: boolean;
  isFairValue: boolean;
  grantsTransactionAuthority: boolean;
}

export interface FinancialArrangementRateShiftRequest {
  definition: FinancialArrangementDefinition;
  asOfDate?: string | null;
  curvePins?: CashFlowCurvePin[] | null;
}

export type ArrangementRateBound = "None" | "Floor" | "Cap";

export interface ArrangementRateShiftPeriod {
  paymentDate: string;
  accrualStart: string | null;
  accrualEnd: string | null;
  openingBalance: BondDecimal;
  rateBasis: string;
  interest: BondDecimal;
  /** Same period calculated by the engine with the floor and cap removed. */
  unboundedInterest: BondDecimal;
  interestDeltaVsBase: BondDecimal;
  bound: ArrangementRateBound;
  /** Interest the floor adds (positive) or the cap removes (negative). */
  boundEffect: BondDecimal;
}

export interface ArrangementRateShiftScenario {
  scenario: RateScenario;
  shiftBasisPoints: number;
  calculated: boolean;
  totals: ArrangementCashFlowTotals | null;
  interestDeltaVsBase: BondDecimal | null;
  totalPaymentsDeltaVsBase: BondDecimal | null;
  boundEffect: BondDecimal | null;
  floorBindingPeriods: number;
  capBindingPeriods: number;
  periods: ArrangementRateShiftPeriod[];
  engineOutputHash: string | null;
  diagnostics: ArrangementDiagnostic[];
}

/** Deterministic parallel shifts of the projected reference rate; not a risk measure, probability or fair value. */
export interface FinancialArrangementRateShiftGrid {
  definitionHash: string;
  asOfDate: string;
  indexName: string | null;
  methodology: string;
  curveProjectedPeriods: number;
  observedFixingPeriods: number;
  scenarios: ArrangementRateShiftScenario[];
  diagnostics: ArrangementDiagnostic[];
  isHypothetical: boolean;
  isFairValue: boolean;
  isRiskMeasure: boolean;
  grantsTransactionAuthority: boolean;
}
