// @vitest-environment node
import { describe, expect, it } from "vitest";
import { buildReleaseConsequenceFields } from "@/screens/report-run-release-review";
import type { GovernedReportingRun } from "@/types/reporting-governance";

const authority = { actorId: "checker-1" } as GovernedReportingRun["creationAuthority"];
const baseRun = { access: { mode: "Restricted", principals: [] }, approval: null } as unknown as GovernedReportingRun;
const valueOf = (run: GovernedReportingRun, label: string) =>
  buildReleaseConsequenceFields(run, null, 0).find((field) => field.label === label)?.value;

describe("release consequence fields", () => {
  it("shows the approver's note and the review evidence the approval was bound to, not the receipt text", () => {
    const reviewId = "e".repeat(64);
    const run = { ...baseRun, approval: { authority, approvedAtUtc: "2026-07-16T09:00:00Z",
      decisionNote: `Checked.\nreview-evidence:${reviewId};run:run-1;version:7;materiality:MaterialException;policy:p@v1`,
      operatorNote: "Checked.",
      reviewEvidence: { reviewId, reviewedVersion: 7, materialityOutcome: "MaterialException", materialityPolicy: "p@v1" } } } as GovernedReportingRun;
    expect(valueOf(run, "Approval note")).toBe("Checked.");
    expect(valueOf(run, "Approved review evidence")).toBe("Version 7 · material exception");
    expect(valueOf(run, "Approved review ID")).toBe(reviewId);
  });

  it("says plainly when the approval bound no review evidence", () => {
    const run = { ...baseRun, approval: { authority, approvedAtUtc: "2026-07-16T09:00:00Z", decisionNote: "Legacy approval." } } as GovernedReportingRun;
    expect(valueOf(run, "Approval note")).toBe("Legacy approval.");
    expect(valueOf(run, "Approved review evidence")).toBe("No review evidence bound to the approval");
    expect(valueOf(run, "Approved review ID")).toBeUndefined();
    expect(valueOf(baseRun, "Approved review evidence")).toBe("Not approved");
  });
});
