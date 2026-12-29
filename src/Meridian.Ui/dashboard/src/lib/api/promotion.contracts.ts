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
  runBudget?: StrategyRunBudget;
  liveAuthorization?: {
    expectedStrategyArtifactId: string;
    allowedSymbols: string[];
    maxOrderNotional: number;
    currency: "USD";
    expiresAt: string;
  };
}

/** One run's share of its account. Without it only the account-wide limits apply. */
export interface StrategyRunBudget {
  maxGrossNotional: number;
  maxLoss: number;
  maxCumulativeNotional?: number | null;
}

export interface RejectPromotionRequest {
  runId: string;
  reason: string;
  rejectedBy?: string;
  reviewNotes?: string;
  manualOverrideId?: string;
}
