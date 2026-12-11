export type ConfigurationChangeImpact = "Live" | "ReconnectProvider" | "RestartHost";
export interface ConfigurationFieldChange { path: string; impact: ConfigurationChangeImpact }
export type ConfigurationApplyKind = "AppliedLive" | "ProviderReconfigured" | "NoRuntimeEffect" | "Deferred" | "Failed";
/** What the running host did with one saved setting; detail never carries setting values. */
export interface ConfigurationApplyEntry { path: string; kind: ConfigurationApplyKind; detail?: string | null }
export interface ConfigurationApplySummary { entries: ConfigurationApplyEntry[]; appliedAtUtc: string; anyDeferred?: boolean }
export interface ConfigurationRevision { id: string; contentHash: string }
export interface ConfigurationRuntimeAcknowledgement extends ConfigurationApplySummary {
  revision: ConfigurationRevision;
  collectorInstanceId: string;
}
export interface ConfigurationChangeStatus {
  impact: ConfigurationChangeImpact;
  changes: ConfigurationFieldChange[];
  pendingChanges: ConfigurationFieldChange[];
  savedAtUtc: string | null;
  requiresRestart: boolean;
  requiresReconnect: boolean;
  canReconnectInProcess?: boolean;
  lastApply?: ConfigurationApplySummary | null;
  revision?: ConfigurationRevision | null;
  runtimeState?: "Saved" | "AppliedLive" | "Deferred" | "Failed" | "Unknown" | null;
  collectorAcknowledgement?: ConfigurationRuntimeAcknowledgement | null;
}
