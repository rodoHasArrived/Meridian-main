// Reads the workstation's feature switches (Settings > Runtime feature capabilities) so browser
// surfaces can honour them. Keys mirror FeatureCapabilityCatalog in Meridian.Core; a surface that
// starts or stops reading a key must update that catalog's EnforcedBy declaration, which
// FeatureCapabilityEnforcementDeclarationTests checks against this source.
import type { FeatureCapabilitySettingsResponse } from "@/types";

export const FEATURE_CAPABILITY_KEYS = {
  /** Security Master review queues on the Accounting screen. */
  securityMaster: "desktop.data.security-master",
  /** Workflow entries in the command palette. */
  workflowLibrary: "desktop.settings.workflow-library"
} as const;

export type FeatureCapabilityKey = (typeof FEATURE_CAPABILITY_KEYS)[keyof typeof FEATURE_CAPABILITY_KEYS];

/**
 * True unless the host reports the capability switched off. Before the switches load, or on a host
 * that does not declare the key, surfaces keep their normal behaviour rather than hiding anything.
 */
export function isFeatureCapabilityEnabled(
  capabilities: FeatureCapabilitySettingsResponse | null | undefined,
  key: FeatureCapabilityKey
): boolean {
  const capability = capabilities?.capabilities.find((item) => item.capabilityKey === key);
  return capability ? capability.isEnabled : true;
}
