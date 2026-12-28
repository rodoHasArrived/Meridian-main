import type { BondDecimal } from "./bond-analytics.types";
import type { RateScenario } from "./contractual-cash-flow.types";
import type {
  ArrangementDiagnostic,
  ArrangementPerspective,
  FinancialArrangementComparison,
  FinancialArrangementDefinition
} from "./financial-arrangement.types";

/** Mirrors Meridian.Contracts.CashFlows.Arrangements.FinancialArrangementObligations; every read is hypothetical. */
export interface ArrangementPeriodAmounts { interest: BondDecimal; principal: BondDecimal; fees: BondDecimal; net: BondDecimal }

export interface ArrangementPeriodComparisonRow {
  date: string;
  amounts: ArrangementPeriodAmounts[];
  deltas: (ArrangementPeriodAmounts | null)[];
  cumulativeNetDelta: (BondDecimal | null)[];
}

export interface ArrangementPeriodReconciliation {
  alternativeIndex: number;
  name: string;
  interestDelta: BondDecimal;
  principalDelta: BondDecimal;
  feesDelta: BondDecimal;
  netDelta: BondDecimal;
  totalsPaymentsDelta: BondDecimal;
  reconciles: boolean;
  firstDivergenceDate: string | null;
  cumulativeSignChanges: string[];
  largestCumulativeExcess: BondDecimal;
  largestCumulativeExcessDate: string | null;
  largestCumulativeShortfall: BondDecimal;
  largestCumulativeShortfallDate: string | null;
}

export interface FinancialArrangementPeriodComparison {
  summary: FinancialArrangementComparison;
  periods: ArrangementPeriodComparisonRow[];
  reconciliations: ArrangementPeriodReconciliation[];
  methodology: string;
  diagnostics: ArrangementDiagnostic[];
  isHypothetical: boolean;
  isFairValue: boolean;
  isComplete: boolean;
}

export type ArrangementLadderBucket = "Month" | "Quarter" | "Year";
export type ArrangementObligationCertainty = "Contractual" | "ProjectedFromCurve" | "ProjectedFromAssumedDraws";
export type ArrangementObligationComponent = "Advance" | "Interest" | "Principal" | "Fee";

export interface FinancialArrangementObligationLadderRequest {
  arrangements: FinancialArrangementDefinition[];
  asOfDate: string;
  bucket?: ArrangementLadderBucket;
  rateScenario?: RateScenario;
}

export interface ArrangementLadderRow {
  currency: string;
  bucketStart: string;
  bucketEnd: string;
  certainty: ArrangementObligationCertainty;
  advances: BondDecimal;
  interest: BondDecimal;
  principal: BondDecimal;
  fees: BondDecimal;
  receipts: BondDecimal;
  payments: BondDecimal;
  lineCount: number;
  net: BondDecimal;
}

export interface ArrangementLadderCurrencyTotal {
  currency: string;
  contractualNet: BondDecimal;
  projectedNet: BondDecimal;
  receipts: BondDecimal;
  payments: BondDecimal;
  net: BondDecimal;
}

export interface ArrangementLadderSource {
  index: number;
  name: string;
  definitionHash: string;
  currency: string;
  perspective: ArrangementPerspective;
  included: boolean;
  advanceAmount: BondDecimal | null;
  netCash: BondDecimal | null;
  reconciles: boolean;
  excludedContingencies: string[];
  diagnostics: ArrangementDiagnostic[];
}

export interface FinancialArrangementObligationLadder {
  asOfDate: string | null;
  bucket: ArrangementLadderBucket;
  rows: ArrangementLadderRow[];
  currencyTotals: ArrangementLadderCurrencyTotal[];
  sources: ArrangementLadderSource[];
  methodology: string;
  diagnostics: ArrangementDiagnostic[];
  isHypothetical: boolean;
  isSettledCash: boolean;
  isFairValue: boolean;
  grantsTransactionAuthority: boolean;
  isComplete: boolean;
}

export interface ArrangementFunding {
  currency: string;
  date: string;
  amount: string;
}

export interface ArrangementCoverage {
  ladder: FinancialArrangementObligationLadder;
  diagnostics: ArrangementDiagnostic[];
  methodology: string;
  isComplete: boolean;
  currencies: {
    currency: string;
    firstShortfall: string | null;
    peakShortfallDate: string | null;
    additionalOpeningCash: string;
    days: {
      date: string;
      funding: string;
      interest: string;
      principal: string;
      fees: string;
      contractual: string;
      projectedFromCurve: string;
      projectedFromAssumedDraws: string;
      headroom: string;
      extraCashIfFundingMissed: string | null;
    }[];
  }[];
}
