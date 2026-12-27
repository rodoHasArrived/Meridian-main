import type { DesignSystemSeverity } from "@/design-system/status";
import { formatDecimal } from "@/lib/format";
import type {
  SetupAssistantPlanDto,
  SetupCapabilityDto,
  SetupCapabilityStatus,
  SetupPlanStepDto,
  SetupPrerequisiteStatus,
  UpdateSetupAssistantProgressRequestDto
} from "@/types";

export const SETUP_ASSISTANT_ROUTE = "/api/workstation/setup-assistant";
export const SETUP_ASSISTANT_PROGRESS_ROUTE = "/api/workstation/setup-assistant/progress";
export const SETUP_ASSISTANT_RECHECK_ROUTE = "/api/workstation/setup-assistant/recheck";

interface StatusPresentation {
  label: string;
  severity: DesignSystemSeverity;
}

const capabilityStatus: Record<SetupCapabilityStatus, StatusPresentation> = {
  Ready: { label: "Ready", severity: "ready" },
  AvailableUnverified: { label: "Configured, not verified", severity: "review" },
  Degraded: { label: "Degraded", severity: "action" },
  NotConfigured: { label: "Not configured", severity: "info" },
  ConfigurationIncomplete: { label: "Setup incomplete", severity: "action" },
  ConfigurationInvalid: { label: "Configuration rejected", severity: "blocked" },
  DependencyUnavailable: { label: "Dependency unavailable", severity: "blocked" },
  Unverified: { label: "Unverified", severity: "info" },
  RestrictedByAuthorization: { label: "Governed separately", severity: "info" }
};

const prerequisiteStatus: Record<SetupPrerequisiteStatus, StatusPresentation> = {
  Satisfied: { label: "Verified", severity: "ready" },
  ConfiguredUnverified: { label: "Configured, not verified", severity: "review" },
  Degraded: { label: "Degraded", severity: "action" },
  NotConfigured: { label: "Not configured", severity: "info" },
  Invalid: { label: "Rejected by host", severity: "blocked" },
  Unavailable: { label: "Unavailable", severity: "blocked" },
  Pending: { label: "Still checking", severity: "info" },
  Unverified: { label: "Unverified", severity: "info" },
  Restricted: { label: "Governed separately", severity: "info" }
};

export function presentCapabilityStatus(status: SetupCapabilityStatus): StatusPresentation {
  return capabilityStatus[status] ?? { label: status, severity: "info" };
}

export function presentPrerequisiteStatus(status: SetupPrerequisiteStatus): StatusPresentation {
  return prerequisiteStatus[status] ?? { label: status, severity: "info" };
}

export interface SetupAssistantViewModel {
  selectedProfileId: string;
  selectedCapabilities: SetupCapabilityDto[];
  availableToAdd: SetupCapabilityDto[];
  activeSteps: SetupPlanStepDto[];
  deferredSteps: SetupPlanStepDto[];
  readyCount: number;
  regressed: SetupCapabilityDto[];
  summary: string;
  capabilityLabels: Record<string, string>;
}

export function buildSetupAssistantViewModel(plan: SetupAssistantPlanDto): SetupAssistantViewModel {
  const selectedCapabilities = plan.capabilities.filter((capability) => capability.isSelected);
  const availableToAdd = plan.capabilities.filter((capability) => !capability.isSelected);
  const activeSteps = plan.plan.filter((step) => !step.isDeferred);
  const deferredSteps = plan.plan.filter((step) => step.isDeferred);
  const readyCount = selectedCapabilities.filter((capability) => capability.status === "Ready").length;
  const regressed = plan.capabilities.filter((capability) => capability.hasRegressed);
  const capabilityLabels = Object.fromEntries(plan.capabilities.map((capability) => [capability.id, capability.label]));

  const parts = [`${readyCount} of ${selectedCapabilities.length} selected capabilities are verified ready.`];
  if (activeSteps.length > 0) {
    parts.push(`${activeSteps.length} setup ${activeSteps.length === 1 ? "step remains" : "steps remain"}.`);
  } else if (deferredSteps.length === 0) {
    parts.push(readyCount === selectedCapabilities.length && readyCount > 0
      ? "No setup steps remain for your selection."
      : "The host listed no further steps. Inspect prerequisites for outstanding checks or approvals.");
  }
  if (deferredSteps.length > 0) {
    parts.push(`${deferredSteps.length} deferred.`);
  }
  if (regressed.length > 0) {
    parts.push(`${regressed.length} previously verified ${regressed.length === 1 ? "capability is" : "capabilities are"} no longer ready.`);
  }

  return {
    selectedProfileId: plan.selectedProfileId ?? "",
    selectedCapabilities,
    availableToAdd,
    activeSteps,
    deferredSteps,
    readyCount,
    regressed,
    summary: parts.join(" "),
    capabilityLabels
  };
}

/** Request that toggles one prerequisite's deferral while keeping every other deferral. */
export function toggleDeferralRequest(plan: SetupAssistantPlanDto, prerequisiteId: string): UpdateSetupAssistantProgressRequestDto {
  const deferred = new Set(plan.prerequisites.filter((item) => item.isDeferred).map((item) => item.id));
  if (deferred.has(prerequisiteId)) {
    deferred.delete(prerequisiteId);
  } else {
    deferred.add(prerequisiteId);
  }
  return { profileId: null, additionalCapabilityIds: null, deferredPrerequisiteIds: [...deferred] };
}

/** Request that adds one capability to the operator's selection without changing anything else. */
export function addCapabilityRequest(plan: SetupAssistantPlanDto, capabilityId: string): UpdateSetupAssistantProgressRequestDto {
  const additional = new Set(plan.additionalCapabilityIds);
  additional.add(capabilityId);
  return { profileId: null, additionalCapabilityIds: [...additional], deferredPrerequisiteIds: null };
}

/**
 * True when the operator added this capability themselves and their goal does not already include
 * it, so removing it changes the plan. A goal's own capabilities change only by choosing another goal.
 */
export function canRemoveCapability(plan: SetupAssistantPlanDto, capabilityId: string): boolean {
  const goal = plan.profiles.find((profile) => profile.id === plan.selectedProfileId);
  return plan.additionalCapabilityIds.includes(capabilityId) && !goal?.capabilityIds.includes(capabilityId);
}

/** Request that drops one added capability. Host configuration and stored data are untouched. */
export function removeCapabilityRequest(plan: SetupAssistantPlanDto, capabilityId: string): UpdateSetupAssistantProgressRequestDto {
  return {
    profileId: null,
    additionalCapabilityIds: plan.additionalCapabilityIds.filter((id) => id !== capabilityId),
    deferredPrerequisiteIds: null
  };
}

export function selectProfileRequest(profileId: string): UpdateSetupAssistantProgressRequestDto {
  return { profileId, additionalCapabilityIds: null, deferredPrerequisiteIds: null };
}

export function formatFreeSpace(bytes: number | null): string {
  if (bytes === null || bytes < 0) return "unknown";
  const gib = bytes / 1024 ** 3;
  return gib >= 1 ? `${formatDecimal(gib, 1)} GiB free` : `${Math.round(bytes / 1024 ** 2)} MiB free`;
}
