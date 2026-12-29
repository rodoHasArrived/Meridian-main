import { screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { renderWithRouter } from "@/test/render";
import { eligiblePromotionEvaluation, PROMOTION_CHECKS, PROMOTION_EVIDENCE } from "@/test/promotion-evaluation";
import type { PromotionDisclosure, PromotionEvaluationResult } from "@/types";
import {
  buildPaperPromotionApprovalRequest,
  buildPromotionApprovalForm,
  buildPromotionReviewBlockers,
  findIncompletePromotionReview,
  startPromotionReview,
  type PromotionReviewDraft
} from "./strategy-screen.promotion-review";
import { PromotionReviewBlockers, PromotionReviewForm } from "./strategy-screen.promotion-review-form";

const OTHER_EVIDENCE = "evidence://evidence-vault/ev-89abcdef0123456789abcdef";
const warning: PromotionDisclosure = {
  id: "DATA_QUALITY:1a2b3c", code: "DATA_QUALITY", severity: "warning", title: "Some fills used questionable market data",
  detail: "3 fills used gap-filled bars.", requiresAcknowledgement: true
};

function confirmAll(evaluation: PromotionEvaluationResult, change: Partial<PromotionReviewDraft> = {}): PromotionReviewDraft {
  const draft = startPromotionReview(evaluation);
  return {
    ...draft,
    rationale: "Stable across both regimes.",
    items: Object.fromEntries(Object.entries(draft.items).map(([item, review]) => [item, { ...review, confirmed: true }])),
    ...change
  };
}

it("starts with nothing confirmed and names what is still missing, one step at a time", () => {
  const evaluation = eligiblePromotionEvaluation({ disclosures: [warning] });
  const draft = startPromotionReview(evaluation);

  expect(Object.values(draft.items).every((item) => !item.confirmed)).toBe(true);
  expect(findIncompletePromotionReview(evaluation, draft)).toBe('Acknowledge "Some fills used questionable market data" before approving.');
  expect(findIncompletePromotionReview(evaluation, { ...draft, acknowledgedDisclosures: [warning.id] })).toMatch(/^Confirm "/);
  expect(findIncompletePromotionReview(evaluation, confirmAll(evaluation, { acknowledgedDisclosures: [warning.id], rationale: "  " })))
    .toBe("Write why this strategy should start paper trading.");
  expect(findIncompletePromotionReview(evaluation, confirmAll(evaluation, { acknowledgedDisclosures: [warning.id] }))).toBeNull();
});

it("submits the reviewer's own words and each item with the evidence chosen for it", () => {
  const evaluation = eligiblePromotionEvaluation({ citableEvidenceReferences: [PROMOTION_EVIDENCE, OTHER_EVIDENCE] });
  const draft = confirmAll(evaluation);
  // With two documents to choose from, neither is assumed.
  expect(findIncompletePromotionReview(evaluation, draft)).toMatch(/^Choose the evidence you relied on/);
  for (const item of PROMOTION_CHECKS) draft.items[item]!.evidenceReference = PROMOTION_EVIDENCE;
  draft.items.RISK_CONTROLS_REVIEWED = { confirmed: true, evidenceReference: OTHER_EVIDENCE, note: " Limits match the mandate. " };

  const request = buildPaperPromotionApprovalRequest("run-2", evaluation, draft);

  expect(request.approvalReason).toBe("Stable across both regimes.");
  expect(request.reviewNotes).toBeUndefined();
  expect(request.approvalChecklist).toEqual(PROMOTION_CHECKS);
  expect(request.evidenceReferences).toEqual([
    `DK1_TRUST_PACKET_REVIEWED:${PROMOTION_EVIDENCE}`,
    `RUN_LINEAGE_REVIEWED:${PROMOTION_EVIDENCE}`,
    `PORTFOLIO_LEDGER_CONTINUITY_REVIEWED:${PROMOTION_EVIDENCE}`,
    `RISK_CONTROLS_REVIEWED:${OTHER_EVIDENCE}`
  ]);
  expect(request.checklistReviews?.[3]).toEqual({
    item: "RISK_CONTROLS_REVIEWED", evidenceReference: OTHER_EVIDENCE, note: "Limits match the mandate."
  });
  expect(request.acknowledgedDisclosures).toEqual([]);
});

it("refuses to build a request for another run or from an evaluation without its review details", () => {
  const evaluation = eligiblePromotionEvaluation();
  expect(() => buildPaperPromotionApprovalRequest("run-9", evaluation, confirmAll(evaluation))).toThrow(/does not match the selected run/);

  const incomplete = eligiblePromotionEvaluation({ approvalBlockers: undefined });
  expect(buildPromotionReviewBlockers(incomplete)[0]?.text).toMatch(/Evaluate the run again/);
  expect(() => buildPaperPromotionApprovalRequest("run-2", incomplete, confirmAll(incomplete))).toThrow(/Evaluate the run again/);
});

it("does not offer an item evidence the run did not record", () => {
  const evaluation = eligiblePromotionEvaluation();
  const draft = confirmAll(evaluation);
  draft.items.RUN_LINEAGE_REVIEWED!.evidenceReference = OTHER_EVIDENCE;
  expect(findIncompletePromotionReview(evaluation, draft)).toMatch(/^Choose the evidence/);
});

it("links a missing evidence reference to the workbench for the same run", () => {
  const blockers = buildPromotionReviewBlockers(eligiblePromotionEvaluation({
    citableEvidenceReferences: [],
    approvalBlockers: [{ code: "EVIDENCE_REFERENCE_MISSING", message: "This run recorded no Evidence Vault reference." }]
  }));
  renderWithRouter(<PromotionReviewBlockers blockers={blockers} />);

  expect(screen.getByText(/recorded no Evidence Vault reference/)).toBeInTheDocument();
  expect(screen.getByRole("link", { name: "Open Evidence Workbench for this run" }))
    .toHaveAttribute("href", expect.stringContaining("run-2"));
});

it("lets the reviewer complete the form item by item", async () => {
  const evaluation = eligiblePromotionEvaluation({ disclosures: [warning] });
  const submit = vi.fn();
  function Harness() {
    const [draft, setDraft] = useState(() => startPromotionReview(evaluation));
    return (
      <PromotionReviewForm
        form={buildPromotionApprovalForm({ evaluation, promoteState: "evaluated", draft })}
        onChange={(update) => setDraft(update)}
        onSubmit={() => submit(buildPaperPromotionApprovalRequest("run-2", evaluation, draft))}
        onCancel={vi.fn()}
      />
    );
  }
  const user = userEvent.setup();
  renderWithRouter(<Harness />);

  expect(screen.getByText("3 fills used gap-filled bars.")).toBeInTheDocument();
  await user.click(screen.getByRole("checkbox", { name: /I have taken this into account/ }));
  const checks = screen.getAllByRole("checkbox", { name: /^Confirm / });
  expect(checks).toHaveLength(4);
  for (const check of checks) await user.click(check);
  expect(screen.getByRole("button", { name: /Approve Paper promotion unavailable: Write why/ })).toBeDisabled();
  await user.type(screen.getByLabelText("Why this strategy should start paper trading"), "Holds up out of sample.");
  await user.click(screen.getByRole("button", { name: "Approve Paper promotion from selected strategy run" }));

  expect(submit).toHaveBeenCalledWith(expect.objectContaining({
    approvalReason: "Holds up out of sample.", acknowledgedDisclosures: [warning.id]
  }));
});

it("locks every input while the decision is being written", () => {
  const evaluation = eligiblePromotionEvaluation({ disclosures: [warning] });
  renderWithRouter(
    <PromotionReviewForm
      form={buildPromotionApprovalForm({
        evaluation, promoteState: "approving", draft: confirmAll(evaluation, { acknowledgedDisclosures: [warning.id] })
      })}
      onChange={vi.fn()} onSubmit={vi.fn()} onCancel={vi.fn()}
    />
  );
  for (const input of [...screen.getAllByRole("checkbox"), ...screen.getAllByRole("textbox"), ...screen.getAllByRole("button")]) {
    expect(input).toBeDisabled();
  }
});
