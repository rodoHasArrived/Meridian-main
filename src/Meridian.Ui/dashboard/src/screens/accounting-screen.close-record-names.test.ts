import { describe, expect, it } from "vitest";
import { buildCloseIssueNaming } from "@/screens/accounting-screen.close-record-names";
import type { AccountingReportPackageBundle, ClosePeriodPlan } from "@/types";

const requestId = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";
const closePlan = {
  closePlanId: "close-plan-202601",
  periodId: "2026-01",
  tasks: [{ taskId: "task-nav", displayName: "Finalize NAV package" }],
  lateAdjustments: [{ requestId, amount: 15000, currency: "USD" }]
} as unknown as ClosePeriodPlan;
const bundle = {
  financialStatements: { packageId: "accounting-report-package-default-fund-2026-01", periodId: "2026-01" }
} as unknown as AccountingReportPackageBundle;

describe("close record names", () => {
  const naming = buildCloseIssueNaming(closePlan, [bundle]);

  it("names every record an issue can point at instead of showing its ID", () => {
    expect(naming.targetLabel("close-plan-202601")).toBe("Close plan for 2026-01");
    expect(naming.targetLabel("task-nav")).toBe("Finalize NAV package");
    expect(naming.targetLabel(requestId)).toBe("Late adjustment of +$15,000.00 USD");
    expect(naming.targetLabel(bundle.financialStatements.packageId)).toBe("Report package for 2026-01");
    expect(naming.targetLabel("something-else-1")).toBe("Related record");
    expect(naming.targetLabel(null)).toBe("No target");
  });

  it("replaces the request ID the server quotes in its materiality warning", () => {
    expect(naming.message(`Late adjustment '${requestId}' exceeds the materiality policy and requires Controller approval.`))
      .toBe("Late adjustment of +$15,000.00 USD exceeds the materiality policy and requires Controller approval.");
    expect(naming.message("The close period is not locked.")).toBe("The close period is not locked.");
  });
});
