import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";

import { buildRulePromotionReceipt, rulePromotionSeparationReason, validateRulePromotionNotes } from "@/screens/accounting-screen.rule-promotion-review";
import { RulePromotionReview } from "@/screens/accounting-screen.rule-promotion-review-panel";
import type { AccountingRulesStudioRuleRow, PostingRule } from "@/types";

const refusal = "An operator who authored or saved this rule version cannot approve its promotion; a different approver is required.";

describe("rule promotion review step", () => {
  it("reads the server's separation result and only that", () => {
    expect(rulePromotionSeparationReason({ promotionApproverSeparation: { canApprove: false, reason: refusal, approver: "analyst" } } as AccountingRulesStudioRuleRow)).toBe(refusal);
    expect(rulePromotionSeparationReason({ promotionApproverSeparation: { canApprove: true, reason: null, approver: "cfo" } } as AccountingRulesStudioRuleRow)).toBeNull();
    expect(rulePromotionSeparationReason({} as AccountingRulesStudioRuleRow)).toBeNull();
  });

  it("requires bounded approval notes", () => {
    expect(validateRulePromotionNotes(" ")).toContain("Write approval notes");
    expect(validateRulePromotionNotes("x".repeat(1001))).toContain("1000 characters");
    expect(validateRulePromotionNotes("Reviewed")).toBeNull();
  });

  it("builds a receipt only from a recorded approval", () => {
    const rule = { ruleId: "r", ruleVersion: "v2", displayName: "Interest", promotionApproval: null } as unknown as PostingRule;
    expect(buildRulePromotionReceipt(rule)).toBeNull();
    expect(buildRulePromotionReceipt({ ...rule, promotionApproval: {
      approvalId: "a-1", requestedBy: "analyst", requestedAtUtc: "2026-06-15T10:00:00Z", approvalState: "Approved",
      approvedBy: "cfo", approvedAtUtc: "2026-06-15T11:00:00Z", notes: "Reviewed", evidenceLinks: []
    } } as PostingRule)).toMatchObject({ requestedBy: "analyst", approvedBy: "cfo", notes: "Reviewed" });
  });

  it("shows the requester and the server's reason, and blocks approval until notes are written", async () => {
    const onApprove = vi.fn().mockResolvedValue(true);
    const user = userEvent.setup();
    const { rerender } = render(<RulePromotionReview requestedBy="analyst" canApprove={false} disabledReason={refusal} busy={false} buttonLabel="Approve rule promotion" receipt={null} onApprove={onApprove} />);
    const review = screen.getByTestId("rule-promotion-review");
    expect(review).toHaveTextContent("Requested by analyst");
    expect(review).toHaveTextContent(refusal);
    expect(within(review).getByRole("button", { name: "Approve rule promotion" })).toBeDisabled();

    rerender(<RulePromotionReview requestedBy="analyst" canApprove disabledReason={null} busy={false} buttonLabel="Approve rule promotion" receipt={null} onApprove={onApprove} />);
    const button = screen.getByRole("button", { name: "Approve rule promotion" });
    expect(button).toBeDisabled();
    await user.type(screen.getByLabelText("Promotion approval notes"), "Regression suite reviewed");
    expect(button).toBeEnabled();
    await user.click(button);
    expect(onApprove).toHaveBeenCalledWith("Regression suite reviewed");
  });

  it("keeps the notes when the approval is not recorded and clears them once it is", async () => {
    const onApprove = vi.fn().mockResolvedValueOnce(false).mockResolvedValueOnce(true);
    const user = userEvent.setup();
    render(<RulePromotionReview requestedBy="analyst" canApprove disabledReason={null} busy={false} buttonLabel="Approve rule promotion" receipt={null} onApprove={onApprove} />);
    const notes = screen.getByLabelText("Promotion approval notes");
    await user.type(notes, "Regression suite reviewed");

    await user.click(screen.getByRole("button", { name: "Approve rule promotion" }));
    expect(notes).toHaveValue("Regression suite reviewed");

    await user.click(screen.getByRole("button", { name: "Approve rule promotion" }));
    await waitFor(() => expect(notes).toHaveValue(""));
  });
});
