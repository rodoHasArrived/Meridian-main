import { describe, expect, it } from "vitest";
import { buildManualJournalLifecycleCommands } from "@/screens/accounting-screen.journal-lifecycle";
import type { ManualJournalEntryDraft } from "@/types";

function rejectReason(status: string, code: string) {
  const draft = {
    status, imbalance: 0, evidenceLinks: ["evidence://statement"],
    validationIssues: [{ code, severity: "Critical", message: "Already recorded.", target: "bankMovement", suggestedAction: "Reject it." }]
  } as unknown as ManualJournalEntryDraft;
  return buildManualJournalLifecycleCommands(draft, null).find((command) => command.action === "Reject")?.disabledReason;
}

describe("rejecting a draft whose bank transaction is already recorded", () => {
  it.each(["Draft", "NeedsFix", "Approved"])("allows it from %s", (status) => {
    expect(rejectReason(status, "manual-je.bank-movement-duplicate")).toBeNull();
  });

  it("still requires submission for any other problem", () => {
    expect(rejectReason("NeedsFix", "manual-je.unbalanced")).toContain("Requires Submitted status");
    expect(rejectReason("Posted", "manual-je.bank-movement-duplicate")).toContain("Requires Submitted status");
  });
});
