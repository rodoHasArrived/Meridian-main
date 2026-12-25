import type { PromotionChecklistReview } from "@/types";

export interface ApprovePromotionRequest {
  runId: string;
  /** Informational only; the server replaces this value with the authenticated actor. */
  approvedBy?: string;
  approvalReason: string;
  approvalChecklist?: string[];
  evidenceReferences?: string[];
  reviewNotes?: string;
  manualOverrideId?: string;
  /** One entry per checklist item. Leaving it out records that no item-level review was given. */
  checklistReviews?: PromotionChecklistReview[];
  /** Ids of the evaluation's disclosures the reviewer acknowledged. */
  acknowledgedDisclosures?: string[];
  liveAuthorization?: {
    expectedStrategyArtifactId: string;
    allowedSymbols: string[];
    maxOrderNotional: number;
    /** Optional USD ceiling on the run's own gross exposure; omitted for no run capital budget. */
    maxGrossExposure?: number;
    /** Optional USD loss limit on the run's own book; omitted for no run loss limit. */
    maxRunLoss?: number;
    currency: "USD";
    expiresAt: string;
  };
}

export interface RejectPromotionRequest {
  runId: string;
  reason: string;
  rejectedBy?: string;
  reviewNotes?: string;
  manualOverrideId?: string;
}
