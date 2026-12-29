import type { BondDecimal } from "./bond-analytics.types";
import type { CashFlowCurvePin, RateScenario } from "./contractual-cash-flow.types";
import type { ArrangementDiagnostic, ArrangementRateUnit, FinancialArrangementDefinition } from "./financial-arrangement.types";

/** Mirrors Meridian.Contracts.CashFlows.Arrangements.FinancialArrangementBreakEven; every result is hypothetical. */
export type ArrangementBreakEvenTerm = "FixedRate" | "FloatingSpread" | "UpfrontFee";

export interface FinancialArrangementBreakEvenRequest {
  baseline: FinancialArrangementDefinition;
  alternative: FinancialArrangementDefinition;
  term: ArrangementBreakEvenTerm;
  discountRate: string | number | null;
  discountRateUnit: ArrangementRateUnit | null;
  knowledgeCutoff?: string | null;
  rateScenario?: RateScenario;
  curvePins?: CashFlowCurvePin[] | null;
}

export interface FinancialArrangementBreakEven {
  term: ArrangementBreakEvenTerm;
  /** The alternative's rate unit for a rate or spread; the currency for an upfront fee. */
  unit: string | null;
  statedValue: BondDecimal | null;
  solvedValue: BondDecimal | null;
  changeFromStated: BondDecimal | null;
  asOfDate: string | null;
  discountRateFraction: BondDecimal | null;
  baselinePresentValue: BondDecimal | null;
  alternativePresentValue: BondDecimal | null;
  achievedPresentValue: BondDecimal | null;
  residual: BondDecimal | null;
  tolerance: BondDecimal | null;
  solvedDefinition: FinancialArrangementDefinition | null;
  solvedDefinitionHash: string | null;
  evaluations: number;
  methodology: string;
  diagnostics: ArrangementDiagnostic[];
  isHypothetical: true;
  isFairValue: false;
  isSolved: boolean;
}
