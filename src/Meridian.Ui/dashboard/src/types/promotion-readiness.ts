/** Server-owned answer to "what would an approval of this run be refused for?". Not a decision. */
export type PromotionReadinessStatus = "Passed" | "Blocked";
export type PromotionReadinessEvidenceState = "Missing" | "Invalid" | "Accepted";

export interface PromotionReadinessGate {
  code: string;
  label: string;
  status: PromotionReadinessStatus;
  reasons: string[];
}

export interface PromotionReadinessItem {
  item: string;
  acknowledged: boolean;
  evidence: PromotionReadinessEvidenceState;
  evidenceReference: string | null;
  problems: string[];
  ready: boolean;
}

export interface PromotionApprovalReadiness {
  runId: string;
  found: boolean;
  sourceMode: string | null;
  targetMode: string | null;
  canApprove: boolean;
  firstBlocker: string | null;
  gates: PromotionReadinessGate[];
  items: PromotionReadinessItem[];
  unusedEvidenceReferences: string[];
  /** When the server ran the checks. Overrides, breakers and trust evidence can change after it. */
  checkedAt: string;
}
