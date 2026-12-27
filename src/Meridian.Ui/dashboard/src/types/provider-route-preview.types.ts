/** Shared contracts for previewing which provider connection a request would use. Nothing is routed or saved. */

export interface ProviderRoutingProposedConfig {
  bindings?: { bindingId: string; priority?: number; enabled?: boolean }[];
  backfillProviders?: { providerId: string; priority?: number; enabled?: boolean }[];
}

export interface ProviderRoutePreviewRequest {
  capability: string;
  workspace?: string | null;
  fundProfileId?: string | null;
  entityId?: string | null;
  sleeveId?: string | null;
  vehicleId?: string | null;
  accountId?: string | null;
  securityId?: string | null;
  symbol?: string | null;
  market?: string | null;
  assetClass?: string | null;
  requireProductionReady?: boolean;
  proposedConfig?: ProviderRoutingProposedConfig | null;
  previewBackfill?: boolean;
  granularity?: string;
  from?: string | null;
  to?: string | null;
}

export interface ProviderRoutePreviewCandidate {
  connectionId: string;
  /** The one external account the binding names, if any. */
  externalAccountId?: string | null;
  providerFamilyId: string;
  isHealthy: boolean;
  scopeRank: number;
  priority: number;
  reasonCodes: string[];
  fallbackConnectionIds: string[];
  policyGate: string | null;
  compositeScore: number;
  healthScore: number;
  latencyScore: number;
  dataQualityScore: number;
  coverageScore: number;
  policyGateScore: number;
}

export interface ProviderRoutePreviewResponse {
  capability: string;
  isRoutable: boolean;
  selectedConnectionId: string | null;
  /** The one external account the selected binding names, if any. */
  selectedExternalAccountId?: string | null;
  selectedProviderFamilyId: string | null;
  safetyMode: string;
  requiresManualApproval: boolean;
  reasonCodes: string[];
  skippedCandidates: string[];
  fallbackConnectionIds: string[];
  policyGate: string | null;
  candidates: ProviderRoutePreviewCandidate[];
  rankedAlternatives?: ProviderRoutePreviewCandidate[] | null;
  warnings?: string[] | null;
  isProposed?: boolean;
}
