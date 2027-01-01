/** Shared contracts for provider credential ownership administration (tenant and actor are server-resolved). */

export interface CreateOwnedProviderConnectionRequest {
  connection: {
    connectionId: string;
    providerFamilyId: string;
    displayName: string;
    externalAccountId: string;
    connectionType?: string;
    connectionMode?: string;
    enabled?: boolean;
    description?: string;
    /** Every account the login reaches, including externalAccountId. On an update, leaving it out keeps the retained list. */
    accounts?: ProviderConnectionAccount[];
  };
  environment: string;
}

/** One external account a connection's login reaches. */
export interface ProviderConnectionAccount {
  externalAccountId: string;
  displayName: string | null;
  /** False stops account sync for this account only. It does not change order routing. */
  enabled: boolean;
}

export type ProviderConnectionAccountDiscoveryStatus =
  | "NotReadable"
  | "Found"
  | "NoAccounts"
  | "DifferentLogin"
  | "InvalidResponse"
  | "Unavailable";

/** An account the connection lists, its login reaches, or both. */
export interface ProviderConnectionDiscoveredAccount extends ProviderConnectionAccount {
  /** The account the connection was created for. It cannot leave the list. */
  isConnectionAccount: boolean;
  listed: boolean;
  /** Whether the login reported it just now; null when nothing was read. */
  reported: boolean | null;
  reportedStatus: string | null;
  currency: string | null;
}

/** The accounts one connection's login reaches, beside those it lists. Unlisted accounts appear only when status is Found. */
export interface ProviderConnectionAccountDiscovery {
  connectionId: string;
  status: ProviderConnectionAccountDiscoveryStatus;
  detail: string;
  checkedAt: string;
  accounts: ProviderConnectionDiscoveredAccount[];
}

export interface SetProviderConnectionAccountsRequest {
  accounts: ProviderConnectionAccount[];
  /** The list the operator was shown; the save is refused when it has changed since. */
  expectedAccounts: ProviderConnectionAccount[];
}

/** Credentials for one read-only request. The server neither saves nor logs them. */
export interface ProviderAccountLookupRequest {
  providerId: string;
  credentials: Record<string, string>;
  environment: string;
}

export interface ProviderAccountLookupResult {
  providerId: string;
  status: "Verified" | "Rejected" | "Unavailable";
  message: string;
  environment: string | null;
  externalAccountId: string | null;
}

export interface BindProviderRuntimeCredentialRequest {
  providerId: string;
}

/** expectedGeneration comes from the non-secret migration preview, never from a secret value. */
export interface ProviderCredentialMigrationRequest {
  providerId: string;
  migrationId: string;
  expectedGeneration?: string | null;
}

/** Non-secret vault status; auditMetadata.credentialGeneration is the migration's optimistic token. */
export interface ProviderCredentialStoreStatus {
  providerId: string;
  displayName: string;
  credentialState: string;
  credentialSource: string;
  verificationState: string;
  savedAt?: string | null;
  updatedAt?: string | null;
  lastVerifiedAt?: string | null;
  lastSuccessfulAt?: string | null;
  lastFailureAt?: string | null;
  lastError?: string | null;
  maskedKeyPreview?: string | null;
  environment?: string | null;
  externalAccountId?: string | null;
  missingFields: string[];
  presentFields: string[];
  auditMetadata: Record<string, string>;
}

export interface ProviderCredentialMigrationReceipt {
  migrationId: string;
  providerId: string;
  scope: { tenantId: string; connectionId: string; externalAccountId: string; environment: string };
  credentialGeneration: string;
  actor: string;
  migratedAt: string;
  rolledBack: boolean;
  rolledBackBy?: string | null;
  rolledBackAt?: string | null;
  /** A separate provider-wide OAuth token moved under the scope with the record and moves back on rollback. */
  oAuthTokenTransferred?: boolean;
  /** Set once the verified migration was finalized: rollback ends and the provider-wide record is released. */
  finalizedBy?: string | null;
  finalizedAt?: string | null;
}

export interface ProviderRuntimeCredentialBinding {
  providerId: string;
  tenantId: string;
  connectionId: string;
}

/** Stable response codes returned by the ownership endpoints alongside an operator-facing error text. */
export type ProviderOwnershipErrorCode =
  | "OwnershipRequestInvalid"
  | "OwnershipScopeMismatch"
  | "VaultMigrationUnsupported"
  | "CredentialGenerationConflict"
  | "OwnershipTransferBlocked";

export interface ApplyProviderRuntimeCredentialRequest {
  providerId: string;
}

/**
 * Whether the retained host binding has reached running provider instances in this host process. A
 * binding changed after host start stays pending until an in-process recycle applies it or the host is
 * deliberately restarted; nothing activates hot.
 */
export interface ProviderRuntimeCredentialApplicationStatus {
  providerId: string;
  tenantId: string;
  connectionId: string;
  isBound: boolean;
  pendingRestart: boolean;
  boundAt: string | null;
  appliedAt: string | null;
  detail: string;
}

/** How a connection comes to offer a capability, as the router decides it. */
export type ProviderCapabilitySupport =
  | "NotSupported"
  | "DeclaredByAdapter"
  | "AssumedFromConnectionType"
  | "NotRequestedByTemplate"
  | "RefusedByConnectionMode"
  | "DeclaredByManifest";

/** Where a capability stands on a connection in Meridian's configuration. */
export type ProviderCapabilityConfigurationState =
  | "Configured"
  | "NotBound"
  | "BlockedByConnectionMode"
  | "NeedsAccountScopedBinding"
  | "NotProductionReady"
  | "ConnectionDisabled"
  | "BoundButNotSupported"
  /** Every binding names an account the connection does not list, has turned off or cannot use for orders. */
  | "BoundToUnavailableAccount"
  | "NotRouted"
  /** Read with the account and only reported: nothing is routed by it. */
  | "ReportedOnly"
  /** The provider's adapters do not read it. Not a statement that there is none. */
  | "NotOffered";

export interface ProviderConnectionCapabilityRow {
  capability: string;
  support: ProviderCapabilitySupport;
  state: ProviderCapabilityConfigurationState;
  reason: string;
  isAccountCapability: boolean;
  /** True when using the capability sends an instruction to the institution. */
  sendsInstructions: boolean;
  enabledBindingCount: number;
  accountScopedBindingCount: number;
  safetyMode: string;
  requiresExplicitBinding: boolean;
  requiresProductionReady: boolean;
  policyIsDefault: boolean;
  /** The adapter type and contract behind a declared account capability; absent or null otherwise. */
  declaredBy?: string | null;
  /** True when connection setup may add the missing binding. Absent from older hosts. */
  canBind?: boolean;
  /** For a capability with no binding, what adding one would do, or why setup does not offer it. */
  bindNote?: string | null;
}

/**
 * What the institution last reported for a capability, kept apart from configuration.
 * `NotReported` and `NoAccountObserved` are never permission.
 */
export type ProviderCapabilityEntitlement =
  | "NotApplicable"
  | "NoAccountObserved"
  | "NotReported"
  | "ReportedAllowed"
  | "ReportedBlocked"
  | "ReportedMixed"
  | "Reported"
  | "ReportedForSome"
  | "VendorAnswered"
  | "VendorRefused"
  | "VendorRefusedSome"
  | "NotOffered";

export interface ProviderConnectionCapabilityEntitlement {
  capability: string;
  support: ProviderCapabilitySupport;
  declaredBy: string | null;
  configurationState: ProviderCapabilityConfigurationState;
  sendsInstructions: boolean;
  entitlement: ProviderCapabilityEntitlement;
  entitlementReason: string;
  /** Latest time an institution answered an account read through the connection; null when none is retained. */
  lastAnsweredAt: string | null;
  /** Configuration would route the capability here while the institution reports it blocked. */
  conflict: boolean;
  /** The verdict rests on an account report past the sync's staleness limit. Absent from older hosts. */
  staleEvidence?: boolean;
}

export interface ProviderAccountCapabilityEvidence {
  capability: string;
  declaredBy: string | null;
  configurationState: ProviderCapabilityConfigurationState;
  state: "Unavailable" | "Declared" | "Reported" | "Stale" | "Unverified";
  reportedFacts: string[];
}

export interface ProviderConnectionAccountEntitlement {
  /** Retained evidence only. Older hosts omit the per-account breakdown. */
  capabilities?: ProviderAccountCapabilityEvidence[];
  fundAccountId: string;
  externalAccountId: string;
  syncedAt: string;
  reportedAt: string | null;
  status: string | null;
  marginRegime: string | null;
  tradingBlocked: boolean | null;
  accountBlocked: boolean | null;
  transfersBlocked: boolean | null;
  shortingEnabled: boolean | null;
  optionsApprovedLevel: number | null;
  optionsTradingLevel: number | null;
  restrictions: string[];
  /** False when the institution's read was not certified complete; its "not blocked" flags are then not relied on. */
  readComplete: boolean;
  /** How recent the report is against the sync's staleness limit. Absent from older hosts. */
  freshness?: "Current" | "Stale" | "NotReported";
}

export interface ProviderConnectionUnmatchedAccount {
  fundAccountId: string;
  providerId: string;
  externalAccountId: string;
  reason: string;
}

/**
 * One connection's configuration beside what the institution last reported for the accounts reached
 * through it. Retained evidence only; it authorizes nothing.
 */
export interface ProviderConnectionEntitlementReport {
  connectionId: string;
  displayName: string;
  providerFamilyId: string;
  connectionType: string;
  connectionMode: string;
  enabled: boolean;
  externalAccountId: string | null;
  generatedAt: string;
  accounts: ProviderConnectionAccountEntitlement[];
  unmatchedAccounts: ProviderConnectionUnmatchedAccount[];
  capabilities: ProviderConnectionCapabilityEntitlement[];
  notes: string[];
  /** Minutes beyond which an account report is marked stale. Absent from older hosts. */
  staleAfterMinutes?: number;
  /** "IntegrationManifest" when set up through a manifest, which the router never selects. Absent or null when routed. */
  source?: string | null;
}

export type ProviderConnectionRuntimeState = "Serving" | "ConfiguredNotServed" | "NotConfirmed" | "NotApplicable";

/**
 * Whether the adapter the host is running for one path acts for the connection. `NotConfirmed` means
 * nothing proves which connection the adapter acts for; it is never evidence that it is this one.
 */
export interface ProviderConnectionRuntimePath {
  path: "MarketData" | "AccountSync" | "OrderRouting" | "AccountingImport" | "StatementDownload"
    | "BankSync" | "BankTransfer";
  state: ProviderConnectionRuntimeState;
  reason: string;
  /** The environment the running adapter uses, when it is known. */
  environment?: string | null;
}

export interface ProviderConnectionCertificationSummary {
  status: string;
  lastRunAt: string | null;
  expiresAt: string | null;
  expired: boolean;
}

/** One binding retained for a connection. */
export interface ProviderConnectionBinding {
  bindingId: string;
  capability: string;
  enabled: boolean;
  priority: number;
  /** What requests it is limited to, in words. Null when it has no limit. */
  limit: string | null;
  notes: string | null;
  /** False for order bindings. */
  canRemove: boolean;
  /** What removing it would do, or why it is not removed here. */
  removeNote: string;
}

/** Whether the router can select a saved connection. Saving one adds no binding. */
export interface ProviderConnectionRouting {
  state: "Bound" | "BackupOnly" | "Blocked" | "NotRouted" | "NothingToRoute" | "Disabled";
  summary: string;
}

/**
 * What one owned connection is configured to do. Configuration only: it is not evidence of what the
 * institution permits on the account and says nothing about whether the connection is reachable.
 */
export interface ProviderConnectionCapabilityReport {
  connectionId: string;
  displayName: string;
  providerFamilyId: string;
  connectionType: string;
  connectionMode: string;
  enabled: boolean;
  productionReady: boolean;
  externalAccountId: string | null;
  /** The accounts this login reaches when more than one was listed. Absent or null for a one-account connection. */
  accounts?: ProviderConnectionAccount[] | null;
  /** Null when no certification was retained. */
  certification: ProviderConnectionCertificationSummary | null;
  capabilities: ProviderConnectionCapabilityRow[];
  notes: string[];
  /** Whether anything is routed to the connection. Absent from older hosts; null for a manifest connection. */
  routing?: ProviderConnectionRouting | null;
  /** The bindings retained for the connection, on or off. Absent from older hosts. */
  bindings?: ProviderConnectionBinding[];
  /** Which paths of the running host use the connection. Absent or null when the host does not report it. */
  runtime?: ProviderConnectionRuntimePath[] | null;
  /** "IntegrationManifest" when set up through a manifest, which the router never selects. Absent or null when routed. */
  source?: string | null;
  /** For a manifest connection, the routed connection an operator linked it to. */
  routingConnectionId?: string | null;
  /** True when the retained link points to a routed connection that is no longer available. Absent from older hosts. */
  linkTargetUnavailable?: boolean;
}

/** What the routing policy decides about one backup a binding lists. The decision is the router's own. */
export type ProviderInstitutionBackupOutcome =
  | "Eligible"
  | "FailoverNotAllowedByMode"
  | "ExcludedByPolicyConnectionList"
  | "ExcludedByPolicyFamilyList"
  | "PrimaryInstitutionNotStated"
  | "BackupInstitutionNotStated"
  | "DifferentInstitution"
  | "DifferentExternalAccount"
  | "DifferentEnvironment"
  | "DifferentOwner"
  | "PrimaryDisabled"
  | "PrimaryDoesNotOfferCapability"
  | "BackupDisabled"
  | "BackupDoesNotOfferCapability"
  | "BackupNotProductionReady"
  | "PrimaryAccountUnavailable"
  | "BackupAccountUnavailable";

export interface ProviderInstitutionConnection {
  connectionId: string;
  displayName: string;
  providerFamilyId: string;
  connectionType: string;
  connectionMode: string;
  enabled: boolean;
  productionReady: boolean;
  externalAccountId: string | null;
  credentialEnvironment: string | null;
  /** The label as stated on this connection; null when none is stated. */
  statedInstitution: string | null;
  /** Which paths of the running host use the connection. Absent or null when the host does not report it. */
  runtime?: ProviderConnectionRuntimePath[] | null;
  /** "IntegrationManifest" when set up through a manifest, which the router never selects. Absent or null when routed. */
  source?: string | null;
  /** For a manifest connection, the routed connection an operator linked it to. */
  routingConnectionId?: string | null;
}

/** One external account at the institution in one environment, and the connections that reach it. */
export interface ProviderInstitutionAccount {
  externalAccountId: string;
  credentialEnvironment: string | null;
  connectionIds: string[];
}

export interface ProviderInstitutionCapabilitySource {
  connectionId: string;
  externalAccountId: string | null;
  support: ProviderCapabilitySupport;
  state: ProviderCapabilityConfigurationState;
  /** "IntegrationManifest" when set up through a manifest, which the router never selects. Absent or null when routed. */
  source?: string | null;
}

export interface ProviderInstitutionCapability {
  capability: string;
  isAccountCapability: boolean;
  /** True when using the capability sends an instruction to the institution. */
  sendsInstructions: boolean;
  sources: ProviderInstitutionCapabilitySource[];
}

export interface ProviderInstitutionBackup {
  bindingId: string;
  capability: string;
  primaryConnectionId: string;
  backupConnectionId: string;
  safetyMode: string;
  outcome: ProviderInstitutionBackupOutcome;
  /** True only when the backup could be selected for an unhealthy primary. */
  wouldBeUsed: boolean;
  reason: string;
}

/**
 * The connections the tenant holds with one institution. An institution is only the label stated on
 * each connection; nothing is inferred. Configuration only: it is not evidence of what the
 * institution permits, holds or owes.
 */
export interface ProviderInstitutionRelationship {
  /** Null for the group of connections that state no institution. */
  institutionKey: string | null;
  institutionLabel: string;
  institutionStated: boolean;
  labelVariants: string[];
  connections: ProviderInstitutionConnection[];
  externalAccounts: ProviderInstitutionAccount[];
  capabilities: ProviderInstitutionCapability[];
  backups: ProviderInstitutionBackup[];
  retiredConnectionCount: number;
  observations: string[];
  notes: string[];
}

export interface SetManifestConnectionLinkRequest {
  /** The routed connection. Null removes the link. */
  routingConnectionId: string | null;
}

export interface ManifestConnectionLink {
  connectionId: string;
  routingConnectionId: string | null;
  changedBy: string;
  changedAt: string;
}

export interface SetProviderConnectionInstitutionRequest {
  /** Null or blank clears the label. */
  institutionId: string | null;
}

/**
 * A broker's own statement about one linked account. A null member was not reported, which is never
 * the same as "no", "none" or zero. Nothing here is Meridian's configuration or authorization.
 */
export interface BrokerReportedAccountState {
  linkId?: string | null;
  fundAccountId: string;
  providerId: string;
  externalAccountId: string;
  connectionId: string | null;
  syncedAt: string;
  /** Null when the last sync retained no account evidence from the broker. */
  reportedAt: string | null;
  status: string | null;
  marginRegime: string | null;
  tradingBlocked: boolean | null;
  accountBlocked: boolean | null;
  transfersBlocked: boolean | null;
  shortingEnabled: boolean | null;
  optionsApprovedLevel: number | null;
  optionsTradingLevel: number | null;
  restrictions: string[];
  currency: string | null;
  cash: number | null;
  equity: number | null;
  buyingPower: number | null;
  /** What is borrowed, read from the broker's loan or debit cash figure. Not buying power. */
  marginDebit: number | null;
  maintenanceMargin: number | null;
  excessLiquidity: number | null;
  isComplete: boolean;
  completenessIssues: string[];
  /** What the account link states (paper, live). Null when it states none. */
  environment?: string | null;
  settledCash?: number | null;
  /** Reported by the broker; never derived from the cash figure. */
  unsettledCash?: number | null;
  initialMargin?: number | null;
  /** Capacity to buy under Regulation T. Not cash and not a debt. */
  regTBuyingPower?: number | null;
  specialMemorandumAccount?: number | null;
  longMarketValue?: number | null;
  /** The read carried stock-borrow terms. False or absent is unknown, never "nothing borrowed". */
  borrowTermsReported?: boolean;
  shortMarketValue?: number | null;
}

export type BrokerObservationFreshness = "NotReported" | "Current" | "Stale";
export type BrokerHeadroomBasis = "NotAvailable" | "ExcessLiquidityFromSync" | "EquityLessMaintenanceMargin";

/** One linked broker account's last reported borrowing and margin room. Null is "not reported", never zero. */
export interface BrokerFinancingAccount {
  fundAccountId: string;
  providerId: string;
  externalAccountId: string;
  connectionId: string | null;
  environment: string;
  reportedAt: string | null;
  freshness: BrokerObservationFreshness;
  currency: string | null;
  marginRegime: string | null;
  borrowed: number | null;
  equity: number | null;
  cash: number | null;
  settledCash: number | null;
  unsettledCash: number | null;
  initialMargin: number | null;
  maintenanceMargin: number | null;
  /** Equity above the maintenance requirement; negative when below it. */
  maintenanceHeadroom: number | null;
  headroomBasis: BrokerHeadroomBasis;
  headroomShareOfEquity: number | null;
  borrowedShareOfEquity: number | null;
  buyingPower: number | null;
  regTBuyingPower: number | null;
  specialMemorandumAccount: number | null;
  isComplete: boolean;
  /** False when another row represents the same broker account in the totals. */
  countedInTotals: boolean;
  notes: string[];
}

/** Totals for one environment and one currency. Never converted; headroom is never summed. */
export interface BrokerFinancingCurrency {
  environment: string;
  currency: string;
  accountCount: number;
  staleAccountCount: number;
  borrowed: number | null;
  accountsWithoutBorrowed: number;
  equity: number | null;
  accountsWithoutEquity: number;
  settledCash: number | null;
  accountsWithoutSettledCash: number;
  smallestMaintenanceHeadroom: number | null;
  accountsWithoutHeadroom: number;
  accountsBelowMaintenance: number;
  oldestObservationAt: string | null;
  latestObservationAt: string | null;
}

export interface BrokerFinancingCapacity {
  generatedAt: string;
  staleAfterMinutes: number;
  currencies: BrokerFinancingCurrency[];
  accounts: BrokerFinancingAccount[];
  accountsNotReported: number;
  notes: string[];
}

export type BrokerAccountChangeKind =
  | "Changed"
  | "Narrowed"
  | "Widened"
  | "StoppedReporting"
  | "StartedReporting"
  | "FellBelowMaintenance"
  | "RecoveredAboveMaintenance"
  | "BorrowingStarted"
  | "BorrowingEnded";

/** One difference between two consecutive broker account reports. A null value was not reported. */
export interface BrokerAccountChange {
  subject: string;
  kind: BrokerAccountChangeKind;
  previous: string | null;
  current: string | null;
  needsAttention: boolean;
  summary: string;
}

/** What differed between two consecutive retained reports for one linked broker account. */
export interface BrokerAccountStateTransition {
  fundAccountId: string;
  providerId: string;
  externalAccountId: string;
  connectionId: string | null;
  environment: string;
  currency: string | null;
  previousReportedAt: string;
  /** The last report that still showed the earlier condition. The change happened after it. */
  previousConfirmedAt: string;
  /** The first report that showed the later condition. The change happened no later than this. */
  reportedAt: string;
  currentReadComplete: boolean;
  needsAttention: boolean;
  changes: BrokerAccountChange[];
}

export interface BrokerAccountChangeCoverage {
  fundAccountId: string;
  providerId: string;
  externalAccountId: string;
  environment: string;
  retainedConditionCount: number;
  earliestReportedAt: string | null;
  latestConfirmedAt: string | null;
  /** False when a retained history exists and could not be read: its changes are unknown, not absent. */
  historyReadable: boolean;
  earlierHistoryDropped: boolean;
}

export interface BrokerAccountChangeLog {
  generatedAt: string;
  retainedConditionLimit: number;
  attentionCount: number;
  accountsWithUnreadableHistory: number;
  /** Transitions retained; greater than `transitions.length` when only the newest are returned. */
  totalTransitionCount: number;
  transitions: BrokerAccountStateTransition[];
  accounts: BrokerAccountChangeCoverage[];
  notes: string[];
}
