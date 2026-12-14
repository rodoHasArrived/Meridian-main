import { describe, expect, it } from "vitest";
import { FEATURE_CAPABILITY_KEYS, isFeatureCapabilityEnabled } from "@/lib/feature-capabilities";
import type { FeatureCapabilitySettingsResponse } from "@/types";

function response(isEnabled: boolean): FeatureCapabilitySettingsResponse {
  return {
    capabilities: [
      {
        capabilityKey: FEATURE_CAPABILITY_KEYS.workflowLibrary,
        displayName: "Workflow library",
        description: "Reusable workflow catalog.",
        isEnabled,
        defaultEnabled: true,
        isPermanent: false,
        isOverridden: !isEnabled,
        canToggle: true,
        disabledReason: null
      }
    ]
  };
}

describe("isFeatureCapabilityEnabled", () => {
  it("follows the host's resolved state for a declared switch", () => {
    expect(isFeatureCapabilityEnabled(response(false), FEATURE_CAPABILITY_KEYS.workflowLibrary)).toBe(false);
    expect(isFeatureCapabilityEnabled(response(true), FEATURE_CAPABILITY_KEYS.workflowLibrary)).toBe(true);
  });

  it("keeps surfaces visible before the switches load or when the host does not declare the key", () => {
    expect(isFeatureCapabilityEnabled(null, FEATURE_CAPABILITY_KEYS.securityMaster)).toBe(true);
    expect(isFeatureCapabilityEnabled(response(false), FEATURE_CAPABILITY_KEYS.securityMaster)).toBe(true);
  });
});
