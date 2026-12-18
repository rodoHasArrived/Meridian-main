import type { BondDecimal } from "./bond-analytics.types";
import type {
  ArrangementCashDelta,
  ArrangementCashFlowComponent,
  ArrangementCashFlowTotals,
  ArrangementDiagnostic,
  FinancialArrangementDefinition,
  FinancialArrangementPreview
} from "./financial-arrangement.types";

/** An effective-dated amendment: a new fixed rate (in the definition's rate unit), a new bullet maturity, or both. */
export interface ArrangementAmendment {
  effectiveDate: string;
  reason: string;
  newRate?: BondDecimal | null;
  newMaturityDate?: string | null;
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
