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

export type SetupConfigurationAuthority = "HostEnvironment" | "HostConfiguration" | "Governed" | "HostData";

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

/** Readiness of what one page needs. An empty list means "not assessed", never "ready". */
export interface SetupPageReadinessDto {
  evaluatedAtUtc: string;
  evaluatedBy: string;
  page: string;
  capabilities: SetupPageCapabilityDto[];
}

export interface SetupPageCapabilityDto {
  id: string;
  label: string;
  status: SetupCapabilityStatus;
  headline: string;
  statusDetail: string;
  needsAttention: boolean;
  steps: SetupPlanStepDto[];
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
  /** The directory the running host uses; differs from dataRoot while a saved change awaits a restart. */
  effectiveDataRoot: string | null;
  dataRootChangePendingRestart: boolean;
  dataRootAccessDenied: boolean;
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

export type SetupDataRootFindingSeverity = "Info" | "Attention" | "Blocking";

export type SetupDataRootPreviewStatus = "NoChange" | "CanApply" | "NeedsAcknowledgement" | "Rejected";

export interface SetupDataRootFindingDto {
  id: string;
  severity: SetupDataRootFindingSeverity;
  detail: string;
  items: string[];
}

export interface SetupDataRootPreviewDto {
  evaluatedAtUtc: string;
  currentValue: string;
  currentDirectory: string;
  effectiveDirectory: string | null;
  proposedValue: string;
  proposedDirectory: string | null;
  status: SetupDataRootPreviewStatus;
  summary: string;
  findings: SetupDataRootFindingDto[];
  affectedCapabilityIds: string[];
  requiresHostRestart: boolean;
}

export interface ApplySetupDataRootRequestDto {
  proposedDataRoot: string;
  expectedCurrentValue: string;
  acknowledgeConsequences: boolean;
}

export interface SetupDataRootApplyResultDto {
  applied: boolean;
  message: string;
  preview: SetupDataRootPreviewDto;
}

export interface SetupGeneratedPricesDto {
  /** The saved switch; null when the configuration could not be read. */
  savedEnabled: boolean | null;
  /** What the running host's next load can use; null when the host does not report it. */
  runningEnabled: boolean | null;
  /** An environment variable or overlay file turns them on; the saved switch cannot change that. */
  setOutsideFile: boolean;
  summary: string;
  realSources: string[];
  enableConsequences: string[];
}

export interface UpdateSetupGeneratedPricesRequestDto {
  enabled: boolean;
  expectedCurrent: boolean;
  acknowledgeConsequences: boolean;
}

export interface SetupGeneratedPricesResultDto {
  applied: boolean;
  message: string;
  state: SetupGeneratedPricesDto;
}
