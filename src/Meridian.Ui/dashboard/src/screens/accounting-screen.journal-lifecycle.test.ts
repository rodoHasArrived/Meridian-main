import { describe, expect, it } from "vitest";
import { buildManualJournalLifecycleCommands } from "@/screens/accounting-screen.journal-lifecycle";
import type { ManualJournalEntryDraft } from "@/types";

function rejectReason(status: string, code: string, bankMovement: object | null = {}) {
  const draft = {
    status, bankMovement, imbalance: 0, evidenceLinks: ["evidence://statement"],
    validationIssues: [{ code, severity: "Critical", message: "Already recorded.", target: "bankMovement", suggestedAction: "Reject it." }]
  } as unknown as ManualJournalEntryDraft;
  return buildManualJournalLifecycleCommands(draft, null).find((command) => command.action === "Reject")?.disabledReason;
}

describe("rejecting a bank draft that can no longer be posted", () => {
  it.each(["Draft", "NeedsFix", "Approved"].flatMap((status) => [
    "manual-je.bank-movement-duplicate",
    "manual-je.capital-authority-required",
    "manual-je.bank-payable-changed",
    "manual-je.bank-payable-entity",
    "manual-je.bank-loan-changed",
    "manual-je.bank-loan-entity"
  ].map((code) => [status, code])))("allows it from %s with %s", (status, code) => {
    expect(rejectReason(status, code)).toBeNull();
    expect(rejectReason(status, code, null)).toContain("Requires Submitted status");
  });

  it("still requires submission for any other problem", () => {
    expect(rejectReason("NeedsFix", "manual-je.unbalanced")).toContain("Requires Submitted status");
    expect(rejectReason("Posted", "manual-je.bank-movement-duplicate")).toContain("Requires Submitted status");
  });
});
