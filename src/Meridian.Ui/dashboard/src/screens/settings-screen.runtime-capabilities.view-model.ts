// Runtime feature capability section of the Settings screen view model.
import type { FeatureCapabilitySettingsResponse } from "@/types";
import type {
  SettingsRuntimeCapabilitySection,
  SettingsRuntimeCapabilityStaleOverride,
  SettingsRuntimeCapabilityToggle
} from "@/screens/settings-screen.view-model";

export function buildRuntimeCapabilitySection(
  capabilities: FeatureCapabilitySettingsResponse | null
): SettingsRuntimeCapabilitySection {
  if (!capabilities) {
    return {
      title: "Runtime feature capabilities",
      description: "Toggle module-declared workstation feature gates without editing configuration by hand.",
      statusLabel: "Checking",
      statusVariant: "warning",
      summary: "Capability settings are still loading from Meridian.",
      listLabel: "Runtime feature capability toggles",
      toggles: [],
      staleOverrides: [],
      staleOverrideSummary: null
    };
  }

  const toggles = capabilities.capabilities.map((capability): SettingsRuntimeCapabilityToggle => ({
    capabilityKey: capability.capabilityKey,
    displayName: capability.displayName,
    description: capability.description,
    isEnabled: capability.isEnabled,
    statusLabel: capability.isEnabled ? "Enabled" : "Disabled",
    statusVariant: capability.isEnabled ? "success" : "warning",
    defaultLabel: capability.defaultEnabled ? "Default on" : "Default off",
    overrideLabel: runtimeCapabilityOverrideLabel(capability),
    canToggle: capability.canToggle,
    disabledReason: capability.disabledReason,
    ariaLabel: `${capability.isEnabled ? "Disable" : "Enable"} ${capability.displayName}`,
    workspaceLabel: capability.workspace ? humanizeRuntimeCapabilityWorkspace(capability.workspace) : null,
    ignoredOverrideNote: capability.isOverrideIgnored
      ? "Configuration turns this required capability off. That setting has no effect; remove it from the FeatureCapabilities overrides."
      : null
  }));
  const disabled = toggles.filter((toggle) => !toggle.isEnabled).length;
  const permanent = toggles.filter((toggle) => !toggle.canToggle).length;
  const ignored = toggles.filter((toggle) => toggle.ignoredOverrideNote !== null).length;
  const staleOverrides = (capabilities.unrecognizedOverrides ?? []).map((entry): SettingsRuntimeCapabilityStaleOverride => ({
    capabilityKey: entry.capabilityKey,
    configuredLabel: entry.configuredValue ? "Configured on" : "Configured off"
  }));
  const ineffective = staleOverrides.length + ignored;
  const staleOverrideSummary = staleOverrides.length > 0
    ? `${staleOverrides.length} configured override${staleOverrides.length === 1 ? " names" : "s name"} no declared capability and ${staleOverrides.length === 1 ? "changes" : "change"} nothing. The capability may have been renamed or removed; update or remove ${staleOverrides.length === 1 ? "it" : "them"} in the FeatureCapabilities overrides.`
    : null;
  const baseSummary = disabled > 0
    ? `${disabled} optional capability ${disabled === 1 ? "is" : "are"} disabled; ${permanent} required ${permanent === 1 ? "capability stays" : "capabilities stay"} locked on.`
    : `${toggles.length} declared capability ${toggles.length === 1 ? "is" : "are"} enabled; ${permanent} required ${permanent === 1 ? "capability is" : "capabilities are"} locked on.`;

  return {
    title: "Runtime feature capabilities",
    description: "Toggle module-declared workstation feature gates without editing configuration by hand.",
    statusLabel: ineffective > 0
      ? `${ineffective} ineffective override${ineffective === 1 ? "" : "s"}`
      : disabled > 0 ? `${disabled} disabled` : "All enabled",
    statusVariant: disabled > 0 || ineffective > 0 ? "warning" : "success",
    summary: ineffective > 0
      ? `${baseSummary} ${ineffective} configured override${ineffective === 1 ? " has" : "s have"} no effect.`
      : baseSummary,
    listLabel: "Runtime feature capability toggles",
    toggles,
    staleOverrides,
    staleOverrideSummary
  };
}

function runtimeCapabilityOverrideLabel(capability: FeatureCapabilitySettingsResponse["capabilities"][number]): string {
  if (capability.isOverrideIgnored) {
    return "Override ignored";
  }

  if (capability.stateSource === "Permanent") {
    return "Required";
  }

  return capability.isOverridden ? "Configured override" : "Using default";
}

function humanizeRuntimeCapabilityWorkspace(workspace: string): string {
  const trimmed = workspace.trim();
  return trimmed.length === 0 ? workspace : trimmed.charAt(0).toUpperCase() + trimmed.slice(1);
}
