import type { WorkstationFinancialValueDto } from "./financial-value";
import type {
  EvidenceStatus,
  OrderResult,
  MeridianAssuranceScore,
  OperationsCloseChecklistTask,
  OperationsClosePackagePublication,
  OperationsCloseReadiness,
  ReconciliationBreakDisposition,
  ReconciliationBreakMeasure,
} from "../types";

export type WorkspaceKey =
  | "trading"
  | "portfolio"
  | "accounting"
  | "reporting"
  | "strategy"
  | "data"
  | "settings";

export type LegacyWorkspaceKey = "overview" | "research" | "data-operations" | "governance";

export interface SessionInfo {
  displayName: string;
  role: string;
  environment: "paper" | "live" | "research";
  activeWorkspace: WorkspaceKey;
  commandCount: number;
}

export interface FeatureCapabilitySettingsResponse {
  capabilities: FeatureCapabilityToggle[];
  /** Configured overrides whose key matches no declared capability; they change nothing at runtime. */
  unrecognizedOverrides?: FeatureCapabilityUnrecognizedOverride[] | null;
}

export interface FeatureCapabilityUnrecognizedOverride {
  capabilityKey: string;
  configuredValue: boolean;
}

export type FeatureCapabilityStateSource = "Default" | "Override" | "Permanent";

export interface FeatureCapabilityToggle {
  capabilityKey: string;
  displayName: string;
  description: string;
  isEnabled: boolean;
  defaultEnabled: boolean;
  isPermanent: boolean;
  isOverridden: boolean;
  canToggle: boolean;
  disabledReason: string | null;
  /** Operator workspace the capability belongs to, when declared. */
  workspace?: string | null;
  /** Which rule decided `isEnabled`. */
  stateSource?: FeatureCapabilityStateSource;
  /** True when configuration turns a permanent capability off; the override has no effect. */
  isOverrideIgnored?: boolean;
  /** Workstation surfaces whose behaviour changes when the switch is off; empty when none reads it. */
  enforcedBy?: FeatureCapabilitySurface[] | null;
  /** What switching the capability off would fail to change; null when every surface honours it. */
  enforcementGap?: string | null;
  /** Desktop page tags the switch hides when off. */
  desktopPageTags?: string[] | null;
  /** Setup Assistant capability the feature depends on; a switch that is on is not configured by itself. */
  setupCapabilityId?: string | null;
  setupCapabilityLabel?: string | null;
}

export type FeatureCapabilitySurface = "BrowserWorkstation" | "WpfWorkstation";

export interface FeatureCapabilityToggleRequest {
  isEnabled: boolean;
}

export type CoreFinancialObjectKind =
  | "Tenant"
  | "Entity"
  | "Relationship"
  | "Account"
  | "Instrument"
  | "Contract"
  | "Obligation"
  | "ExpectedCashFlow"
  | "Transaction"
  | "Position"
  | "Valuation"
  | "Reconciliation"
  | "Exception"
  | "CapitalAccount"
  | "LedgerAccount"
  | "JournalEntry"
  | "FundEvent"
  | "Document"
  | "Task"
  | "ReportPackage"
  | "AuditEvent";

export type ExtensibilityConfigurationArea =
  | "Workflow"
  | "Rule"
  | "Integration"
  | "DataMapping"
  | "Report"
  | "Permission"
  | "Classification"
  | "CustomField"
  | "SourcePriority"
  | "LedgerControl"
  | "Notification"
  | "DomainExtension"
  | "TenantTemplate";

export type ExtensibilityConfigurationStatus =
  | "Draft"
  | "Tested"
  | "Reviewed"
  | "Approved"
  | "Active"
  | "Superseded"
  | "Retired";

export type ExtensibilityScopeKind =
  | "Global"
  | "Tenant"
  | "EntityGroup"
  | "Entity"
  | "Account"
  | "WorkflowInstance"
  | "User";

export type GovernedFoundationKind =
  | "AuditTrail"
  | "SecurityModelFoundation"
  | "CoreObjectIdentity"
  | "FinancialCalculationIntegrity"
  | "DataLineageModel"
  | "ApprovalEvidenceModel"
  | "ImmutableRecordPreservation";

export type ExtensibilityValidationSeverity = "Info" | "Warning" | "Critical";

export interface StableCoreObjectContract {
  kind: CoreFinancialObjectKind;
  displayName: string;
  description: string;
  ownerContext: string;
  identityRule: string;
  allowsTenantCustomFields: boolean;
}

export interface ExtensibilityLayerContract {
  area: ExtensibilityConfigurationArea;
  displayName: string;
  description: string;
  examples: string[];
  allowedScopes: ExtensibilityScopeKind[];
  guardrails: string[];
}

export interface GovernedFoundationContract {
  kind: GovernedFoundationKind;
  displayName: string;
  description: string;
  guardrails: string[];
}

export interface ExtensibilityScope {
  scopeKind: ExtensibilityScopeKind;
  scopeId: string | null;
  displayName: string | null;
}

export interface ExtensibilityValidationIssue {
  code: string;
  severity: ExtensibilityValidationSeverity;
  message: string;
  blockedFoundation: GovernedFoundationKind | null;
  evidenceRoute: string | null;
}

export interface ExtensibilityConfigurationEnvelope {
  configurationId: string;
  area: ExtensibilityConfigurationArea;
  configurationType: string;
  owningContext: string;
  scope: ExtensibilityScope;
  status: ExtensibilityConfigurationStatus;
  version: number;
  effectiveAt: string;
  expiresAt: string | null;
  createdBy: string;
  createdAt: string;
  reviewedBy: string | null;
  approvedBy: string | null;
  approvedAt: string | null;
  changeReason: string;
  linkedAuditEventId: string | null;
  rollbackVersion: number | null;
  validationIssues: ExtensibilityValidationIssue[];
}

export interface DomainExtensionDescriptor {
  extensionId: string;
  displayName: string;
  owningContext: string;
  appliesToCoreObjects: CoreFinancialObjectKind[];
  customFieldKeys: string[];
  classificationKeys: string[];
  ruleIds: string[];
  canIntroduceCoreObjectIdentity: boolean;
  canBypassAuditTrail: boolean;
  canOverrideFinancialCalculations: boolean;
}

export interface TenantTemplateConfigurationBundle {
  tenantTemplateId: string;
  displayName: string;
  profile: string;
  configurations: ExtensibilityConfigurationEnvelope[];
  domainExtensions: DomainExtensionDescriptor[];
  allowsCoreObjectIdentityOverrides: boolean;
  allowsAuditTrailOverrides: boolean;
  allowsCalculationOverrides: boolean;
}

export interface ExtensibilityActivationReadiness {
  isReady: boolean;
  issues: ExtensibilityValidationIssue[];
  requiredFoundationChecks: GovernedFoundationKind[];
}

export interface TenantTemplateActivationRequest {
  changeReason: string;
  linkedAuditEventId?: string | null;
}

export interface TenantTemplateActivationResult {
  tenantTemplateId: string;
  isActivated: boolean;
  resultingStatus: ExtensibilityConfigurationStatus;
  evaluatedAt: string;
  evaluatedBy: string;
  changeReason: string;
  linkedAuditEventId: string | null;
  readiness: ExtensibilityActivationReadiness;
  tenantTemplate: TenantTemplateConfigurationBundle | null;
}

export interface ExtensibilityRegistration {
  registrationId: string;
  area: ExtensibilityConfigurationArea;
  status: ExtensibilityConfigurationStatus;
  displayName: string;
  summary: string;
  owningContext: string;
  scope: ExtensibilityScope;
  targetCoreObjects: CoreFinancialObjectKind[];
  governedFoundations: GovernedFoundationKind[];
  templateIds: string[];
  evidenceTags: string[];
  guardrails: string[];
}

export interface ExtensibilityCatalog {
  schemaVersion: string;
  generatedAt: string;
  stableCoreObjects: StableCoreObjectContract[];
  configurableLayers: ExtensibilityLayerContract[];
  governedFoundations: GovernedFoundationContract[];
  registrations: ExtensibilityRegistration[];
}

export type FinancialRecordExplorerId = "ledger" | "portfolio" | "security-instrument" | "report-line-provenance";

export type FinancialRecordExplorerTone = "Default" | "Success" | "Warning" | "Danger" | "Info";

export interface FinancialRecordExplorerDto {
  explorerId: FinancialRecordExplorerId | string;
  title: string;
  description: string;
  sourceState: string;
  isBlocked: boolean;
  blockedReason: string;
  scopeItems: FinancialRecordExplorerScopeItemDto[];
  savedViews: FinancialRecordExplorerSavedViewDto[];
  summaryItems: FinancialRecordExplorerSummaryItemDto[];
  filters: FinancialRecordExplorerFilterDto[];
  columns: FinancialRecordExplorerColumnDto[];
  rows: FinancialRecordExplorerRowDto[];
  selectedRecord: FinancialRecordExplorerSelectedRecordDto | null;
  proofActions: FinancialRecordExplorerProofActionDto[];
  recordGraph: FinancialRecordExplorerRecordGraphDto;
}

export interface FinancialRecordExplorerScopeItemDto {
  label: string;
  value: string;
  tone: FinancialRecordExplorerTone;
}

export interface FinancialRecordExplorerSavedViewDto {
  isReadOnly?: boolean;
  origin?: string | null;
  viewId: string;
  label: string;
  description: string;
  isSystem: boolean;
  isActive: boolean;
  filters: FinancialRecordExplorerFilterDto[];
  searchText: string;
  columnIds?: string[] | null;
}

export interface FinancialRecordExplorerSummaryItemDto {
  label: string;
  value: string;
  detail: string;
  tone: FinancialRecordExplorerTone;
}

export interface FinancialRecordExplorerFilterDto {
  filterId: string;
  label: string;
  value: string;
  operator: string;
  tone: FinancialRecordExplorerTone;
}

export interface FinancialRecordExplorerColumnDto {
  columnId: string;
  header: string;
  cellKind: string;
  width: number;
  isRightAligned: boolean;
}

export interface FinancialRecordExplorerCellDto {
  columnId: string;
  displayValue: string;
  rawValue: string;
  tone: FinancialRecordExplorerTone;
  linkHref: string;
}

export interface FinancialRecordExplorerRowDto {
  recordId: string;
  recordType: string;
  label: string;
  source: string;
  status: string;
  tone: FinancialRecordExplorerTone;
  cells: FinancialRecordExplorerCellDto[];
  detail: FinancialRecordExplorerSelectedRecordDto;
  /**
   * The strategy run this row's record belongs to, when it has one. Row ids are composite and
   * record-scoped (a ledger row is one account within one run), so never take a row id apart to
   * recover the run. Null for record types with no owning run.
   */
  sourceRunId?: string | null;
}

export interface FinancialRecordExplorerSelectedRecordDto {
  recordId: string;
  recordType: string;
  title: string;
  subtitle: string;
  description: string;
  tone: FinancialRecordExplorerTone;
  fields: FinancialRecordExplorerSummaryItemDto[];
  proofActions: FinancialRecordExplorerProofActionDto[];
  usedIn: FinancialRecordExplorerRelationshipDto[];
  impacts: FinancialRecordExplorerRelationshipDto[];
  fullRecordHref: string;
}

export interface FinancialRecordExplorerProofActionDto {
  actionId: string;
  label: string;
  description: string;
  href: string;
  isEnabled: boolean;
  disabledReason: string;
  tone: FinancialRecordExplorerTone;
}

export interface FinancialRecordExplorerRecordGraphDto {
  nodes: FinancialRecordExplorerGraphNodeDto[];
  edges: FinancialRecordExplorerGraphEdgeDto[];
}

export interface FinancialRecordExplorerGraphNodeDto {
  nodeId: string;
  label: string;
  nodeType: string;
  tone: FinancialRecordExplorerTone;
  href: string;
}

export interface FinancialRecordExplorerGraphEdgeDto {
  sourceNodeId: string;
  targetNodeId: string;
  label: string;
  tone: FinancialRecordExplorerTone;
}

export interface FinancialRecordExplorerRelationshipDto {
  relationshipId: string;
  label: string;
  description: string;
  href: string;
  tone: FinancialRecordExplorerTone;
}

export interface FinancialRecordExplorerSavedViewSaveRequestDto {
  label: string;
  description: string;
  searchText: string;
  filters: FinancialRecordExplorerFilterDto[];
  columnIds?: string[] | null;
}

export type LedgerMappingSource =
  | "AccountAssignment"
  | "InvestmentPortfolioAssignment"
  | "SleeveAssignment"
  | "VehicleAssignment"
  | "FundAssignment"
  | "EntityAssignment"
  | "AccountLedgerReference"
  | "Unassigned";

export interface LedgerGroupSummary {
  ledgerGroupId: string;
  displayName: string;
  accountIds: string[];
  investmentPortfolioIds: string[];
  clientIds: string[];
  fundIds: string[];
  sleeveIds: string[];
  vehicleIds: string[];
  sharedDataAccess?: Record<string, unknown> | null;
}

export interface LedgerMappingResolution {
  ledgerGroupId: string;
  source: LedgerMappingSource;
  sourceNodeId: string | null;
  sourceNodeKind: string | null;
  sourceReference: string | null;
  requiresUserMapping: boolean;
  issueCodes: string[];
}

export interface LedgerMappingAccount {
  accountId: string;
  accountCode: string;
  displayName: string;
  accountType: string;
  operationalStatus: string;
  baseCurrency: string;
  institution: string | null;
  fundId: string | null;
  sleeveId: string | null;
  vehicleId: string | null;
  entityId: string | null;
  portfolioId: string | null;
  ledgerReference: string | null;
  mapping: LedgerMappingResolution;
  recommendedAction: string;
}

export interface LedgerMappingWorkbench {
  asOf: string;
  organization?: Record<string, unknown> | null;
  business?: Record<string, unknown> | null;
  accountCount: number;
  mappedAccountCount: number;
  unmappedAccountCount: number;
  ledgerGroups: LedgerGroupSummary[];
  accounts: LedgerMappingAccount[];
  sharedDataAccess?: Record<string, unknown> | null;
}

export interface LedgerMappingAssignmentRequest {
  accountId: string;
  ledgerGroupId: string;
  rationale: string;
  effectiveFrom?: string | null;
  correlationId?: string | null;
  assignmentId?: string | null;
}

export interface LedgerMappingAssignmentAuditEvent {
  auditId: string;
  eventType: string;
  occurredAtUtc: string;
  actor: string;
  rationale: string;
  correlationId: string;
  accountId: string;
  accountCode: string;
  fromLedgerGroupId: string | null;
  toLedgerGroupId: string;
  assignmentId: string;
}

export interface LedgerMappingAssignmentResult {
  assignment: Record<string, unknown>;
  account: LedgerMappingAccount;
  auditEvent: LedgerMappingAssignmentAuditEvent;
  workbench: LedgerMappingWorkbench;
}

export interface PermissionCatalogItem {
  name: string;
  value: number;
  group: string;
  description: string;
}

export interface RolePermissionProfile {
  role: string;
  displayName: string;
  description: string;
  isBuiltIn: boolean;
  permissions: string[];
  permissionMask: number;
  baseRole?: string | null;
  createdBy?: string | null;
  createdAtUtc?: string | null;
  updatedBy?: string | null;
  updatedAtUtc?: string | null;
  lastRationale?: string | null;
  lastAuditId?: string | null;
}

export interface RolePermissionCatalog {
  roles: RolePermissionProfile[];
  permissions: PermissionCatalogItem[];
}

export interface RolePermissionProfileUpsertRequest {
  profileName: string;
  displayName: string;
  description?: string | null;
  baseRole: string;
  permissionNames: string[];
  rationale: string;
  correlationId?: string | null;
}

export interface RolePermissionProfileAuditEvent {
  auditId: string;
  eventType: string;
  occurredAtUtc: string;
  actor: string;
  rationale: string;
  correlationId: string;
  profileName: string;
  baseRole: string;
  permissionNames: string[];
  permissionMask: number;
}

export interface RolePermissionProfileUpsertResult {
  profile: RolePermissionProfile;
  catalog: RolePermissionCatalog;
  auditEvent: RolePermissionProfileAuditEvent;
}

export interface UserAccount {
  username: string;
  role: string;
  roleProfileName?: string | null;
  permissionNames: string[];
  permissionMask: number;
  isDisabled: boolean;
  passwordResetRequired: boolean;
  createdAtUtc: string;
  updatedAtUtc: string;
  createdBy: string;
  updatedBy: string;
  lastPasswordResetAtUtc?: string | null;
  disabledAtUtc?: string | null;
  disabledBy?: string | null;
  lastAuditId?: string | null;
}

export interface UserAccountUpsertRequest {
  username: string;
  role: string;
  roleProfileName?: string | null;
  permissionNames?: string[] | null;
  newPassword?: string | null;
  passwordHash?: string | null;
  isDisabled?: boolean | null;
  passwordResetRequired: boolean;
  requestedBy: string;
  rationale: string;
  correlationId?: string | null;
}

export interface UserPasswordResetRequest {
  username: string;
  newPassword?: string | null;
  passwordHash?: string | null;
  passwordResetRequired: boolean;
  revokeSessions: boolean;
  requestedBy: string;
  rationale: string;
  correlationId?: string | null;
}

export interface UserAccountDisableRequest {
  username: string;
  isDisabled: boolean;
  revokeSessions: boolean;
  requestedBy: string;
  rationale: string;
  correlationId?: string | null;
}

export interface UserAccountAuditEvent {
  auditId: string;
  eventType: string;
  occurredAtUtc: string;
  actor: string;
  username: string;
  rationale: string;
  correlationId: string;
  role: string;
  permissionNames: string[];
  permissionMask: number;
  isDisabled: boolean;
  passwordResetRequired: boolean;
  revokedSessionCount: number;
}

export interface UserAccountMutationResult {
  account: UserAccount;
  auditEvent: UserAccountAuditEvent;
  revokedSessionCount: number;
}

export interface UserSessionRevokeRequest {
  username?: string | null;
  revokeAll: boolean;
  requestedBy: string;
  rationale: string;
  correlationId?: string | null;
}

export interface UserSessionRevokeResult {
  auditId: string;
  occurredAtUtc: string;
  actor: string;
  username?: string | null;
  revokedAll: boolean;
  revokedSessionCount: number;
  rationale: string;
  correlationId: string;
}

export type AccessPrincipalKind = "User" | "Group";

export type AccessScopeKind =
  | "Global"
  | "Organization"
  | "Business"
  | "Client"
  | "Fund"
  | "Sleeve"
  | "Vehicle"
  | "InvestmentPortfolio"
  | "LegalEntity"
  | "Account";

export interface UserAccessAssignment {
  assignmentId: string;
  principalId: string;
  principalKind: AccessPrincipalKind;
  scopeKind: AccessScopeKind;
  scopeId?: string | null;
  role: string;
  roleProfileName?: string | null;
  permissionNames: string[];
  permissionMask: number;
  effectiveFrom: string;
  effectiveTo?: string | null;
  grantedBy: string;
  rationale: string;
  correlationId: string;
  version: number;
  createdAtUtc: string;
  updatedAtUtc: string;
  revokedBy?: string | null;
  revokedAtUtc?: string | null;
  revocationReason?: string | null;
  lastAuditId?: string | null;
  approvalLimitAmount?: number | null;
  approvalLimitCurrency?: string | null;
  segregationOfDutiesRule?: string | null;
}

export interface UserAccessAssignmentCreateRequest {
  principalId: string;
  principalKind: AccessPrincipalKind;
  scopeKind: AccessScopeKind;
  scopeId?: string | null;
  role: string;
  roleProfileName?: string | null;
  permissionNames: string[];
  effectiveFrom?: string | null;
  effectiveTo?: string | null;
  rationale: string;
  approvalLimitAmount?: number | null;
  approvalLimitCurrency?: string | null;
  segregationOfDutiesRule?: string | null;
  correlationId?: string | null;
}

export interface UserAccessAssignmentRevokeRequest {
  assignmentId: string;
  expectedVersion: number;
  rationale: string;
  correlationId?: string | null;
}

export interface UserAccessAssignmentQuery {
  principalId?: string | null;
  scopeKind?: AccessScopeKind | null;
  scopeId?: string | null;
  includeRevoked?: boolean;
}

export interface UserAccessAssignmentAuditEvent {
  auditId: string;
  eventType: string;
  occurredAtUtc: string;
  actor: string;
  rationale: string;
  correlationId: string;
  assignmentId: string;
  principalId: string;
  scopeKind: AccessScopeKind;
  scopeId?: string | null;
  permissionNames: string[];
  permissionMask: number;
  version: number;
  approvalLimitAmount?: number | null;
  approvalLimitCurrency?: string | null;
  segregationOfDutiesRule?: string | null;
}

export interface UserAccessAssignmentMutationResult {
  assignment: UserAccessAssignment;
  auditEvent: UserAccessAssignmentAuditEvent;
}

export type ProductMaturity = "Preview" | "Setup" | "Available";

export interface WorkspaceSummary {
  key: WorkspaceKey;
  label: string;
  description: string;
  maturity: ProductMaturity;
}

/** Where a headline figure comes from, so it can be traced without cross-checking another panel. */
export interface MetricProvenance {
  /** The read model or feed the figure is taken from, e.g. "Portfolio workspace". */
  source: string;
  /** When the figure was last confirmed: an ISO timestamp, or display text when none exists. */
  asOf?: string | null;
  /** The accounts, fund or run the figure covers, e.g. "All loaded accounts". */
  scope?: string | null;
}

/** Whether the data behind a figure is current: `stale` is past its budget, `unverified` has no evidence. */
export type MetricFreshness = "fresh" | "stale" | "unverified";

export interface MetricSnapshot {
  financialValue?: WorkstationFinancialValueDto | null;
  id: string;
  label: string;
  value: string;
  /**
   * A change or a short caption under the figure. A bare change ("+8%", "+2") is shown only with a
   * `baseline`; see `resolveMetricDelta` in `@/lib/metric-trust`.
   */
  delta: string;
  tone: "default" | "success" | "warning" | "danger";
  /** What `delta` is measured against, e.g. "vs prior session". */
  baseline?: string;
  provenance?: MetricProvenance;
  freshness?: MetricFreshness;

  /** Producer-declared comparison window; never inferred from the magnitude. */
  comparisonPeriod?: string | null;
  basis?: string | null;
  asOf?: string | null;
  source?: string | null;
  numberPassport?: import("./number-passport-reference").NumberPassportReference | null;
  amountPassport?: import("./amount-passport").AmountPassportReference | null;
  /** Producer-built history, oldest first; a null value is a day the source could not establish. */
  history?: MetricHistoryPoint[] | null;
  /** How the producer rebuilt `history`, shown with the sparkline. */
  historyBasis?: string | null;
}

export interface MetricHistoryPoint {
  date: string;
  value: number | null;
}



/**
 * `GET /api/strategies/{strategyId}/runs` row (`StrategyRunSummary`). The mode, engine and status
 * enums carry `JsonStringEnumConverter`, so they arrive as names such as "Backtest" or "Completed".
 */
export interface StrategyRunSummaryApiRecord {
  parameters?: Record<string, string> | null;
  runId: string;
  strategyId: string;
  strategyName: string;
  mode: "Backtest" | "Paper" | "Live" | string;
  engine: string;
  status: "Pending" | "Running" | "Paused" | "Completed" | "Failed" | "Cancelled" | "Stopped" | string;
  startedAt: string;
  completedAt: string | null;
  datasetReference: string | null;
  feedReference: string | null;
  portfolioId: string | null;
  ledgerReference: string | null;
  netPnl: number | null;
  totalReturn: number | null;
  finalEquity: number | null;
  fillCount: number;
  lastUpdatedAt: string;
  auditReference?: string | null;
  strategyVersionSha256?: string | null;
  dataProvenanceToken?: string | null;
  fundAccountId?: string | null;
  reproducibility?: StrategyRunReproducibility | null;
  datasetIdentity?: string | null;
}
/** "sealed" when the input hash fixes the market data a backtest read; absent for paper and live runs. */
export type StrategyRunReproducibility = "sealed" | "mutable";
export interface StrategyRunRecord {
  reproducibility?: StrategyRunReproducibility | null;
  searchText?: string | null;
  maxDrawdown?: number | null;
  trendValues?: number[] | null;
  trendDates?: string[] | null;
  id: string;
  strategyName: string;
  engine: string;
  mode: "backtest" | "paper" | "live";
  status: "Running" | "Queued" | "Needs Review" | "Completed";
  dataset: string;
  window: string;
  pnl: string;
  sharpe: string;
  lastUpdated: string;
  notes: string;
  promotionState?: string | null;
  netPnl?: number | null;
  totalReturn?: number | null;
  finalEquity?: number | null;
  biasDisclosure?: import("./workstation-6").BiasDisclosure | null;
  netPnlValue?: WorkstationFinancialValueDto | null;
  totalReturnValue?: WorkstationFinancialValueDto | null;
  sharpeMethodology?: string | null;
}

// --- Promotion workflow types ---

export interface PromotionEvaluationResult {
  strategyArtifactId?: string | null;
  runId: string;
  strategyId: string | null;
  strategyName: string | null;
  sourceMode: string | null;
  targetMode: string | null;
  isEligible: boolean;
  sharpeRatio: number;
  maxDrawdownPercent: number;
  totalReturn: number;
  reason: string;
  found: boolean;
  ready: boolean;
  requiresHumanApproval?: boolean;
  requiresManualOverride?: boolean;
  requiredManualOverrideKind?: string | null;
  blockingReasons?: string[] | null;
  /** True when the policy needs recorded walk-forward evidence for this promotion (paper to live). */
  requiresWalkForwardEvidence?: boolean;
  /** Walk-forward evidence recorded on the source run, as the policy judged it. */
  walkForwardEvidence?: StrategyRunWalkForwardEvidence | null;
  /** Facts to weigh before approving. None changes eligibility. */
  disclosures?: PromotionDisclosure[] | null;
  /** The figures behind the selection disclosure; for a paper run, of the backtest it was promoted from. */
  selection?: PromotionSelectionAssessment | null;
  /** The items an approval must confirm, in review order. */
  checklistItems?: string[] | null;
  /** Evidence Vault references recorded with the run that its checklist items can cite. */
  citableEvidenceReferences?: string[] | null;
  /** Reasons the approval cannot go ahead whatever the reviewer enters. */
  approvalBlockers?: Array<{ code: string; message: string }> | null;
  /** The live cooling-off wait; null for a paper promotion or when no wait is configured. */
  coolingOff?: PromotionCoolingOffStatus | null;
  /** The investment theses the run was researched under, with their trial counts. Never a gate. */
  theses?: PromotionThesisLink[] | null;
  /** Whether the run reproduces in another engine; evidence only, never a gate. */
  crossEngineReproduction?: import("./promotion-cross-engine.types").PromotionCrossEngineReproduction | null;
}

/** TimeSpan values serialize as .NET "d.hh:mm:ss" strings. */
export interface PromotionCoolingOffStatus {
  period: string;
  revisionFirstSeenAt: string;
  endsAt: string;
  remaining: string;
  strategyArtifactId: string | null;
  isActive: boolean;
}

export interface PromotionThesisLink {
  thesisId: string;
  title: string;
  relation: string;
  rationale: string;
  invalidatedBy: string | null;
  expectedSign: string | null;
  status: string;
  latestConclusion: string | null;
  candidateCount: number;
  withdrawnCandidateCount: number;
  backtestsOfCandidateVersions: number;
  otherBacktestsOfCandidateStrategies: number;
  trialStatement: string;
}

/** `id` changes with the text, so an acknowledgement names what was read. */
export interface PromotionDisclosure {
  id: string;
  code: string;
  severity: "info" | "warning" | string;
  title: string;
  detail: string;
  requiresAcknowledgement: boolean;
}

/** Ratios are annualized; the probability runs from 0 to 1. */
export interface PromotionSelectionAssessment {
  /** Probability that the true ratio is above zero, before allowing for other variants. */
  probabilisticSharpeRatio?: number | null;
  trialCount: number;
  rawSharpeRatio: number;
  expectedMaximumSharpeRatio?: number | null;
  deflatedSharpeProbability?: number | null;
  returnsRetained: boolean;
  notComputedReason?: string | null;
}

export interface PromotionChecklistReview {
  item: string;
  evidenceReference?: string | null;
  note?: string | null;
}

/** Out-of-sample evidence recorded on a run from a retained walk-forward report. Drawdown is a fraction (0.12 = 12%). */
export interface StrategyRunWalkForwardEvidence {
  outOfSampleSharpeRatio: number;
  outOfSampleMaxDrawdownPercent: number;
  degradationRatio: number;
  windowCount: number;
  recordedAt: string;
  sourceReference?: string | null;
  /** The retained report the figures were derived from; absent on older evidence, which the live gate refuses. */
  reportId?: string | null;
}

/** Body of POST /api/promotion/runs/{runId}/walk-forward-evidence. */
export interface RecordWalkForwardEvidenceRequest {
  reportId: string;
}

export interface WalkForwardWindowRequest {
  trainingRunId: string;
  testRunId: string;
}

/** Body of POST /api/promotion/runs/{runId}/walk-forward-reports. */
export interface CreateWalkForwardReportRequest {
  windows: WalkForwardWindowRequest[];
}

export interface RetainedWalkForwardWindow {
  trainingRunId: string;
  trainFrom: string;
  trainTo: string;
  trainSharpeRatio: number;
  testRunId: string;
  testFrom: string;
  testTo: string;
  testSharpeRatio: number;
}

/** A report the server derived from retained backtests of the exact strategy revision under review. Drawdown is a fraction. */
export interface RetainedWalkForwardReport {
  reportId: string;
  runId: string;
  windows: RetainedWalkForwardWindow[];
  outOfSampleSharpeRatio: number;
  outOfSampleMaxDrawdownPercent: number;
  degradationRatio: number;
  outOfSampleDays: number;
  disclosures: string[];
  recordedBy: string;
  recordedAt: string;
}

export interface WalkForwardCandidateRun {
  runId: string;
  from: string;
  to: string;
  sharpeRatio: number;
}

export interface WalkForwardReportList {
  reports: RetainedWalkForwardReport[];
  candidates: WalkForwardCandidateRun[];
}

export interface PromotionDecisionResult {
  success: boolean;
  promotionId: string | null;
  newRunId: string | null;
  reason: string;
  auditReference?: string | null;
  approvedBy?: string | null;
  /** Stable code of the refusal, e.g. PROMOTION_COOLING_OFF or RUN_RETIRED; null otherwise. */
  blockerCode?: string | null;
}

export interface PromotionRecord {
  strategyArtifactId?: string | null;
  liveAuthorizationStatus?: { state: string; reason?: string | null } | null;
  liveAuthorization?: {
    fundAccountId: string;
    allowedSymbols: string[];
    maxOrderNotional: number;
    /** The run's capital budget (USD gross exposure ceiling); absent on grants made without one. */
    maxGrossExposure?: number | null;
    /** The run's loss limit (USD its own book may lose before opening orders are refused); absent on grants without one. */
    maxRunLoss?: number | null;
    currency: string;
    expiresAt: string;
  } | null;
  promotionId: string;
  strategyId: string;
  strategyName: string;
  sourceRunType: string;
  targetRunType: string;
  runId?: string;
  sourceRunId?: string | null;
  targetRunId?: string | null;
  decision?: string | null;
  approvedBy?: string | null;
  approvalReason?: string | null;
  reviewNotes?: string | null;
  approvalChecklist?: string[] | null;
  evidenceReferences?: string[] | null;
  /** What was confirmed item by item; absent when the approval gave only the checklist. */
  checklistReviews?: PromotionChecklistReview[] | null;
  /** What the evaluation disclosed at approval, and which of it was acknowledged. */
  disclosures?: PromotionDisclosure[] | null;
  acknowledgedDisclosures?: string[] | null;
  auditReference?: string | null;
  manualOverrideId?: string | null;
  qualifyingSharpe: number;
  qualifyingMaxDrawdownPercent: number;
  qualifyingTotalReturn: number;
  promotedAt: string;
}

// --- Execution / paper session types ---

export interface PaperSessionSummary {
  sessionId: string;
  strategyId: string;
  strategyName: string | null;
  initialCash: number;
  createdAt: string;
  closedAt: string | null;
  isActive: boolean;
}

export interface ExecutionPortfolioSnapshot {
  cash: number;
  portfolioValue: number;
  unrealisedPnl: number;
  realisedPnl: number;
  positions: ExecutionPositionSnapshot[];
  asOf: string;
}

export interface ExecutionPositionSnapshot {
  symbol: string;
  quantity: number;
  averageCostBasis: number;
  currentPrice: number;
  marketValue: number;
  unrealisedPnl: number;
  realisedPnl: number;
}

export interface SessionOrderHistoryEntry {
  orderId: string;
  symbol: string;
  side: string;
  type: string;
  quantity: number;
  filledQuantity: number;
  averageFillPrice: number | null;
  status: string;
  createdAt: string;
  updatedAt: string;
}

export interface PaperSessionDetail {
  summary: PaperSessionSummary;
  symbols: string[];
  portfolio: ExecutionPortfolioSnapshot | null;
  orderHistory: SessionOrderHistoryEntry[] | null;
}

export interface PaperSessionReplayVerification {
  summary: PaperSessionSummary;
  symbols: string[];
  replaySource: string;
  isConsistent: boolean;
  mismatchReasons: string[];
  currentPortfolio: ExecutionPortfolioSnapshot | null;
  replayPortfolio: ExecutionPortfolioSnapshot;
  verifiedAt: string;
  comparedFillCount: number;
  comparedOrderCount: number;
  comparedLedgerEntryCount: number;
  lastPersistedFillAt: string | null;
  lastPersistedOrderUpdateAt: string | null;
  verificationAuditId: string | null;
}

export interface ExecutionAuditEntry {
  auditId: string;
  category: string;
  action: string;
  outcome: string;
  occurredAt: string;
  actor: string | null;
  brokerName: string | null;
  orderId: string | null;
  runId: string | null;
  symbol: string | null;
  correlationId: string | null;
  message: string | null;
  metadata: Record<string, string> | null;
}

export interface ExecutionCircuitBreakerState {
  isOpen: boolean;
  reason: string | null;
  changedBy: string | null;
  changedAt: string | null;
}

export interface ExecutionManualOverride {
  overrideId: string;
  kind: string;
  reason: string;
  createdBy: string;
  createdAt: string;
  expiresAt: string | null;
  symbol: string | null;
  strategyId: string | null;
  runId: string | null;
}

export interface CancelAllPreview {
  scope: "ConfiguredOrderManager";
  eligible: boolean;
  scopeDescription: string;
  verificationLimit: string;
  unavailableReason?: string | null;
  observedAt: string;
  openOrderCount?: number | null;
  orderIds?: string[] | null;
}

export interface ExecutionControlSnapshot {
  cancelAll?: CancelAllPreview | null;
  circuitBreaker: ExecutionCircuitBreakerState;
  defaultMaxPositionSize: number | null;
  symbolPositionLimits: Record<string, number>;
  manualOverrides: ExecutionManualOverride[];
  asOf: string;
  version: number;
}

export interface UpdateExecutionPositionLimitRequest {
  maxPositionSize: number | null;
  reason?: string | null;
}

export interface UpdateExecutionCircuitBreakerRequest {
  isOpen: boolean;
  reason?: string | null;
  correlationId?: string | null;
}

export type KillSwitchSweepOutcome = "Completed" | "Partial" | "Failed";

export interface KillSwitchSweepFailure {
  orderId: string;
  symbol: string | null;
  reason: string;
}

export interface KillSwitchSweepResult {
  outcome: KillSwitchSweepOutcome;
  requested: number;
  cancelled: number;
  stillWorking: KillSwitchSweepFailure[];
  brokerVerified?: boolean | null;
  localBookOnly?: boolean | null;
  brokerViewUnavailable?: boolean | null;
  brokerViewError?: string | null;
  /** The broker listing carried no completeness guarantee, so an empty listing does not prove an empty book. */
  brokerListingUncertified?: boolean | null;
}

/**
 * Opening the breaker returns the snapshot plus the coupled cancel-all sweep. Closing it - or any
 * composition without an `IOrderManager` - returns a bare snapshot, so `sweep` stays optional.
 */
export interface ExecutionCircuitBreakerActivationResponse extends ExecutionControlSnapshot {
  sweep?: KillSwitchSweepResult | null;
}

export interface RiskRuleStatus {
  ruleName: string;
  state: "Healthy" | "Observe" | "Constrained";
  summary: string;
  isBreached: boolean;
  threshold: string;
  currentValue: string;
  asOf: string;
  recentViolations: string[];
  /** Current/threshold percent; null when the rule has no measurable utilization. */
  utilizationPercent?: number | null;
  /** Enforced outcome tier: Warning flags, Error rejects, Escalate parks, Critical trips the breaker. */
  severity?: string | null;
}

export interface RiskRuleConfig {
  ruleName: string;
  defaultMaxPositionSize: number | null;
  symbolPositionLimits: Record<string, number> | null;
  maxDrawdownPercent: number | null;
  maxOrdersPerMinute: number | null;
  maxGrossExposure?: number | null;
  maxSymbolConcentrationPercent?: number | null;
  maxOrderNotional?: number | null;
  escalateOrderNotional?: number | null;
  /** Absolute per-order quantity ceiling for the fat-finger gate. */
  maxOrderQuantity?: number | null;
  /** Maximum aggressive price deviation from the market touch, in percent. */
  maxPriceDeviationPercent?: number | null;
  /**
   * Aggressive price deviation, in percent, beyond which an order is parked for approval rather
   * than rejected. Set below `maxPriceDeviationPercent` or the fat-finger band refuses first and
   * the collar never fires.
   */
  priceCollarPercent?: number | null;
  /** DailyLossLimit only: the host-configured daily loss limit (read-only); null when unset. */
  maxDailyLoss?: number | null;
}

export interface RiskRuleConfigUpdateRequest {
  defaultMaxPositionSize?: number | null;
  symbolPositionLimits?: Record<string, number | null> | null;
  maxDrawdownPercent?: number | null;
  maxOrdersPerMinute?: number | null;
  reason?: string | null;
  maxGrossExposure?: number | null;
  maxSymbolConcentrationPercent?: number | null;
  maxOrderNotional?: number | null;
  escalateOrderNotional?: number | null;
  /** Absolute per-order quantity ceiling for the fat-finger gate. */
  maxOrderQuantity?: number | null;
  /** Maximum aggressive price deviation from the market touch, in percent. */
  maxPriceDeviationPercent?: number | null;
  /**
   * Aggressive price deviation, in percent, beyond which an order is parked for approval rather
   * than rejected. Set below `maxPriceDeviationPercent` or the fat-finger band refuses first and
   * the collar never fires.
   */
  priceCollarPercent?: number | null;
  /**
   * DrawdownCircuitBreaker only: clears the persisted equity high-water mark so drawdown is measured
   * from the current book. Requires `reason`; the reset is audited.
   */
  resetDrawdownHighWaterMark?: boolean | null;
}

/**
 * Option contract identity on a parked order or one of its legs, as the server serializes
 * `OptionContractIdentity`. Every member is nullable server-side and is written as `null`
 * rather than omitted.
 */
export interface RiskEscalationOptionContract {
  underlyingSymbol: string | null;
  /** Calendar date, e.g. "2026-12-18". */
  expirationDate: string | null;
  strikePrice: number | null;
  /** Normalized right code ("C" or "P") where available. */
  right: string | null;
  multiplier: string | null;
  contractMonth: string | null;
  tradingClass: string | null;
  localSymbol: string | null;
}

/**
 * One leg of a parked multi-leg order, as the server serializes `OrderLeg`. The order-level
 * `side` and `positionIntent` are written as enum names by the escalation projection; the enums
 * of a leg arrive as ordinals because the endpoint serializes the leg record directly.
 */
export interface RiskEscalationOrderLeg {
  symbol: string;
  /** `OrderSide` ordinal: 0 Buy, 1 Sell. */
  side: number;
  ratioQuantity: number;
  /** `PositionIntent` ordinal: 0 BuyToOpen, 1 BuyToClose, 2 SellToOpen, 3 SellToClose. */
  positionIntent: number | null;
  optionContract: RiskEscalationOptionContract | null;
}

/** A parked risk escalation awaiting (or resolved by) governed operator approval. */
export interface RiskEscalation {
  escalationId: string;
  symbol: string;
  side: string;
  type: string;
  quantity: number;
  limitPrice: number | null;
  reason: string;
  ruleName: string | null;
  status: "PendingApproval" | "Approved" | "Denied" | "Released";
  parkedAt: string;
  resolvedBy: string | null;
  resolutionReason: string | null;
  resolvedAt: string | null;
  // The rest of what the approver is authorizing. The server writes each of these on every
  // escalation and uses null where the order does not carry the term.
  stopPrice: number | null;
  /** Trailing-stop offset as a price amount. */
  trailPrice: number | null;
  /** Trailing-stop offset in percent units (2.5 means 2.5%). */
  trailPercent: number | null;
  /** `TimeInForce` name: "Day", "GoodTilCancelled", "ImmediateOrCancel" or "FillOrKill". */
  timeInForce: string | null;
  /**
   * Dollar amount the broker routes when the order is sized in dollars rather than quantity;
   * null for a quantity-sized order. When set, `quantity` is not the size of the order.
   */
  routedNotional: number | null;
  fundAccountId: string | null;
  strategyId: string | null;
  /** `PositionIntent` name: "BuyToOpen", "BuyToClose", "SellToOpen" or "SellToClose". */
  positionIntent: string | null;
  optionContract: RiskEscalationOptionContract | null;
  legs: RiskEscalationOrderLeg[] | null;
  /** Who submitted the parked order; null when the entry predates submitter binding. */
  submittedBy?: string | null;
  releasedBy?: string | null;
  releasedAt?: string | null;
  /**
   * Approver-separation result for the listing caller, computed by the server from the rule the
   * approve endpoint enforces. Absent on resolution responses and from older servers.
   */
  approverSeparation?: RiskEscalationApproverSeparation | null;
  /** The reason the submitter gave with the order, when they gave one. */
  submitterRationale?: string | null;
}

export interface RiskEscalationApproverSeparation {
  canApprove: boolean;
  reason: string | null;
  /** The identity the server resolved for this session. */
  approver: string;
}

/** Result of approving a parked escalation, with the release attempt when one was made. */
export interface RiskEscalationApprovalResponse {
  escalation: RiskEscalation;
  releaseResult: OrderResult | null;
}

export type OperatorWorkItemKind =
  | "PaperReplay"
  | "PromotionReview"
  | "BrokerageSync"
  | "SecurityMasterCoverage"
  | "ReconciliationBreak"
  | "ReportPackApproval"
  | "ProviderTrustGate"
  | "ExecutionControl"
  | "LedgerPeriodClose"
  | "BrokerExecutionReconciliation"
  | "RunEvidenceGap"
  | "DiscoveryMembershipChange"
  | "StrategyRunReview";

export type OperatorWorkItemTone = "Info" | "Success" | "Warning" | "Critical";
export type TradingAcceptanceGateStatus = "Ready" | "ReviewRequired" | "Blocked" | "Unknown";

export interface OperatorWorkItem {
  workItemId: string;
  kind: OperatorWorkItemKind;
  label: string;
  detail: string;
  tone: OperatorWorkItemTone;
  createdAt: string;
  runId: string | null;
  fundAccountId: string | null;
  auditReference: string | null;
  workspace?: string | null;
  targetRoute?: string | null;
  targetPageTag?: string | null;
  scope?: string | null;
  requiredSignoffRole?: string | null;
  toleranceProfileId?: string | null;
  signoffStatus?: string | null;
}

export interface OperatorInbox {
  asOf: string;
  items: OperatorWorkItem[];
  criticalCount: number;
  warningCount: number;
  reviewCount: number;
  summary: string;
}

export interface WorkflowAction {
  actionId: string;
  label: string;
  detail: string;
  targetPageTag: string;
  tone: string;
  workItemKind: OperatorWorkItemKind | null;
  routePrefixes: string[];
  routeContains: string[];
  aliases: string[];
}

export interface WorkflowDefinition {
  workflowId: string;
  title: string;
  summary: string;
  workspaceId: string;
  workspaceTitle: string;
  entryPageTag: string;
  tone: string;
  actions: WorkflowAction[];
  evidenceTags: string[];
  marketPatternTags: string[];
}

export interface WorkflowLibrary {
  generatedAt: string;
  workflows: WorkflowDefinition[];
  actions: WorkflowAction[];
}

export interface WorkflowPreset {
  presetId: string;
  name: string;
  description: string | null;
  workflowId: string;
  workflowTitle: string;
  actionId: string | null;
  actionLabel: string;
  workspaceId: string;
  workspaceTitle: string;
  targetPageTag: string;
  tags: string[];
  isPinned: boolean;
  createdAt: string;
  updatedAt: string;
  lastUsedAt: string | null;
  viewStateEnvelope?: string | null;
}

export interface WorkflowPresetLibrary {
  generatedAt: string;
  presets: WorkflowPreset[];
}

export interface OperatorWorkflowHomeSummary {
  generatedAt: string;
  hasOperatingContext: boolean;
  operatingContextLabel: string;
  fundDisplayName: string;
  workspaces: WorkspaceWorkflowSummary[];
  assuranceScore?: MeridianAssuranceScore | null;
}

export interface WorkspaceWorkflowSummary {
  workspaceId: string;
  workspaceTitle: string;
  statusLabel: string;
  statusDetail: string;
  statusTone: string;
  nextAction: WorkflowNextAction;
  primaryBlocker: WorkflowBlockerSummary;
  evidence: WorkflowEvidenceBadge[];
}

export interface WorkflowNextAction {
  label: string;
  detail: string;
  targetPageTag: string;
  tone: string;
}

export interface WorkflowBlockerSummary {
  code: string;
  label: string;
  detail: string;
  tone: string;
  isBlocking: boolean;
}

export interface WorkflowEvidenceBadge {
  label: string;
  value: string;
  tone: string;
}

export interface WorkflowPresetSaveRequest {
  presetId?: string | null;
  name: string;
  description?: string | null;
  workflowId: string;
  actionId?: string | null;
  tags?: string[] | null;
  isPinned: boolean;
  viewStateEnvelope?: string | null;
}

export type OperationsWorkflowStatus =
  | "NotStarted"
  | "CollectingBrokerData"
  | "SecurityMasterValidation"
  | "LedgerPostingDraft"
  | "ReconciliationActive"
  | "ApprovalPending"
  | "ReadyForClose"
  | "Closed"
  | "Blocked";

export type OperationsGateStatus = "NotStarted" | "InProgress" | "Passed" | "ReviewRequired" | "Blocked";
export type OperationsGateKey = "BrokerIngest" | "SecurityMaster" | "LedgerPosting" | "Reconciliation" | "Approval";
export type OperationsBrokerIntakeState = "Pending" | "Imported" | "Normalized" | "MatchedToInternalRun" | "Complete";
export type OperationsSecurityMasterState = "Pending" | "ResolvedAllInstruments" | "OverridesRequested" | "OverridesApproved" | "Complete";
export type OperationsLedgerPostingState = "Pending" | "Drafted" | "Validated" | "Posted" | "Complete";
export type OperationsReconciliationState = "Pending" | "AutoMatched" | "ExceptionsOpen" | "InReview" | "Cleared" | "Complete";
export type OperationsReconciliationLaneStatus = "Missing" | "Ready" | "ReviewRequired" | "Blocked";
export type OperationsApprovalState = "Pending" | "Submitted" | "ReviewerAssigned" | "Approved" | "Rejected";

export interface OperationsEvidenceLink {
  evidenceId: string;
  label: string;
  route: string | null;
  source: string | null;
  capturedAtUtc: string | null;
}

export interface OperationsWorkflowBlocker {
  code: string;
  message: string;
  gate: OperationsGateKey | null;
  severity: string;
  evidenceLinks: OperationsEvidenceLink[];
}

export interface OperationsNextAction {
  code: string;
  label: string;
  route: string | null;
  gate: OperationsGateKey | null;
}

export interface OperationsGate {
  gateKey: OperationsGateKey;
  displayName: string;
  status: OperationsGateStatus;
  isRequired: boolean;
  description: string;
  blockers: OperationsWorkflowBlocker[];
  nextActions: OperationsNextAction[];
  completedAtUtc: string | null;
  completedBy: string | null;
}

export interface OperationsContinuityWorkflowSummary {
  workflowId: string;
  fundAccountId: string;
  periodId: string;
  ledgerBookId?: string | null;
  securityMasterSnapshotId: string | null;
  brokerSource: string;
  status: OperationsWorkflowStatus;
  version: number;
  createdAtUtc: string;
  updatedAtUtc: string;
  gates: OperationsGate[];
  nextActions: OperationsNextAction[];
}

export interface OperationsTimelineEntry {
  auditId: string;
  occurredAtUtc: string;
  workflowId: string;
  fundAccountId: string;
  periodId: string;
  eventType: string;
  fromState: OperationsWorkflowStatus;
  toState: OperationsWorkflowStatus;
  gate: OperationsGateKey | null;
  fromGateStatus: OperationsGateStatus | null;
  toGateStatus: OperationsGateStatus | null;
  actor: string;
  rationale: string | null;
  correlationId: string | null;
  references: OperationsEvidenceLink[];
  previousHash: string | null;
  currentHash: string;
}

export interface OperationsBreakCase {
  breakId: string;
  checkId: string;
  category: string;
  severity: string;
  status: string;
  owner: string | null;
  dueDate: string | null;
  expectedSource: string | null;
  actualSource: string | null;
  expectedAmount: number | null;
  actualAmount: number | null;
  variance: number | null;
  securityId: string | null;
  symbol: string | null;
  suggestedAction: string | null;
  evidenceLinks: OperationsEvidenceLink[];
  escalationLevel?: string | null;
  escalationReason?: string | null;
  escalatedAtUtc?: string | null;
  slaState?: string | null;
  slaDueAtUtc?: string | null;
  materiality?: number | null;
  rootCauseCode?: string | null;
  approvalState?: string | null;
  blockedOutputs?: string[] | null;
  measures?: ReconciliationBreakMeasure[] | null;
  disposition?: ReconciliationBreakDisposition | null;
  dispositionReason?: string | null;
  supersedingBreakId?: string | null;
  dispositionApprovedBy?: string | null;
  dispositionApprovalReference?: string | null;
  dispositionEvidenceHash?: string | null;
  disposedAtUtc?: string | null;
}

export interface OperationsReconciliationLaneSummary {
  laneId: string;
  label: string;
  status: OperationsReconciliationLaneStatus;
  isReady: boolean;
  breakCount: number;
  summary: string;
  routeHint: string | null;
  evidenceLinks: OperationsEvidenceLink[];
  requiredActions?: string[] | null;
}

export interface OperationsApproval {
  approvalId: string;
  status: OperationsApprovalState;
  operator: string | null;
  reviewer: string | null;
  rationale: string | null;
  submittedAtUtc: string | null;
  decidedAtUtc: string | null;
  evidenceLinks: OperationsEvidenceLink[];
}

export interface OperationsLedgerPreview {
  previewId: string;
  status: string;
  ledgerBatchId: string | null;
  generatedAtUtc: string | null;
  evidenceLinks: OperationsEvidenceLink[];
}

export interface OperationsReportPackReadiness {
  isReady: boolean;
  reportPackId: string | null;
  blockingReason: string | null;
  evidenceLinks: OperationsEvidenceLink[];
}

export type FundAuditEvidenceCategoryKey =
  | "SourceRecords"
  | "NormalizedActivity"
  | "ReconciliationCases"
  | "LedgerEvidence"
  | "Approvals"
  | "ReportPack"
  | "Exports"
  | "RestatementLineage";

export interface FundAuditEvidenceCategorySummary {
  key: FundAuditEvidenceCategoryKey;
  label: string;
  isComplete: boolean;
  status: string;
  evidenceCount: number;
  evidenceIds: string[];
  route: string | null;
}

export interface FundAuditPackReadiness {
  isComplete: boolean;
  generatedInSeconds: number;
  slaTargetSeconds: number;
  slaMet: boolean;
  missingEvidenceCategories: FundAuditEvidenceCategoryKey[];
  warnings: string[];
  evidenceCategorySummaries: FundAuditEvidenceCategorySummary[];
}

export interface OperationsAccountingRecordSummary {
  recordId: string;
  isAuditReady: boolean;
  completeCategoryCount: number;
  requiredCategoryCount: number;
  summary: string;
  evidenceCategories: OperationsAccountingRecordEvidenceCategory[];
  evidenceLinks: OperationsEvidenceLink[];
  auditPackReadiness?: FundAuditPackReadiness | null;
}

export interface OperationsAccountingRecordEvidenceCategory {
  key: string;
  label: string;
  isComplete: boolean;
  status: string;
  routeHint: string | null;
  evidenceLinks: OperationsEvidenceLink[];
  requiredEvidence?: string[] | null;
}

export interface OperationsDashboardMetric {
  metricId: string;
  label: string;
  value: string;
  status: EvidenceStatus;
  detail: string;
  routeHint: string | null;
  evidenceLinks: OperationsEvidenceLink[];
  requiredActions?: string[] | null;
}

export interface OperationsDashboardSummary {
  dashboardId: string;
  stage: string;
  status: EvidenceStatus;
  isReady: boolean;
  readyMetricCount: number;
  totalMetricCount: number;
  summary: string;
  metrics: OperationsDashboardMetric[];
  evidenceLinks: OperationsEvidenceLink[];
  requiredActions?: string[] | null;
}

export interface OperationsEvidencePackageSummary {
  requiredForClose?: boolean;
  packageId: string;
  label: string;
  status: EvidenceStatus;
  isReady: boolean;
  summary: string;
  routeHint: string | null;
  completeCategoryCount: number;
  requiredCategoryCount: number;
  evidenceLinkCount: number;
  evidenceLinks: OperationsEvidenceLink[];
  requiredActions?: string[] | null;
}

export interface OperationsReviewedAutomationSummary {
  summaryId: string;
  stage: string;
  status: EvidenceStatus;
  requiresHumanReview: boolean;
  summary: string;
  allowedUseCases: string[];
  prohibitedActions: string[];
  evidenceLinks: OperationsEvidenceLink[];
  requiredActions?: string[] | null;
  artifacts?: OperationsReviewedAutomationArtifact[] | null;
}

export interface OperationsReviewedAutomationArtifact {
  artifactId: string;
  artifactKind: string;
  title: string;
  status: EvidenceStatus;
  requiresHumanReview: boolean;
  confidencePercent?: number | null;
  sourceSummary: string;
  suggestedOperatorAction: string;
  blockedMaterialAction: string;
  evidenceLinks: OperationsEvidenceLink[];
  reviewChecklist?: string[] | null;
}

export interface OperationsApproverSeparation {
  canDecide: boolean;
  reason: string | null;
  /** The identity the server resolved for this session. */
  reviewer: string;
}

export interface OperationsContinuityWorkflow extends OperationsContinuityWorkflowSummary {
  /** Eligibility of the current session to decide the pending approval, from the detail read; null when none is pending. */
  approverSeparation?: OperationsApproverSeparation | null;
  brokerIntakeState: OperationsBrokerIntakeState;
  securityMasterState: OperationsSecurityMasterState;
  ledgerPostingState: OperationsLedgerPostingState;
  reconciliationState: OperationsReconciliationState;
  approvalState: OperationsApprovalState;
  timeline: OperationsTimelineEntry[];
  breakCases: OperationsBreakCase[];
  ledgerPreview: OperationsLedgerPreview | null;
  approvals: OperationsApproval[];
  reportPackReadiness: OperationsReportPackReadiness;
  closeChecklist: OperationsCloseChecklistTask[];
  closeReadiness: OperationsCloseReadiness | null;
  closePackage: OperationsClosePackagePublication | null;
  dashboardSummary?: OperationsDashboardSummary | null;
  evidencePackages?: OperationsEvidencePackageSummary[] | null;
  reviewedAutomation?: OperationsReviewedAutomationSummary | null;
  accountingRecordSummary?: OperationsAccountingRecordSummary | null;
  reconciliationLanes?: OperationsReconciliationLaneSummary[] | null;
  evidenceLinks: OperationsEvidenceLink[];
  blockers: OperationsWorkflowBlocker[];
}

export type OperationsActionOrigin =
  | "HumanOperator"
  | "AutomationSuggestion"
  | "AssistantDraft"
  | "AutomationAssistant";

export interface OperationsStartWorkflowRequest {
  fundAccountId: string;
  periodId: string;
  securityMasterSnapshotId?: string | null;
  brokerSource?: string | null;
  actor: string;
  rationale?: string | null;
  correlationId?: string | null;
  evidenceLinks?: OperationsEvidenceLink[] | null;
}

export interface OperationsTransitionRequest {
  expectedVersion: number;
  actor: string;
  rationale?: string | null;
  correlationId?: string | null;
  evidenceLinks?: OperationsEvidenceLink[] | null;
  evidenceReferenceIds?: string[] | null;
}

export interface OperationsGatePostureRequest extends OperationsTransitionRequest {
  providerAccountLinked?: boolean | null;
  providerSyncStale?: boolean | null;
  securityCoverageIssueCount?: number | null;
  securityAccountingIssueCount?: number | null;
  ledgerPreviewAvailable?: boolean | null;
  ledgerDraftBalanced?: boolean | null;
  ledgerPostingValidated?: boolean | null;
  openCriticalBreakCount?: number | null;
  openNonCriticalBreakCount?: number | null;
  reportPackReady?: boolean | null;
  reportPackId?: string | null;
  providerRequiredCapabilityGaps?: string[] | null;
  providerDegradedCapabilityGaps?: string[] | null;
}

export interface OperationsSecurityMasterResolveRequest {
  expectedVersion: number;
  actor: string;
  rationale?: string | null;
  correlationId?: string | null;
  unresolvedInstrumentCount?: number;
  overrideRequestCount?: number;
  overridesApproved?: boolean;
  missingAccountingTermCount?: number;
  evidenceLinks?: OperationsEvidenceLink[] | null;
}

export interface OperationsSecurityMasterOverrideApprovalRequest {
  expectedVersion: number;
  actor: string;
  overrideId: string;
  rationale: string;
  policyReference: string;
  expiresOn?: string | null;
  correlationId?: string | null;
  evidenceLinks?: OperationsEvidenceLink[] | null;
  actionOrigin?: OperationsActionOrigin | null;
}

export interface OperationsLedgerDraftRequest {
  expectedVersion: number;
  actor: string;
  previewId: string;
  isBalanced: boolean;
  rationale?: string | null;
  correlationId?: string | null;
  hasSecurityMasterProvenance?: boolean;
  hasIdempotencyKey?: boolean;
  ledgerBatchId?: string | null;
  evidenceLinks?: OperationsEvidenceLink[] | null;
  hasSecurityMasterApproval?: boolean;
  hasLedgerMappings?: boolean;
}
