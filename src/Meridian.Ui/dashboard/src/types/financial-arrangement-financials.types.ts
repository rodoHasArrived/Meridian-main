import type { BondDecimal } from "./bond-analytics.types";
import type { CashFlowCurvePin } from "./contractual-cash-flow.types";
import type { ArrangementCashFlowComponent, ArrangementDiagnostic, FinancialArrangementDefinition } from "./financial-arrangement.types";

/** One pinned Discount curve plus a stated credit spread. Both are always sent; a zero spread is still stated. */
export interface ArrangementDiscountBasis { discountCurve: CashFlowCurvePin; creditSpreadBps: string; creditSpreadSource: string }
export interface ArrangementValuationRequest {
  definition: FinancialArrangementDefinition;
  valuationDate: string;
  basis: ArrangementDiscountBasis;
  curvePins?: CashFlowCurvePin[] | null;
  keyRateTenorsYears?: number[] | null;
}
export interface ArrangementRiskMeasures {
  dv01: BondDecimal;
  spreadDv01: BondDecimal;
  effectiveDuration: BondDecimal | null;
  spreadDuration: BondDecimal | null;
  convexity: BondDecimal | null;
  valueUp100: BondDecimal;
  valueDown100: BondDecimal;
  keyRates: { tenor: string; date: string; dv01: BondDecimal }[];
}
/** `isCompleteEstimate` is false whenever `excludedValue` names something with value that is left out. */
export interface ArrangementValuation {
  name: string;
  currency: string;
  valuationDate: string;
  value: BondDecimal | null;
  accruedInterest: BondDecimal | null;
  cleanValue: BondDecimal | null;
  outstandingPrincipal: BondDecimal | null;
  cleanPricePercentOfOutstanding: BondDecimal | null;
  cashDueOnValuationDate: BondDecimal;
  undrawnCommitment: BondDecimal;
  discountCurve: { curveKey: string; curveVersionId: string; version: number; asOf: string; contentSha256: string } | null;
  creditSpreadBps: BondDecimal;
  creditSpreadSource: string;
  excludedValue: string[];
  lines: { date: string; component: ArrangementCashFlowComponent; componentId: string; amount: BondDecimal; discountFactor: BondDecimal; presentValue: BondDecimal }[];
  risk: ArrangementRiskMeasures | null;
  diagnostics: ArrangementDiagnostic[];
  methodology: string;
  isCalculated: boolean;
  isCompleteEstimate: boolean;
}

export interface ArrangementMaturityBucket { year: number; principal: BondDecimal; sharePercent: BondDecimal }
export interface ArrangementCurrencyRisk {
  currency: string;
  netValue: BondDecimal;
  netDv01: BondDecimal;
  netSpreadDv01: BondDecimal;
  lentOutstanding: BondDecimal;
  borrowedOutstanding: BondDecimal;
  undrawnCommitmentToLend: BondDecimal;
  largestLendingSharePercent: BondDecimal | null;
  lendingMaturities: ArrangementMaturityBucket[];
  borrowingMaturities: ArrangementMaturityBucket[];
}
export interface ArrangementPortfolioRisk {
  arrangements: ArrangementValuation[];
  currencies: ArrangementCurrencyRisk[];
  diagnostics: ArrangementDiagnostic[];
  methodology: string;
  isComplete: boolean;
}

export type ArrangementFeeTreatment = "EffectiveInterest" | "AsIncurred";
export interface ArrangementAccountingRequest {
  definition: FinancialArrangementDefinition;
  policyReference: string;
  feeElections: { feeId: string; treatment: ArrangementFeeTreatment }[];
}
export interface ArrangementAccountingPreview {
  policyReference: string;
  nominalAnnualYield: BondDecimal | null;
  initialCarryingAmount: BondDecimal | null;
  totalEffectiveInterest: BondDecimal;
  totalContractualInterest: BondDecimal;
  totalAmortization: BondDecimal;
  feesAsIncurred: BondDecimal;
  schedule: {
    periodStart: string; periodEnd: string; openingCarryingAmount: BondDecimal; effectiveInterest: BondDecimal; contractualInterest: BondDecimal;
    amortization: BondDecimal; cashReceived: BondDecimal; closingCarryingAmount: BondDecimal; contractualPrincipal: BondDecimal; unamortizedDeferral: BondDecimal;
  }[];
  entries: { date: string; description: string; lines: { accountRole: string; debit: BondDecimal; credit: BondDecimal; hasRegisteredRole: boolean }[] }[];
  unresolved: string[];
  diagnostics: ArrangementDiagnostic[];
  methodology: string;
  isCalculated: boolean;
}
