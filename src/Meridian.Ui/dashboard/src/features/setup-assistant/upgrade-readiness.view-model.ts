import type { DesignSystemSeverity } from "@/design-system/status";
import type { SetupUpgradeCheckDto, SetupUpgradeCheckStatus, SetupUpgradeReadinessDto, SetupUpgradeReadinessStatus } from "@/types";

export const SETUP_ASSISTANT_UPGRADE_READINESS_ROUTE = "/api/workstation/setup-assistant/upgrade-readiness";

interface StatusPresentation {
  label: string;
  severity: DesignSystemSeverity;
}

const checkStatus: Record<SetupUpgradeCheckStatus, StatusPresentation> = {
  Passed: { label: "Passed", severity: "ready" },
  Attention: { label: "Needs attention", severity: "action" },
  Blocking: { label: "Blocks upgrade", severity: "blocked" },
  Unverified: { label: "Not established", severity: "review" },
  NotApplicable: { label: "Not applicable", severity: "info" }
};

const overallStatus: Record<SetupUpgradeReadinessStatus, StatusPresentation> = {
  Blocked: { label: "Do not upgrade yet", severity: "blocked" },
  NeedsAttention: { label: "Attention before upgrading", severity: "action" },
  // Never "ready": the assessment does not authenticate backup receipts, so recovery is always the operator's to confirm.
  TechnicallyPossibleRecoveryUnverified: { label: "No blockers · recovery unconfirmed", severity: "review" }
};

export function presentUpgradeCheckStatus(status: SetupUpgradeCheckStatus): StatusPresentation {
  return checkStatus[status] ?? { label: status, severity: "info" };
}

export function presentUpgradeReadinessStatus(status: SetupUpgradeReadinessStatus): StatusPresentation {
  return overallStatus[status] ?? { label: status, severity: "info" };
}

const order: Record<SetupUpgradeCheckStatus, number> = { Blocking: 0, Attention: 1, Unverified: 2, Passed: 3, NotApplicable: 4 };

export interface UpgradeReadinessViewModel {
  overall: StatusPresentation;
  reviewCount: number;
  /** Most severe first, keeping the host's order within one severity. */
  checks: Array<{ check: SetupUpgradeCheckDto; presentation: StatusPresentation }>;
}

export function buildUpgradeReadinessViewModel(result: SetupUpgradeReadinessDto): UpgradeReadinessViewModel {
  const checks = result.checks
    .map((check, index) => ({ check, index, presentation: presentUpgradeCheckStatus(check.status) }))
    .sort((left, right) => (order[left.check.status] ?? 5) - (order[right.check.status] ?? 5) || left.index - right.index)
    .map(({ check, presentation }) => ({ check, presentation }));
  const reviewCount = checks.filter(({ check }) => check.status !== "Passed" && check.status !== "NotApplicable").length;
  return { overall: presentUpgradeReadinessStatus(result.status), checks, reviewCount };
}
