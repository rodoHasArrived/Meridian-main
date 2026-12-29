import { formatCurrencyWithCode } from "@/lib/format";
import type { AccountingReportPackageBundle, ClosePeriodPlan, LateAdjustmentRequest } from "@/types";

/** The operator's name for a late adjustment; its request and journal IDs stay in technical details. */
export function lateAdjustmentName(adjustment: Pick<LateAdjustmentRequest, "amount" | "currency">): string {
  return `Late adjustment of ${formatCurrencyWithCode(adjustment.amount, adjustment.currency, { signed: true })}`;
}

export function reportPackageName(bundle: AccountingReportPackageBundle): string {
  return `Report package for ${bundle.financialStatements.periodId}`;
}

/** Names the records a close or report-package issue can point at, so an issue never shows a bare ID. */
export function buildCloseIssueNaming(closePlan: ClosePeriodPlan | null, packages: AccountingReportPackageBundle[]) {
  const names = new Map<string, string>();
  if (closePlan) {
    names.set(closePlan.closePlanId, `Close plan for ${closePlan.periodId}`);
    closePlan.tasks.forEach((task) => names.set(task.taskId, task.displayName));
    closePlan.lateAdjustments.forEach((adjustment) => names.set(adjustment.requestId, lateAdjustmentName(adjustment)));
  }
  packages.forEach((bundle) => names.set(bundle.financialStatements.packageId, reportPackageName(bundle)));

  return {
    targetLabel: (targetId: string | null | undefined): string =>
      targetId ? names.get(targetId) ?? "Related record" : "No target",
    // The server quotes the request ID in its materiality warning. Retained review notes keep the original text.
    message: (message: string): string => (closePlan?.lateAdjustments ?? []).reduce(
      (text, adjustment) => text.replaceAll(`Late adjustment '${adjustment.requestId}'`, lateAdjustmentName(adjustment)),
      message
    )
  };
}
