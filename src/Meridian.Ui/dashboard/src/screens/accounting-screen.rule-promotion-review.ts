// The review step for posting-rule promotion approval: who requested it, the server's
// approver-separation result, the approver's required notes, and a receipt read from the
// server's response. Split from accounting-screen.governance.view-model.ts (ADR-017 ratchet).
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { AccountingRulesStudioRuleRow, PostingRule } from "@/types";

export const RULE_PROMOTION_NOTES_MAX_LENGTH = 1000;

/** The server's reason this session may not approve the selected rule, or null when it may. */
export function rulePromotionSeparationReason(row: AccountingRulesStudioRuleRow | null | undefined): string | null {
  return row?.promotionApproverSeparation?.canApprove === false
    ? row.promotionApproverSeparation.reason ?? "A different approver is required."
    : null;
}

/** Why the approval notes cannot be sent, or null when they can. */
export function validateRulePromotionNotes(notes: string): string | null {
  const trimmed = notes.trim();
  if (!trimmed) return "Write approval notes; they are retained with the promotion.";
  if (trimmed.length > RULE_PROMOTION_NOTES_MAX_LENGTH) {
    return `Keep the notes to ${RULE_PROMOTION_NOTES_MAX_LENGTH} characters or fewer.`;
  }
  return null;
}

/** What the server recorded for an approved promotion. */
export interface RulePromotionReceipt {
  ruleId: string;
  ruleVersion: string;
  displayName: string;
  approvalId: string;
  requestedBy: string;
  approvedBy: string;
  approvedAtUtc: string | null;
  notes: string;
}

export function buildRulePromotionReceipt(rule: PostingRule | null | undefined): RulePromotionReceipt | null {
  const approval = rule?.promotionApproval;
  if (!rule || !approval || !approval.approvedBy) return null;
  return {
    ruleId: rule.ruleId,
    ruleVersion: rule.ruleVersion,
    displayName: rule.displayName,
    approvalId: approval.approvalId,
    requestedBy: approval.requestedBy || VALUE_STATE_LABELS.unavailable,
    approvedBy: approval.approvedBy,
    approvedAtUtc: approval.approvedAtUtc ?? null,
    notes: approval.notes ?? VALUE_STATE_LABELS.unavailable
  };
}
