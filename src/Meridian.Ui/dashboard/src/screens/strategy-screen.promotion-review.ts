import type { ApprovePromotionRequest } from "@/lib/api";
import { evidenceWorkbenchPath } from "@/lib/workspace";
import type { PromotionDisclosure, PromotionEvaluationResult } from "@/types";
import { humanizePromotionItem } from "@/screens/trading-screen.promotion-readiness";

/**
 * The reviewer's part of a Backtest -> Paper approval: their own rationale, a separate
 * confirmation of each checklist item with the evidence it relies on, and the warnings they
 * acknowledged. The server decides which items and warnings there are; nothing here fills in an
 * answer on the reviewer's behalf.
 */
export type PromoteState = "idle" | "evaluating" | "evaluated" | "approving" | "done";

export interface PromotionItemReviewDraft {
  confirmed: boolean;
  evidenceReference: string;
  note: string;
}

export interface PromotionReviewDraft {
  rationale: string;
  reviewNotes: string;
  items: Record<string, PromotionItemReviewDraft>;
  acknowledgedDisclosures: string[];
}

export interface PromotionReviewBlocker {
  id: string;
  text: string;
  action: { label: string; href: string } | null;
}

export interface PromotionReviewItemRow extends PromotionItemReviewDraft {
  item: string;
  label: string;
  question: string;
}

export interface StrategyPromotionApprovalFormState {
  rationale: string;
  reviewNotes: string;
  items: PromotionReviewItemRow[];
  evidenceOptions: string[];
  disclosures: Array<PromotionDisclosure & { acknowledged: boolean }>;
  /** Locks every input while a decision is being written; null when the reviewer can edit. */
  lockedReason: string | null;
  canSubmit: boolean;
  disabledReason: string | null;
  submitLabel: string;
  submitAriaLabel: string;
  cancelLabel: string;
  cancelAriaLabel: string;
  cancelDisabled: boolean;
  cancelDisabledReason: string | null;
}

export const emptyPromotionReviewDraft: PromotionReviewDraft = {
  rationale: "", reviewNotes: "", items: {}, acknowledgedDisclosures: []
};

const ITEM_QUESTIONS: Record<string, string> = {
  DK1_TRUST_PACKET_REVIEWED: "The market data behind this run is trustworthy enough to paper trade.",
  RUN_LINEAGE_REVIEWED: "This run's strategy version, parameters and dataset are the ones I mean to promote.",
  PORTFOLIO_LEDGER_CONTINUITY_REVIEWED: "The run's portfolio and ledger agree with each other.",
  RISK_CONTROLS_REVIEWED: "The risk limits that will apply in paper trading are in place."
};

const LOCKED = "Promotion approval is already running; wait before changing the review.";

/** Confirmations start empty. Evidence is preselected only when there is nothing to choose between. */
export function startPromotionReview(evaluation: PromotionEvaluationResult): PromotionReviewDraft {
  const options = evaluation.citableEvidenceReferences ?? [];
  const evidenceReference = options.length === 1 ? options[0]! : "";
  return {
    ...emptyPromotionReviewDraft,
    items: Object.fromEntries((evaluation.checklistItems ?? []).map((item) => [item, { confirmed: false, evidenceReference, note: "" }]))
  };
}

/** Reasons this run cannot be approved whatever the reviewer enters, known as soon as it is evaluated. */
export function buildPromotionReviewBlockers(evaluation: PromotionEvaluationResult): PromotionReviewBlocker[] {
  const reported = evaluation.approvalBlockers;
  if (!reported || !evaluation.checklistItems?.length || !evaluation.disclosures) {
    // An answer without the review details is incomplete, never "nothing to review".
    return evaluation.isEligible
      ? [{ id: "review-unavailable", text: "The evaluation did not include what to review. Evaluate the run again.", action: null }]
      : [];
  }
  return reported.map((blocker) => ({
    id: blocker.code,
    text: blocker.message,
    action: blocker.code === "EVIDENCE_REFERENCE_MISSING"
      ? { label: "Open Evidence Workbench for this run", href: evidenceWorkbenchPath("strategy-run", evaluation.runId) }
      : null
  }));
}

/** The first thing still missing from the review, or null when it is complete. */
export function findIncompletePromotionReview(
  evaluation: PromotionEvaluationResult | null,
  draft: PromotionReviewDraft
): string | null {
  if (!evaluation) return "Evaluate an eligible completed backtest before approving Paper promotion.";
  if (!evaluation.isEligible) return "The selected strategy run is not eligible for Paper promotion.";
  const blocker = buildPromotionReviewBlockers(evaluation)[0];
  if (blocker) return blocker.text;
  const unread = (evaluation.disclosures ?? []).find((disclosure) =>
    disclosure.requiresAcknowledgement && !draft.acknowledgedDisclosures.includes(disclosure.id));
  if (unread) return `Acknowledge "${unread.title}" before approving.`;
  for (const item of evaluation.checklistItems ?? []) {
    const review = draft.items[item];
    if (!review?.confirmed) return `Confirm "${humanizePromotionItem(item)}" before approving.`;
    if (!evaluation.citableEvidenceReferences?.includes(review.evidenceReference)) {
      return `Choose the evidence you relied on for "${humanizePromotionItem(item)}".`;
    }
  }
  return draft.rationale.trim() ? null : "Write why this strategy should start paper trading.";
}

export function buildPromotionApprovalForm({
  evaluation,
  promoteState,
  draft
}: {
  evaluation: PromotionEvaluationResult | null;
  promoteState: PromoteState;
  draft: PromotionReviewDraft;
}): StrategyPromotionApprovalFormState {
  const approving = promoteState === "approving";
  const disabledReason = approving
    ? "Promotion approval is already running."
    : promoteState !== "evaluated"
      ? "Evaluate an eligible completed backtest before approving Paper promotion."
      : findIncompletePromotionReview(evaluation, draft);
  const cancelDisabledReason = approving
    ? "Promotion approval is already running; wait for the durable decision before closing review."
    : null;
  return {
    rationale: draft.rationale,
    reviewNotes: draft.reviewNotes,
    items: (evaluation?.checklistItems ?? []).map((item) => ({
      item,
      label: humanizePromotionItem(item),
      question: ITEM_QUESTIONS[item] ?? humanizePromotionItem(item),
      ...(draft.items[item] ?? { confirmed: false, evidenceReference: "", note: "" })
    })),
    evidenceOptions: evaluation?.citableEvidenceReferences ?? [],
    disclosures: (evaluation?.disclosures ?? []).map((disclosure) => ({
      ...disclosure, acknowledged: draft.acknowledgedDisclosures.includes(disclosure.id)
    })),
    lockedReason: approving ? LOCKED : null,
    canSubmit: disabledReason === null,
    disabledReason,
    submitLabel: approving ? "Approving Paper promotion..." : "Approve Paper promotion",
    submitAriaLabel: disabledReason
      ? `Approve Paper promotion unavailable: ${disabledReason}`
      : "Approve Paper promotion from selected strategy run",
    cancelLabel: "Cancel",
    cancelAriaLabel: cancelDisabledReason ?? "Cancel Paper promotion review",
    cancelDisabled: approving,
    cancelDisabledReason
  };
}

export function buildPaperPromotionApprovalRequest(
  sourceRunId: string,
  evaluation: PromotionEvaluationResult,
  draft: PromotionReviewDraft
): ApprovePromotionRequest {
  const runId = sourceRunId.trim();
  if (!runId || evaluation.runId !== runId) {
    throw new Error("The evaluation does not match the selected run. Evaluate it again.");
  }
  const incomplete = findIncompletePromotionReview(evaluation, draft);
  if (incomplete) throw new Error(incomplete);

  const items = evaluation.checklistItems ?? [];
  return {
    runId,
    approvalReason: draft.rationale.trim(),
    reviewNotes: draft.reviewNotes.trim() || undefined,
    approvalChecklist: [...items],
    evidenceReferences: items.map((item) => `${item}:${draft.items[item]!.evidenceReference}`),
    checklistReviews: items.map((item) => ({
      item,
      evidenceReference: draft.items[item]!.evidenceReference,
      note: draft.items[item]!.note.trim() || undefined
    })),
    acknowledgedDisclosures: draft.acknowledgedDisclosures
  };
}

export function toggleAcknowledgement(acknowledged: string[], id: string, checked: boolean): string[] {
  const others = acknowledged.filter((candidate) => candidate !== id);
  return checked ? [...others, id] : others;
}
