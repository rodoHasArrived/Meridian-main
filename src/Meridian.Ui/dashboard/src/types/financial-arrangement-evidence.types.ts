import type {
  ArrangementDiagnostic,
  FinancialArrangementPreview,
  FinancialArrangementPreviewRequest
} from "./financial-arrangement.types";

/** A complete hypothetical calculation; imported package bytes remain the portable authority. */
export interface FinancialArrangementEvidencePacket {
  schemaVersion: number;
  builderVersion: string;
  /** Culture used by the saved calculation; the empty identifier denotes invariant culture. */
  calculationCulture: string;
  request: FinancialArrangementPreviewRequest & { knowledgeCutoff?: string | null };
  preview: FinancialArrangementPreview;
  contentHash: string;
}

/** Reproduction establishes internal consistency, not independent source verification or approval. */
export interface FinancialArrangementEvidenceReplay {
  verified: boolean;
  packet: FinancialArrangementEvidencePacket | null;
  replay: FinancialArrangementPreview | null;
  diagnostics: ArrangementDiagnostic[];
}
