// Setup Assistant contracts. Mirrors src/Meridian.Contracts/Workstation/SetupAssistantDtos.cs.
// Readiness is evaluated by the Meridian host on every read; these types never carry secrets.

export type SetupCapabilityStatus =
  | "Ready"
  | "AvailableUnverified"
  | "Degraded"
  | "NotConfigured"
  | "ConfigurationIncomplete"
  | "ConfigurationInvalid"
  | "DependencyUnavailable"
  | "Unverified"
  | "RestrictedByAuthorization";

export type SetupPrerequisiteStatus =
  | "Satisfied"
  | "ConfiguredUnverified"
  | "Degraded"
  | "NotConfigured"
  | "Invalid"
  | "Unavailable"
  | "Pending"
  | "Unverified"
  | "Restricted";

export type SetupConfigurationAuthority = "HostEnvironment" | "HostConfiguration" | "Governed";

export interface SetupRemediationDto {
  summary: string;
  actionLabel: string | null;
  route: string | null;
  configurationKeys: string[];
  requiresHostRestart: boolean;
  documentationPath: string | null;
}

export interface SetupPrerequisiteDto {
  id: string;
  label: string;
  status: SetupPrerequisiteStatus;
  detail: string;
  authority: SetupConfigurationAuthority;
  remediation: SetupRemediationDto | null;
  isDeferred: boolean;
}

export interface SetupCapabilityDto {
  id: string;
  label: string;
  outcome: string;
  status: SetupCapabilityStatus;
  statusDetail: string;
  requiredPrerequisiteIds: string[];
  optionalPrerequisiteIds: string[];
  limitations: string[];
  firstUseLabel: string | null;
  firstUseRoute: string | null;
  usesSyntheticData: boolean;
  isSelected: boolean;
  wasPreviouslyVerified: boolean;
  lastVerifiedAtUtc: string | null;
  hasRegressed: boolean;
}

export interface SetupPlanStepDto {
  order: number;
  prerequisiteId: string;
  label: string;
  status: SetupPrerequisiteStatus;
  detail: string;
  remediation: SetupRemediationDto | null;
  unblocksCapabilityIds: string[];
  isDeferred: boolean;
}

export interface SetupProfileDto {
  id: string;
  label: string;
  description: string;
  capabilityIds: string[];
}

export interface SetupEnvironmentDto {
  applicationVersion: string;
  operatingSystem: string;
  runtimeVersion: string;
  configurationPath: string;
  configurationFileExists: boolean;
  dataRoot: string;
  dataRootExists: boolean;
  dataRootFreeBytes: number | null;
  persistenceMode: string;
  marketDataSource: string;
  existingInstallationDetected: boolean;
  existingInstallationSignals: string[];
}

export interface SetupAssistantPlanDto {
  evaluatedAtUtc: string;
  evaluatedBy: string;
  selectedProfileId: string | null;
  additionalCapabilityIds: string[];
  environment: SetupEnvironmentDto;
  profiles: SetupProfileDto[];
  capabilities: SetupCapabilityDto[];
  prerequisites: SetupPrerequisiteDto[];
  plan: SetupPlanStepDto[];
  notices: string[];
}

export interface UpdateSetupAssistantProgressRequestDto {
  profileId: string | null;
  additionalCapabilityIds: string[] | null;
  deferredPrerequisiteIds: string[] | null;
}

export type SetupUpgradeCheckStatus = "Passed" | "Attention" | "Blocking" | "Unverified" | "NotApplicable";

export type SetupUpgradeReadinessStatus = "TechnicallyPossibleRecoveryUnverified" | "NeedsAttention" | "Blocked";

export interface SetupUpgradeCheckDto {
  id: string;
  category: string;
  label: string;
  status: SetupUpgradeCheckStatus;
  detail: string;
  items: string[];
  remediation: SetupRemediationDto | null;
}

export interface SetupUpgradeReadinessDto {
  evaluatedAtUtc: string;
  applicationVersion: string;
  status: SetupUpgradeReadinessStatus;
  summary: string;
  checks: SetupUpgradeCheckDto[];
  notices: string[];
}
