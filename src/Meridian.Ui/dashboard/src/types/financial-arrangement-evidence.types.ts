import type {
  ArrangementDiagnostic,
  ArrangementPrepaymentApplication,
  ArrangementPrepaymentElection,
  ArrangementRateUnit,
  FinancialArrangementCallScenarios,
  FinancialArrangementPrepaymentScenario,
  FinancialArrangementPreview,
  FinancialArrangementPreviewRequest
} from "./financial-arrangement.types";

/** Call-scenario inputs retained with evidence; the definition, as-of date and cutoff are the packet's own. */
export interface ArrangementEvidenceCallSelection {
  exerciseDates?: string[] | null;
  discountRate?: string | number | null;
  discountRateUnit?: ArrangementRateUnit | null;
}

/** Prepayment-scenario inputs retained with evidence; the application election is required, never defaulted. */
export interface ArrangementEvidencePrepaymentSelection {
  prepayments: ArrangementPrepaymentElection[];
  application: ArrangementPrepaymentApplication;
  discountRate?: string | number | null;
  discountRateUnit?: ArrangementRateUnit | null;
}

/** Which calculated hypothetical scenarios to retain beside the preview; at least one is required by the server. */
export interface FinancialArrangementEvidenceScenarioSelection {
  calls?: ArrangementEvidenceCallSelection | null;
  prepayment?: ArrangementEvidencePrepaymentSelection | null;
}

export type FinancialArrangementEvidenceExportRequest = FinancialArrangementPreviewRequest & {
  scenarios?: FinancialArrangementEvidenceScenarioSelection | null;
};

/** Hypothetical scenarios reproduced from the packet's own terms and retained calendars and curves. */
export interface FinancialArrangementEvidenceScenarios {
  callSelection: ArrangementEvidenceCallSelection | null;
  calls: FinancialArrangementCallScenarios | null;
  prepaymentSelection: ArrangementEvidencePrepaymentSelection | null;
  prepayment: FinancialArrangementPrepaymentScenario | null;
  isHypothetical: boolean;
  isPostable: boolean;
  grantsTransactionAuthority: boolean;
}

/** A complete hypothetical calculation; imported package bytes remain the portable authority. */
export interface FinancialArrangementEvidencePacket {
  /** 1 for a preview only; 2 when hypothetical scenarios are retained beside it. */
  schemaVersion: number;
  builderVersion: string;
  /** Culture used by the saved calculation; the empty identifier denotes invariant culture. */
  calculationCulture: string;
  request: FinancialArrangementPreviewRequest & { knowledgeCutoff?: string | null };
  preview: FinancialArrangementPreview;
  contentHash: string;
  /** Present only in schema version 2 packets. */
  scenarios?: FinancialArrangementEvidenceScenarios | null;
}

/** Reproduction establishes internal consistency, not independent source verification or approval. */
export interface FinancialArrangementEvidenceReplay {
  verified: boolean;
  packet: FinancialArrangementEvidencePacket | null;
  replay: FinancialArrangementPreview | null;
  diagnostics: ArrangementDiagnostic[];
}
