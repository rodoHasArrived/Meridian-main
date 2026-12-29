import type { BondDecimal } from "./bond-analytics.types";
import type { CashFlowCurvePin } from "./contractual-cash-flow.types";
import type {
  ArrangementCashDelta,
  ArrangementCashFlowComponent,
  ArrangementCashFlowTotals,
  ArrangementDiagnostic,
  FinancialArrangementDefinition,
  FinancialArrangementPreview
} from "./financial-arrangement.types";

export type ArrangementReamortizationElection = "PreserveInstallments" | "RecastInstallments" | "StateInstallments";

/** An effective-dated amendment to one or more terms. Rates and spreads are in the definition's rate unit. */
export interface ArrangementAmendment {
  effectiveDate: string;
  reason: string;
  newRate?: BondDecimal | null;
  newMaturityDate?: string | null;
  /** Floating arrangements only; the effective date must be an accrual period start. */
  newSpread?: BondDecimal | null;
  /** Delayed-draw arrangements only: undrawn commitment cancelled on the effective date. */
  cancelCommitment?: BondDecimal | null;
  /** A new amount for one existing fee; zero ends it. */
  newFee?: { feeId: string; amount: BondDecimal } | null;
  /** The complete new floor and cap; a null bound is removed. */
  newBounds?: { floor: BondDecimal | null; cap: BondDecimal | null } | null;
  /** Required to change an amortizing maturity: how remaining principal is repaid. */
  reamortization?: { election: ArrangementReamortizationElection; installments?: { paymentDate: string; amount: BondDecimal }[] | null } | null;
}

/** One recorded amendment; `recordedOn` is when it became known, separate from when it takes effect. */
export interface ArrangementRecordedAmendment {
  revisionId: string;
  recordedOn: string;
  amendment: ArrangementAmendment;
}

export interface FinancialArrangementRevisionHistoryRequest {
  original: FinancialArrangementDefinition;
  originalRecordedOn: string;
  amendments?: ArrangementRecordedAmendment[];
  asRecordedOn?: string | null;
  /** Cash from this date; never later than an amendment's effective date. */
  asOfDate?: string | null;
  curvePins?: CashFlowCurvePin[] | null;
}

export interface ArrangementRevision {
  revisionNumber: number;
  revisionId: string;
  recordedOn: string;
  effectiveDate: string | null;
  reason: string | null;
  definition: FinancialArrangementDefinition;
  definitionHash: string;
  totals: ArrangementCashFlowTotals;
  changesFromPrior: ArrangementCashDelta[];
  effectiveBeforeRecorded: boolean;
}

export interface ArrangementGoverningRevision {
  date: string;
  component: ArrangementCashFlowComponent;
  componentId: string;
  amount: BondDecimal;
  revisionNumber: number;
  revisionId: string;
}

/** Hypothetical reconstruction: never applied, posted or a source of transaction authority. */
export interface FinancialArrangementRevisionHistory {
  revisions: ArrangementRevision[];
  asRecordedOn: string | null;
  revisionInForce: number | null;
  termsInForce: FinancialArrangementPreview | null;
  governingRevisions: ArrangementGoverningRevision[];
  diagnostics: ArrangementDiagnostic[];
  methodology: string;
  accountingImpact: string;
  isHypothetical: boolean;
  isApplied: boolean;
  isPostable: boolean;
  grantsTransactionAuthority: boolean;
  isComplete: boolean;
}
