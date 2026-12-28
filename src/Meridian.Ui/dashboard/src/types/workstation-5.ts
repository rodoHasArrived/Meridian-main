import type { WorkstationFinancialValueDto } from "./financial-value";
import type {
  AccountingBookContext,
  AccountingRulePackReference,
  EconomicEventReference,
  JournalEntryLifecycleTransition,
  KillSwitchSweepFailure,
  LedgerDimensionSet,
  OperationsActionOrigin,
  ProjectionLineage,
  ReconciliationBreakExplanation,
  ReconciliationBreakDisposition,
  ReconciliationBreakMeasure,
  ReconciliationBreakQueueStatus,
  ReconciliationCaseCommentVisibility,
  ReconciliationCaseLifecycleState,
  ReconciliationCasePriority,
  ReconciliationCaseSlaState,
  ReconciliationCaseworkAction,
} from "../types";

export interface StatementMatchAllocation {
  recordId: string;
  evidenceReference: string;
  /** The identifier the record itself states. */
  instrument: string | null;
  /** The label it was compared under when the two sides name one security differently. */
  comparedAs?: string | null;
  recordDate: string | null;
  settlementDate: string | null;
  quantity: string | null;
  amount: string | null;
  currency: string | null;
  unitPrice?: string | null;
  transactionType?: string | null;
  externalTransactionId?: string | null;
  /** Absent when the record was already in the comparison currency. */
  fxConversion?: StatementFxConversion | null;
}

export interface StatementFxConversion {
  fromCurrency: string;
  toCurrency: string;
  sourceAmount: string;
  rate: string;
  rateDate: string | null;
  method: string | null;
  source: string | null;
}

export interface StatementMatchResidual {
  measure: string;
  unit: string;
  sourceTotal: string;
  ledgerTotal: string;
  residual: string;
  tolerance: string | null;
}

export interface BankActivityMatchEvidence {
  classifications?: Array<{
    lineId: string; bookingDate: string; valueDate: string; amount: string; category: string;
    rule: string; reason: string; reviewRequired: boolean;
  }> | null;
  rule: string;
  status: string;
  candidateCount: number;
  accountId: string;
  currency: string;
  statementReceiptId: string;
  statementBatchId: string;
  statementRevision: number;
  statementLineIds: string[];
  feed: Array<{ receiptId: string; batchId: string; lineId: string; revision: number; bookingDate: string; amount: string }>;
  ledgerEntryIds: string[];
  statementTotal: string | null;
  feedTotal: string | null;
  residual: string | null;
  evidenceDigest: string;
}

export interface RetainedStatementMatchEvidence {
  bankActivity?: BankActivityMatchEvidence | null;
  /** Why the stated market value was not compared; absent when nothing was skipped. */
  marketValueNotCompared?: string | null;
  tier: "Exact" | "Tolerance" | "Candidate" | "Unmatched";
  explanation: string;
  confidence: string | null;
  amountMeasure: string | null;
  ruleIds: string[];
  sourceAllocations: StatementMatchAllocation[];
  ledgerAllocations: StatementMatchAllocation[];
  residuals: StatementMatchResidual[];
}

export interface RetainedStatementCaseEvidence {
  runId: string;
  matchArtifactSha256: string;
  tolerancePolicy: { profileId: string; version: number; effectiveDate: string; comparisonPolicyFingerprint: string };
  match: RetainedStatementMatchEvidence;
}

export interface ReconciliationBreakLineage {
  identityScopeId?: string | null;
  lineageId: string;
  comparisonScopeId: string;
  occurrenceId: string;
  occurrenceNumber: number;
  observationState: "New" | "Aging" | "Recurring" | "Cleared";
  firstObservedAt: string;
  occurrenceFirstObservedAt: string;
  lastObservedAt: string;
  lastObservedRunId: string;
  clearedAt?: string | null;
  clearedByRunId?: string | null;
  regrouping?: {
    kind: "Split" | "Merged";
    priorRunId: string;
    priorBreakIds: string[];
    group: {
      matchGroupId: string;
      sourceSubjects: { evidenceReference: string; sourceSubjectId: string }[];
      evidence: RetainedStatementCaseEvidence;
    };
  } | null;
}

export interface ReconciliationAdjustmentReview {
  journalEntryId: string;
  status: ManualJournalEntryStatus | "Unavailable";
  periodId?: string | null;
  lines: { side: AccountingTemplateLineSide; accountPath: string; amount: string; currency: string }[];
  projectedCashResidual?: string | null;
  currency: string;
  blockedReason?: string | null;
  transferBreakId?: string | null;
}

export interface ReconciliationBreakQueueItem {
  fundProfileId?: string | null;
  adjustmentReview?: ReconciliationAdjustmentReview | null;
  bankProposal?: {
    fingerprint: string; category: string; rule: string; statementLineId: string; bankLineId: string;
    accountingDate: string; amount: string; currency: string; cashSide: "Debit" | "Credit";
    cashAccountPath: string; offsetAccountPaths: string[]; chartVersion: string;
    counterpart?: { breakId: string; financialAccountId: string; accountName: string; externalTransactionId: string } | null;
    settlements?: { id: string; kind: string; reference: string; party: string; dueDate: string; openAmount: string; offsetAccountPath: string }[] | null;
  } | null;
  lineage?: ReconciliationBreakLineage | null;
  statementEvidence?: RetainedStatementCaseEvidence | null;
  manualMatchGroup?: import("./statement-run-detail.types").StatementManualMatchGroup | null;
  breakId: string;
  runId: string;
  strategyName: string;
  category: string;
  severity?: "Info" | "Low" | "Medium" | "High" | "Critical";
  status: ReconciliationBreakQueueStatus;
  variance: number;
  varianceExact?: string;
  permittedCommands?: Array<{ action: string; enabled: boolean; disabledReason: string | null }> | null;
  instrumentId?: string | null;
  reason: string;
  assignedTo: string | null;
  detectedAt: string;
  lastUpdatedAt: string;
  reviewedBy: string | null;
  reviewedAt: string | null;
  resolvedBy: string | null;
  resolvedAt: string | null;
  resolutionNote: string | null;
  exceptionRoute?: string | null;
  toleranceProfileId?: string | null;
  toleranceBand?: number | null;
  toleranceBandExact?: string | null;
  requiredSignoffRole?: string | null;
  signoffStatus?: string | null;
  tenantId?: string | null;
  companyId?: string | null;
  fundAccountId?: string | null;
  /** The account number at the broker or bank. Mask it wherever it is shown or exported. */
  externalAccountId?: string | null;
  explainabilitySummary?: string | null;
  routingTarget?: string | null;
  routingDetail?: string | null;
  recommendedAction?: string | null;
  assigneeId?: string | null;
  assigneeDisplayName?: string | null;
  assignmentOperators?: string[] | null;
  team?: string | null;
  followUpDueDate?: string | null;
  /** When the queue first stored the case. Missing means unknown. */
  recordedAt?: string | null;
  priority?: ReconciliationCasePriority;
  slaPolicyId?: string | null;
  slaDueAt?: string | null;
  slaWarningAt?: string | null;
  slaBreachedAt?: string | null;
  slaState?: ReconciliationCaseSlaState;
  ageBand?: string | null;
  businessAgeHours?: number;
  rootCauseCode?: string | null;
  resolutionCode?: string | null;
  signedOffBy?: string | null;
  signedOffAt?: string | null;
  signOffNote?: string | null;
  reopenedBy?: string | null;
  reopenedAt?: string | null;
  reopenReason?: string | null;
  version?: number;
  comments?: ReconciliationCaseComment[] | null;
  evidenceLinks?: string[] | null;
  commentCount?: number;
  evidenceCount?: number;
  lastActivityAt?: string | null;
  sourceType?: string | null;
  sourceSystem?: string | null;
  sourceReference?: string | null;
  sourceImportId?: string | null;
  sourceBreakId?: string | null;
  sourceFingerprint?: string | null;
  lastCommentExcerpt?: string | null;
  relatedCaseCount?: number;
  slaBadgeLabel?: string | null;
  slaBadgeTone?: "info" | "warning" | "danger" | "neutral" | "success" | string | null;
  breakExplanation?: ReconciliationBreakExplanation | null;
  measures?: ReconciliationBreakMeasure[] | null;
  disposition?: ReconciliationBreakDisposition | null;
  dispositionReason?: string | null;
  supersedingBreakId?: string | null;
  dispositionApprovedBy?: string | null;
  dispositionApprovalReference?: string | null;
  dispositionEvidenceHash?: string | null;
  disposedAt?: string | null;
  blockedOutputs?: string[] | null;
  ledgerBookId?: string | null;
  accountingPeriodId?: string | null;
  asOfDate?: string | null;
  /** Case lifecycle the server checks before waive, sign-off and reopen. Older payloads omit it. */
  lifecycleState?: ReconciliationCaseLifecycleState | null;
}

/** One append-only entry from `GET .../break-queue/{breakId}/audit`, in sequence order. */
export interface ReconciliationBreakQueueAuditEvent {
  eventId: string;
  breakId: string;
  eventType: string;
  previousStatus?: ReconciliationBreakQueueStatus | null;
  newStatus?: ReconciliationBreakQueueStatus | null;
  previousLifecycleState?: ReconciliationCaseLifecycleState | null;
  newLifecycleState?: ReconciliationCaseLifecycleState | null;
  occurredAt: string;
  actor?: string | null;
  reason?: string | null;
  note?: string | null;
  commandId?: string | null;
  correlationId?: string | null;
  causationId?: string | null;
  source?: string | null;
  afterPayload?: string | null;
  sequence?: number;
}

export interface ReconciliationCaseComment {
  commentId: string;
  parentCommentId?: string | null;
  authorId: string;
  authorDisplayName: string;
  visibility: ReconciliationCaseCommentVisibility;
  body: string;
  evidenceLinks: string[];
  createdAt: string;
  editedAt?: string | null;
  deletedAt?: string | null;
  deletedBy?: string | null;
  mentions?: string[] | null;
  linkedEvidenceIds?: string[] | null;
  previousTextHash?: string | null;
  editReason?: string | null;
  deleteReason?: string | null;
  statusTransition?: ReconciliationCaseLifecycleState | null;
}

export interface ReconciliationCaseworkCommand {
  breakId: string;
  action: ReconciliationCaseworkAction;
  actor: string;
  commandId: string;
  correlationId: string;
  source: string;
  expectedVersion: number;
  reason?: string | null;
  assignee?: string | null;
  handoff?: { team: string | null; followUpDueDate: string | null; comment: string | null };
  priority?: ReconciliationCasePriority | null;
  status?: ReconciliationCaseLifecycleState | null;
  note?: string | null;
  rootCauseCode?: string | null;
  resolutionCode?: string | null;
  causationId?: string | null;
  commentId?: string | null;
  parentCommentId?: string | null;
  visibility?: ReconciliationCaseCommentVisibility;
  evidenceLinks?: string[] | null;
  privileged?: boolean;
  statusTransition?: ReconciliationCaseLifecycleState | null;
  mentions?: string[] | null;
  actionOrigin?: OperationsActionOrigin;
  approvalActor?: string | null;
  approvalReference?: string | null;
  supersedingBreakId?: string | null;
}

export interface ReconciliationCaseworkOperationResult {
  transitionStatus: string;
  item?: ReconciliationBreakQueueItem | null;
  outcome: VerifiedOperationOutcome;
  error?: string | null;
  errorCode?: string | null;
  validationIssues?: string[] | null;
}

export interface ReconciliationBulkCaseworkRequest {
  breakIds: string[];
  action: ReconciliationCaseworkAction;
  actor: string;
  commandId: string;
  correlationId: string;
  source: string;
  idempotencyKey: string;
  dryRun: boolean;
  allowPartialSuccess: boolean;
  expectedVersions?: Record<string, number>;
  reason?: string | null;
  assignee?: string | null;
  priority?: ReconciliationCasePriority | null;
  status?: ReconciliationCaseLifecycleState | null;
  note?: string | null;
  rootCauseCode?: string | null;
  resolutionCode?: string | null;
  maxCaseCount?: number;
  actionOrigin?: OperationsActionOrigin;
  evidenceLinks?: string[] | null;
  approvalActor?: string | null;
  approvalReference?: string | null;
  supersedingBreakId?: string | null;
  /** Bulk "assign to me": the server names the authenticated operator as the assignee. */
  assignToCurrentOperator?: boolean;
  previewBulkActionId?: string;
}

export interface ReconciliationBulkCaseworkResult {
  bulkActionId: string;
  idempotencyKey: string;
  dryRun: boolean;
  reviewProtocol?: number | null;
  requestedCount: number;
  succeededCount: number;
  failedCount: number;
  results: Array<{ breakId: string; succeeded: boolean; wouldSucceed: boolean; error?: string | null; item?: ReconciliationBreakQueueItem | null }>;
  inputHashSha256: string;
  outcome: VerifiedOperationOutcome;
}

export type OperationTerminalState = "Succeeded" | "CompletedWithWarnings" | "Failed" | "Blocked";
export type OperationPostconditionState = "Satisfied" | "NotSatisfied" | "NotEvaluated";

export interface VerifiedOperationOutcome {
  operationId: string;
  operationKind: string;
  state: OperationTerminalState;
  startedAtUtc: string;
  completedAtUtc: string;
  attemptNumber: number;
  correlationId: string;
  inputHashSha256: string;
  postconditions: Array<{
    code: string;
    description: string;
    state: OperationPostconditionState;
    required: boolean;
    evidenceIds: string[];
    artifactIds: string[];
  }>;
  evidence: Array<{
    evidenceId: string;
    kind: string;
    description: string;
    uri?: string | null;
    contentHashSha256?: string | null;
    capturedAtUtc?: string | null;
  }>;
  artifacts: Array<{
    artifactId: string;
    fileName: string;
    contentType: string;
    byteLength: number;
    contentHashSha256: string;
    uri?: string | null;
    previewUri?: string | null;
  }>;
  issues: Array<{
    code: string;
    message: string;
    severity: "Warning" | "Error";
    exceptionType?: string | null;
    evidenceId?: string | null;
    artifactId?: string | null;
    isBlocking: boolean;
  }>;
  recovery: Array<{
    actionId: string;
    label: string;
    guidance: string;
    retryable: boolean;
    requiresHumanAction: boolean;
    route?: string | null;
    evidenceIds: string[];
    artifactIds: string[];
  }>;
  schemaVersion: string;
  isSuccessful: boolean;
}

export interface ReviewReconciliationBreakRequest {
  breakId: string;
  expectedVersion?: number;
  /** Session operator identity when the shell supplies one; omitted otherwise so the server records its own session actor. */
  assignedTo?: string;
  /** Session operator identity when the shell supplies one; the server always rewrites this from the authenticated session. */
  reviewedBy?: string;
  reviewNote?: string;
}

export interface ResolveReconciliationBreakRequest {
  breakId: string;
  status: "Resolved" | "Dismissed";
  /** Session operator identity when the shell supplies one; the server always rewrites this from the authenticated session. */
  resolvedBy?: string;
  resolutionNote: string;
  operatorRationale: string;
  expectedVersion?: number;
  rootCauseCode?: string | null;
  resolutionCode?: string | null;
}

// --- Trading action result ---

export interface TradingActionResult {
  actionId: string;
  status: "Accepted" | "Completed" | "Partial" | "PendingApproval" | "Rejected" | "Failed" | "Unknown";
  message: string;
  occurredAt: string;
  auditId?: string | null;
  /** Orders a kill-switch sweep could not withdraw; present on cancel-all and breaker activation. */
  stillWorking?: KillSwitchSweepFailure[] | null;
  /** True when the sweep could not read the broker book, so an empty local book proves nothing. */
  brokerViewUnavailable?: boolean | null;
  brokerViewError?: string | null;
  brokerVerified?: boolean | null;
  localBookOnly?: boolean | null;
  requested?: number | null;
  cancelled?: number | null;
  /** Durable cancel-all evidence can be reopened under its account scope. */
  incidentId?: string | null;
  evidenceRetained?: boolean | null;
  evidenceError?: string | null;
}

// --- Multi-run comparison types ---

export interface RunComparisonRow {
  runId: string;
  strategyName: string;
  mode: string;
  engine: string;
  status: string;
  netPnl: number | null;
  totalReturn: number | null;
  finalEquity: number | null;
  maxDrawdown: number | null;
  sharpeRatio: number | null;
  fillCount: number;
  lastUpdatedAt: string;
  promotionState: string;
  hasLedger: boolean;
  hasAuditTrail: boolean;
  continuityStatus?: string;
  reconciliationBreakCount?: number;
  reconciliationHighestSeverity?: string;
  hasLedgerEntryCoverage?: boolean;
  ledgerCoverageStatus?: string;
  cashFlowHealth?: string;
  sourceMixHash?: string | null;
  financingCoverageStatus?: string | null;
  compatibilityWarnings?: string[] | null;
  artifactCompleteness?: StrategyRunArtifactCompleteness | null;
  netPnlValue?: WorkstationFinancialValueDto | null;
  totalReturnValue?: WorkstationFinancialValueDto | null;
  sharpeMethodology?: string | null;
}

export interface StrategyRunArtifactCompleteness {
  hasPortfolio: boolean;
  hasLedger: boolean;
  hasCashFlow: boolean;
  hasFills: boolean;
  hasAuditTrail: boolean;
}

// --- Run diff types ---

export interface PositionDiffObservation {
  totalPnl?: string | number;
  asOf?: string | null;
  quantityUnit?: string | null;
  ledgerCurrency?: string | null;
  quantity: string | number;
  averageCostBasis: string | number;
  realizedPnl: string | number;
  unrealizedPnl: string | number;
}

export interface PositionDiffEntry {
  symbol: string;
  baseQuantity: number;
  targetQuantity: number;
  basePnl: number;
  targetPnl: number;
  changeType: "Added" | "Removed" | "Modified";
  baseObservation?: PositionDiffObservation | null;
  targetObservation?: PositionDiffObservation | null;
  changedFields?: string[] | null;
}

export interface ParameterDiff {
  key: string;
  baseValue: string | null;
  targetValue: string | null;
}

export interface MetricsDiff {
  netPnlDelta: number | null;
  totalReturnDelta: number | null;
  fillCountDelta: number | null;
  baseNetPnl: number | null;
  targetNetPnl: number | null;
  baseTotalReturn: number | null;
  targetTotalReturn: number | null;
  finalEquityDelta?: number | null;
  maxDrawdownDelta?: number | null;
  sharpeRatioDelta?: number | null;
  baseFinalEquity?: number | null;
  targetFinalEquity?: number | null;
  baseMaxDrawdown?: number | null;
  targetMaxDrawdown?: number | null;
  baseSharpeRatio?: number | null;
  targetSharpeRatio?: number | null;
  netPnlDeltaValue?: WorkstationFinancialValueDto | null;
  totalReturnDeltaValue?: WorkstationFinancialValueDto | null;
  baseNetPnlValue?: WorkstationFinancialValueDto | null;
  targetNetPnlValue?: WorkstationFinancialValueDto | null;
  baseTotalReturnValue?: WorkstationFinancialValueDto | null;
  targetTotalReturnValue?: WorkstationFinancialValueDto | null;
}

export interface RunDiff {
  baseRunId: string;
  targetRunId: string;
  baseStrategyName: string;
  targetStrategyName: string;
  addedPositions: PositionDiffEntry[];
  removedPositions: PositionDiffEntry[];
  modifiedPositions: PositionDiffEntry[];
  unresolvedPositions?: Array<{
    symbol: string;
    reason: string;
    baseObservations: PositionDiffObservation[];
    targetObservations: PositionDiffObservation[];
  }> | null;
  parameterChanges: ParameterDiff[];
  metrics: MetricsDiff;
  compatibilityWarnings?: string[] | null;
  baseArtifactCompleteness?: StrategyRunArtifactCompleteness | null;
  targetArtifactCompleteness?: StrategyRunArtifactCompleteness | null;
  baseMode?: string | null;
  targetMode?: string | null;
  baseEngine?: string | null;
  targetEngine?: string | null;
  baseStrategyId?: string | null;
  targetStrategyId?: string | null;
  baseStrategyArtifactId?: string | null;
  targetStrategyArtifactId?: string | null;
  baseStrategyVersion?: string | null;
  targetStrategyVersion?: string | null;
  lineageRelation?: string;
  compatibilityLevel?: string;
  /**
   * Cost and fill settings that differ between the runs. Empty when both used the same
   * assumptions; null or absent when either run has none recorded.
   */
  assumptionChanges?: ExecutionAssumptionChange[] | null;
}

/** One execution-assumption setting that differs between two runs, as display text. */
export interface ExecutionAssumptionChange {
  key: string;
  label: string;
  baseValue: string;
  targetValue: string;
}

// --- Security reference ---

export interface WorkstationSecurityReference {
  securityId: string;
  displayName: string;
  assetClass: string;
  currency: string;
  status: "Active" | "Inactive" | "Pending";
  primaryIdentifier: string | null;
  subType: string | null;
}

// --- Portfolio types ---

export interface NetSymbolPosition {
  symbol: string;
  netQuantity: number;
  grossQuantity: number;
}

export interface PortfolioPositionSummary {
  markFreshness?: import("./mark-freshness").MarkFreshnessAssessmentDto | null;
  symbol: string;
  quantity: number;
  averageCostBasis: number;
  realizedPnl: number;
  unrealizedPnl: number;
  isShort: boolean;
  security: WorkstationSecurityReference | null;
  accountScopeId?: string | null;
  accountScopeDisplayName?: string | null;
  entityScopeId?: string | null;
  entityScopeDisplayName?: string | null;
  sleeveScopeId?: string | null;
  sleeveScopeDisplayName?: string | null;
  vehicleScopeId?: string | null;
  vehicleScopeDisplayName?: string | null;
}

export interface PortfolioSummary {
  portfolioId: string;
  runId: string;
  asOf: string;
  cash: number;
  longMarketValue: number;
  shortMarketValue: number;
  grossExposure: number;
  netExposure: number;
  totalEquity: number;
  realizedPnl: number;
  unrealizedPnl: number;
  commissions: number;
  /** Null when the run's financing coverage is unavailable (not a measured zero). */
  financing: number | null;
  positions: PortfolioPositionSummary[];
  securityResolvedCount: number;
  securityMissingCount: number;
  accountScopeId?: string | null;
  accountScopeDisplayName?: string | null;
  entityScopeId?: string | null;
  entityScopeDisplayName?: string | null;
  sleeveScopeId?: string | null;
  sleeveScopeDisplayName?: string | null;
  vehicleScopeId?: string | null;
  vehicleScopeDisplayName?: string | null;
  accountingBasis: AccountingBasisKind;
  accountingPolicyId: string;
  accountingPolicyVersion: string;
  ruleId?: string | null;
  ruleVersion?: string | null;
  sourceEventId?: string | null;
  sourceJournalEntryId?: string | null;
}

// --- Ledger types ---

export type AccountingBasisKind = "Primary" | "Gaap" | "Cash" | "Tax" | "Statutory";

export type AccountingConfigurationStatus = "Draft" | "Active" | "Archived";
export type AccountingConfigurationValidationSeverity = "Info" | "Warning" | "Critical";
export type AccountingProductionReadinessStatus = "Ready" | "ReviewRequired" | "Blocked" | "Unavailable";
export type AccountingProductionReadinessArea =
  | "LedgerBooks"
  | "RulesStudio"
  | "PostingRules"
  | "JournalLifecycle"
  | "DimensionalAccounting"
  | "ExternalGl"
  | "CloseReporting"
  | "TenantAdministration"
  | "MigrationRollout";
export type LedgerBookRolloutIssueSeverity = "Info" | "Warning" | "Critical";
export type AccountingTemplateLineSide = "Debit" | "Credit";
export type ManualJournalEntryStatus = "Draft" | "NeedsFix" | "Submitted" | "Approved" | "Rejected" | "Posted" | "Reversed" | "Rebooked" | "CloseLocked";
export type AccountingRuleConditionOperator = "Equals" | "NotEquals" | "Contains" | "AmountGreaterThanOrEqual" | "AmountLessThanOrEqual" | "AmountBetween" | "IsPresent";
export type AccountingRuleConditionGroupOperator = "All" | "Any";
export type AccountingRuleFormulaKind =
  | "FixedAmount"
  | "SourceAmount"
  | "PercentageOfSourceAmount"
  | "AllocationResidual"
  | "LotMutationComponent"
  | "EconomicComponent"
  | "EconomicComponentTotal";

/**
 * Supported economic component ids (`AccountingEconomicComponents` on the server). An
 * `EconomicComponent` formula id must be one of these; the event supplies the measured amount.
 */
export type AccountingEconomicComponentId =
  | "component.principal"
  | "component.interest"
  | "component.accruedInterest"
  | "component.commission"
  | "component.fee"
  | "component.withholdingTax";
export type AllocationRuleBasis = "FixedPercent" | "InvestorCommitment" | "CapitalAccountBalance" | "StrategyWeight" | "CustomFormula";
export type JournalEntryLifecycleAction = "Validate" | "Submit" | "Approve" | "Reject" | "Post" | "Reverse" | "Rebook" | "LockAfterClose" | "Relink";
export type PrivateCapitalFundEventLedgerReadiness =
  | "Blocked"
  | "EvidenceMissing"
  | "ApprovalPending"
  | "PostingReview"
  | "ReportReview"
  | "Ready"
  | "Published";
export type PaymentIntentCashDirection = "Neutral" | "Inflow" | "Outflow";
export type PaymentIntentWorkflowStatus =
  | "EvidenceMissing"
  | "ApprovalPending"
  | "BankEvidencePending"
  | "BankReturned"
  | "ReconciliationPending"
  | "ExecutionDeferred"
  | "Blocked";
export type PrivateCapitalPaymentIntentEvidenceStatus =
  | "MissingIntent"
  | "CashEvidenceMissing"
  | "IntentCaptured"
  | "SettlementMatched";
export type ManualJournalEntryType =
  | "General"
  | "AccruedBalance"
  | "AccruedExpense"
  | "PrepaidExpense"
  | "Expense"
  | "Amortization"
  | "Deferral"
  | "Reclassification"
  | "Reversal"
  | "CapitalCall"
  | "Distribution"
  | "Subscription"
  | "Redemption"
  | "LpTransfer"
  | "ManagementFee"
  | "ClosingEntry";

export interface LedgerBook {
  ledgerBookId: string;
  fundProfileId: string;
  fundStructureNodeId: string;
  fundStructureNodeKind: string;
  displayName: string;
  baseCurrency: string;
  createdAt: string;
  updatedAt: string;
  description?: string | null;
  accountingBasis: AccountingBasisKind;
  accountingPolicyId: string;
  accountingPolicyVersion: string;
}

export interface CreateLedgerBookRequest {
  fundProfileId: string;
  fundStructureNodeId: string;
  fundStructureNodeKind: string;
  displayName: string;
  baseCurrency: string;
  description?: string | null;
  accountingBasis?: AccountingBasisKind;
  accountingPolicyId?: string;
  accountingPolicyVersion?: string;
}

export interface LedgerBookSetupCandidate {
  fundProfileId: string;
  fundStructureNodeId: string;
  fundStructureNodeKind: string;
  displayName: string;
  baseCurrency: string;
  accountingBasis: AccountingBasisKind;
  accountingPolicyId: string;
  accountingPolicyVersion: string;
  suggestedAction: string;
  description?: string | null;
  sourceLedgerBookId?: string | null;
  requestedLedgerBookId?: string | null;
}

export interface LedgerBookRequiredScope {
  fundStructureNodeId: string;
  fundStructureNodeKind: string;
  accountingBasis: AccountingBasisKind;
  displayName?: string | null;
}

export interface LedgerBookRolloutBookStatus {
  ledgerBookId: string;
  fundProfileId: string;
  fundStructureNodeId: string;
  fundStructureNodeKind: string;
  accountingBasis: AccountingBasisKind;
  accountingPolicyId: string;
  accountingPolicyVersion: string;
  periodCount: number;
  openPeriodCount: number;
  softClosedPeriodCount: number;
  hardClosedPeriodCount: number;
  firstPeriodStart?: string | null;
  lastPeriodEnd?: string | null;
}

export interface LedgerBookRolloutIssue {
  code: string;
  severity: LedgerBookRolloutIssueSeverity;
  message: string;
  scope?: string | null;
  ledgerBookId?: string | null;
  fundStructureNodeId?: string | null;
  accountingBasis?: AccountingBasisKind | null;
}

export interface LedgerBookRolloutAssessment {
  generatedAtUtc: string;
  fundProfileId?: string | null;
  fundStructureNodeId?: string | null;
  fundStructureNodeKind?: string | null;
  accountingBasis?: AccountingBasisKind | null;
  books: LedgerBookRolloutBookStatus[];
  issues: LedgerBookRolloutIssue[];
  isReady: boolean;
  criticalIssueCount: number;
  warningIssueCount: number;
  bookCount: number;
  openPeriodCount: number;
}

export interface AccountingProductionReadinessRequest {
  fundProfileId?: string | null;
  ledgerBookId?: string | null;
  accountingBasis?: AccountingBasisKind | null;
  providerId?: string | null;
  tenantId?: string | null;
  companyId?: string | null;
  requiredLedgerBookScopes?: LedgerBookRequiredScope[] | null;
  tenantScopeConfigured?: boolean;
  adminRoleProfileConfigured?: boolean;
  scopedAccessPoliciesConfigured?: boolean;
  reportingGroupsConfigured?: boolean;
  accountingAdminSurfaceConfigured?: boolean;
  browserAccountingAdminSurfaceConfigured?: boolean;
  wpfAccountingAdminSurfaceConfigured?: boolean;
  chartAdministrationStudioConfigured?: boolean;
  ruleTestPromotionStudioConfigured?: boolean;
  closeSetupStudioConfigured?: boolean;
  providerMappingStudioConfigured?: boolean;
  tenantCompanyReportGroupSetupStudioConfigured?: boolean;
  auditReviewToolingConfigured?: boolean;
  bulkImportExportSafeguardsConfigured?: boolean;
  performanceValidationConfigured?: boolean;
  disasterRecoveryRunbookConfigured?: boolean;
  ledgerBookAdministrationStudioConfigured?: boolean;
  postingRuleAuthoringStudioConfigured?: boolean;
  approvalQueueStudioConfigured?: boolean;
  dimensionMappingStudioConfigured?: boolean;
  implementationSandboxConfigured?: boolean;
  tenantAdministrationEvidenceLinks?: string[] | null;
  postingRulesLedgerBookNativeCertified?: boolean;
  journalLifecycleLedgerBookNativeCertified?: boolean;
  closeReportingLedgerBookNativeCertified?: boolean;
  closePlanConfigurationLedgerBookNativeCertified?: boolean;
  externalGlLedgerBookNativeCertified?: boolean;
  reconciliationLedgerBookNativeCertified?: boolean;
  directLendingLedgerBookNativeCertified?: boolean;
  strategyLedgerReadLedgerBookNativeCertified?: boolean;
  ledgerBookWorkflowEvidenceLinks?: string[] | null;
  periodReportDimensionQueriesCertified?: boolean;
  crossPeriodReportDimensionQueriesCertified?: boolean;
  journalQueryDimensionFiltersCertified?: boolean;
  externalExportDimensionMappingCertified?: boolean;
  ledgerLineDimensionsPersistedCertified?: boolean;
  trialBalanceDimensionFiltersCertified?: boolean;
  reportPackageDimensionProvenanceCertified?: boolean;
  dimensionalReportingEvidenceLinks?: string[] | null;
  ledgerBookMigrationCertified?: boolean;
  historicalJournalBackfillCertified?: boolean;
  dimensionalBackfillCertified?: boolean;
  accountingConfigurationPromotionCertified?: boolean;
  closeReportingEvidenceMigrationCertified?: boolean;
  migrationEvidenceLinks?: string[] | null;
  migrationRunArtifacts?: AccountingMigrationRunArtifact[] | null;
}

export type AccountingMigrationRunKind =
  | "LedgerBookScope"
  | "HistoricalJournalBackfill"
  | "DimensionalBackfill"
  | "AccountingConfigurationPromotion"
  | "CloseReportingEvidence";

export type AccountingMigrationRunStatus = "Planned" | "Running" | "Completed" | "Failed" | "Certified";

export interface AccountingMigrationRunArtifact {
  runId: string;
  kind: AccountingMigrationRunKind;
  status: AccountingMigrationRunStatus;
  startedAtUtc: string;
  completedAtUtc?: string | null;
  actor?: string | null;
  migratedRecordCount: number;
  issueCount: number;
  evidenceReferences: string[];
  fundProfileId?: string | null;
  ledgerBookId?: string | null;
  summary?: string | null;
  dimensions?: LedgerDimensionSet | null;
}

export interface AccountingMigrationRolloutPlanItem {
  kind: AccountingMigrationRunKind;
  code: string;
  label: string;
  certified: boolean;
  status: AccountingProductionReadinessStatus;
  scopeLabel: string;
  requiredAction: string;
  latestRunId?: string | null;
  latestRunStatus?: AccountingMigrationRunStatus | null;
  migratedRecordCount: number;
  issueCount: number;
  evidenceReferences: string[];
  blockingIssueCodes: string[];
}

export interface AccountingMigrationRunArtifactList {
  fundProfileId?: string | null;
  ledgerBookId?: string | null;
  artifacts: AccountingMigrationRunArtifact[];
}

export interface AccountingMigrationRunWorkerPlan {
  planId: string;
  kind: AccountingMigrationRunKind;
  fundProfileId: string;
  ledgerBookId: string;
  sourceRecordCount: number;
  migratedRecordCount: number;
  dimensions?: LedgerDimensionSet | null;
  evidenceReferences: string[];
  tenantId?: string | null;
  companyId?: string | null;
  summary?: string | null;
}

export interface AccountingMigrationRunWorkerPlanList {
  fundProfileId?: string | null;
  ledgerBookId?: string | null;
  kind?: AccountingMigrationRunKind | null;
  plans: AccountingMigrationRunWorkerPlan[];
  tenantId?: string | null;
  companyId?: string | null;
}

export interface AccountingProductionReadinessIssue {
  code: string;
  area: AccountingProductionReadinessArea;
  severity: AccountingConfigurationValidationSeverity;
  message: string;
  suggestedAction: string;
  evidenceReferences: string[];
}

export interface AccountingProductionReadinessComponent {
  area: AccountingProductionReadinessArea;
  label: string;
  status: AccountingProductionReadinessStatus;
  score: number;
  summary: string;
  issues: AccountingProductionReadinessIssue[];
  evidenceReferences: string[];
  route?: string | null;
}

export interface AccountingProductionGap {
  code: string;
  label: string;
  status: AccountingProductionReadinessStatus;
  highestSeverity: AccountingConfigurationValidationSeverity;
  summary: string;
  requiredAction: string;
  areas: AccountingProductionReadinessArea[];
  blockingIssueCodes: string[];
  routes: string[];
  issues?: AccountingProductionReadinessIssue[];
}

export interface AccountingTenantAdministrationReadiness {
  tenantId?: string | null;
  companyId?: string | null;
  tenantScopeConfigured: boolean;
  adminRoleProfileConfigured: boolean;
  scopedAccessPoliciesConfigured: boolean;
  reportingGroupsConfigured: boolean;
  accountingAdminSurfaceConfigured: boolean;
  browserAccountingAdminSurfaceConfigured: boolean;
  wpfAccountingAdminSurfaceConfigured: boolean;
  chartAdministrationStudioConfigured?: boolean;
  ruleTestPromotionStudioConfigured?: boolean;
  closeSetupStudioConfigured?: boolean;
  providerMappingStudioConfigured?: boolean;
  tenantCompanyReportGroupSetupStudioConfigured?: boolean;
  auditReviewToolingConfigured?: boolean;
  bulkImportExportSafeguardsConfigured?: boolean;
  performanceValidationConfigured?: boolean;
  disasterRecoveryRunbookConfigured?: boolean;
  ledgerBookAdministrationStudioConfigured?: boolean;
  postingRuleAuthoringStudioConfigured?: boolean;
  approvalQueueStudioConfigured?: boolean;
  dimensionMappingStudioConfigured?: boolean;
  implementationSandboxConfigured?: boolean;
  evidenceReferences: string[];
  completedControlCount: number;
  requiredControlCount: number;
  hasTenantScope: boolean;
  hasCompanyScope: boolean;
  hasRetainedEvidence: boolean;
}

export interface AccountingLedgerBookWorkflowReadiness {
  ledgerBookId?: string | null;
  postingRulesLedgerBookNativeCertified: boolean;
  journalLifecycleLedgerBookNativeCertified: boolean;
  closeReportingLedgerBookNativeCertified: boolean;
  closePlanConfigurationLedgerBookNativeCertified?: boolean;
  externalGlLedgerBookNativeCertified: boolean;
  reconciliationLedgerBookNativeCertified?: boolean;
  directLendingLedgerBookNativeCertified?: boolean;
  strategyLedgerReadLedgerBookNativeCertified?: boolean;
  evidenceReferences: string[];
  completedControlCount: number;
  requiredControlCount: number;
  hasLedgerBookScope: boolean;
  hasRetainedEvidence: boolean;
  hasLedgerBookScopedEvidence: boolean;
}

export interface AccountingDimensionalReportingReadiness {
  ledgerBookId?: string | null;
  periodReportDimensionQueriesCertified: boolean;
  crossPeriodReportDimensionQueriesCertified: boolean;
  journalQueryDimensionFiltersCertified: boolean;
  externalExportDimensionMappingCertified: boolean;
  ledgerLineDimensionsPersistedCertified?: boolean;
  trialBalanceDimensionFiltersCertified?: boolean;
  reportPackageDimensionProvenanceCertified?: boolean;
  evidenceReferences: string[];
  completedControlCount: number;
  requiredControlCount: number;
  hasLedgerBookScope: boolean;
  hasRetainedEvidence: boolean;
  hasLedgerBookScopedEvidence: boolean;
}

export interface AccountingTenantAdministrationProfile {
  tenantId: string;
  companyId: string;
  tenantScopeConfigured: boolean;
  adminRoleProfileConfigured: boolean;
  scopedAccessPoliciesConfigured: boolean;
  reportingGroupsConfigured: boolean;
  accountingAdminSurfaceConfigured: boolean;
  browserAccountingAdminSurfaceConfigured: boolean;
  wpfAccountingAdminSurfaceConfigured: boolean;
  chartAdministrationStudioConfigured?: boolean;
  ruleTestPromotionStudioConfigured?: boolean;
  closeSetupStudioConfigured?: boolean;
  providerMappingStudioConfigured?: boolean;
  tenantCompanyReportGroupSetupStudioConfigured?: boolean;
  auditReviewToolingConfigured?: boolean;
  bulkImportExportSafeguardsConfigured?: boolean;
  performanceValidationConfigured?: boolean;
  disasterRecoveryRunbookConfigured?: boolean;
  ledgerBookAdministrationStudioConfigured?: boolean;
  postingRuleAuthoringStudioConfigured?: boolean;
  approvalQueueStudioConfigured?: boolean;
  dimensionMappingStudioConfigured?: boolean;
  implementationSandboxConfigured?: boolean;
  approvalQueueConfigurations?: AccountingApprovalQueueConfiguration[] | null;
  dimensionMappingConfigurations?: AccountingDimensionMappingConfiguration[] | null;
  updatedAtUtc: string;
  updatedBy: string;
  evidenceReferences: string[];
  correlationId?: string | null;
}

export interface AccountingApprovalQueueConfiguration {
  queueId: string;
  displayName: string;
  workflowKind: string;
  requiredApprovalRole: string;
  requiredApprovalCount: number;
  segregationPolicy: string;
  evidenceRequirement: string;
}

export interface AccountingDimensionMappingConfiguration {
  mappingId: string;
  displayName: string;
  providerId: string;
  meridianDimensions: LedgerDimensionSet;
  providerDimensions: LedgerDimensionSet;
  evidenceRequirement: string;
}

export interface AccountingTenantAdministrationProfileUpsertRequest {
  profile: AccountingTenantAdministrationProfile;
  actor: string;
  correlationId?: string | null;
  evidenceLinks?: string[] | null;
}

export interface RetainedEvidenceIdentity {
  evidenceId: string;
  evidenceUri: string;
  contentHashSha256: string;
  sourceSystem: string;
  sourceReference: string;
  reviewStatus: string;
  reviewedBy: string;
  reviewedAtUtc: string;
  effectiveDate: string;
  evidenceVersion: number;
  retainedAtUtc: string;
  retainedBy: string;
  subjectType: string;
  subjectId: string;
}

export interface AccountingProductionCertificationProfile {
  fundProfileId: string;
  ledgerBookId?: string | null;
  tenantId?: string | null;
  companyId?: string | null;
  postingRulesLedgerBookNativeCertified: boolean;
  journalLifecycleLedgerBookNativeCertified: boolean;
  closeReportingLedgerBookNativeCertified: boolean;
  closePlanConfigurationLedgerBookNativeCertified?: boolean;
  externalGlLedgerBookNativeCertified: boolean;
  reconciliationLedgerBookNativeCertified?: boolean;
  directLendingLedgerBookNativeCertified?: boolean;
  strategyLedgerReadLedgerBookNativeCertified?: boolean;
  periodReportDimensionQueriesCertified: boolean;
  crossPeriodReportDimensionQueriesCertified: boolean;
  journalQueryDimensionFiltersCertified: boolean;
  externalExportDimensionMappingCertified: boolean;
  ledgerLineDimensionsPersistedCertified?: boolean;
  trialBalanceDimensionFiltersCertified?: boolean;
  reportPackageDimensionProvenanceCertified?: boolean;
  updatedAtUtc: string;
  updatedBy: string;
  evidenceReferences: string[];
  correlationId?: string | null;
  workflowCertificationArtifacts?: AccountingWorkflowCertificationArtifact[];
  dimensionalCertificationArtifacts?: AccountingDimensionalCertificationArtifact[];
  tenantAdminCertificationArtifacts?: AccountingTenantAdminCertificationArtifact[];
  retainedEvidence?: RetainedEvidenceIdentity[];
}

export interface AccountingProductionCertificationProfileUpsertRequest {
  profile: AccountingProductionCertificationProfile;
  actor: string;
  correlationId?: string | null;
  evidenceLinks?: string[] | null;
}

export type AccountingCertificationArtifactStatus =
  | "Draft"
  | "Certified"
  | "Rejected"
  | "Superseded";

export type AccountingCertificationArtifactLaneStatus =
  | "NotTested"
  | "Passed"
  | "Warning"
  | "Failed";

export type AccountingWorkflowCertificationLaneKind =
  | "PostingRules"
  | "JournalLifecycle"
  | "CloseReporting"
  | "ClosePlanConfiguration"
  | "ExternalGl"
  | "Reconciliation"
  | "DirectLendingProjection"
  | "StrategyLedgerReads";

export type AccountingDimensionalCertificationLaneKind =
  | "LedgerLinePersistence"
  | "TrialBalanceFilters"
  | "PeriodReports"
  | "CrossPeriodReports"
  | "JournalFilters"
  | "ReportPackageProvenance"
  | "ExternalExportMappings";

export type AccountingTenantAdminCertificationLaneKind =
  | "TenantScope"
  | "AdminRoleProfile"
  | "ScopedAccessPolicies"
  | "ReportingGroups"
  | "AccountingAdminSurface"
  | "BrowserAccountingAdminSurface"
  | "WpfAccountingAdminSurface"
  | "ChartAdministrationStudio"
  | "RuleTestPromotionStudio"
  | "CloseSetupStudio"
  | "ProviderMappingStudio"
  | "TenantCompanyReportGroupSetupStudio"
  | "AuditReviewTooling"
  | "BulkImportExportSafeguards"
  | "PerformanceValidation"
  | "DisasterRecoveryRunbook"
  | "LedgerBookAdministrationStudio"
  | "PostingRuleAuthoringStudio"
  | "ApprovalQueueStudio"
  | "DimensionMappingStudio"
  | "ImplementationSandbox";

export interface AccountingCertificationArtifactIssue {
  code: string;
  severity: AccountingConfigurationValidationSeverity;
  message: string;
  suggestedAction: string;
  evidenceReferences?: string[] | null;
}

export interface AccountingWorkflowCertificationLane {
  kind: AccountingWorkflowCertificationLaneKind;
  status: AccountingCertificationArtifactLaneStatus;
  evidenceReferences?: string[] | null;
  issues?: AccountingCertificationArtifactIssue[] | null;
}

export interface AccountingDimensionalCertificationLane {
  kind: AccountingDimensionalCertificationLaneKind;
  status: AccountingCertificationArtifactLaneStatus;
  evidenceReferences?: string[] | null;
  issues?: AccountingCertificationArtifactIssue[] | null;
}

export interface AccountingTenantAdminCertificationLane {
  kind: AccountingTenantAdminCertificationLaneKind;
  status: AccountingCertificationArtifactLaneStatus;
  evidenceReferences?: string[] | null;
  issues?: AccountingCertificationArtifactIssue[] | null;
}

export interface AccountingWorkflowCertificationArtifact {
  certificationId: string;
  status: AccountingCertificationArtifactStatus;
  tenantId?: string | null;
  companyId?: string | null;
  fundProfileId: string;
  ledgerBookId: string;
  certifiedBy: string;
  certifiedAtUtc: string;
  sourceService: string;
  lanes?: AccountingWorkflowCertificationLane[] | null;
  evidenceReferences?: string[] | null;
  issues?: AccountingCertificationArtifactIssue[] | null;
  correlationId?: string | null;
}

export interface AccountingDimensionalCertificationArtifact {
  certificationId: string;
  status: AccountingCertificationArtifactStatus;
  tenantId?: string | null;
  companyId?: string | null;
  fundProfileId: string;
  ledgerBookId: string;
  dimensionScopeEvidenceKey: string;
  certifiedBy: string;
  certifiedAtUtc: string;
  sourceService: string;
  lanes?: AccountingDimensionalCertificationLane[] | null;
  evidenceReferences?: string[] | null;
  issues?: AccountingCertificationArtifactIssue[] | null;
  correlationId?: string | null;
}

export interface AccountingTenantAdminCertificationArtifact {
  certificationId: string;
  status: AccountingCertificationArtifactStatus;
  tenantId: string;
  companyId: string;
  fundProfileId: string;
  ledgerBookId?: string | null;
  certifiedBy: string;
  certifiedAtUtc: string;
  sourceService: string;
  lanes?: AccountingTenantAdminCertificationLane[] | null;
  evidenceReferences?: string[] | null;
  issues?: AccountingCertificationArtifactIssue[] | null;
  correlationId?: string | null;
}

export interface AccountingProductionReadiness {
  generatedAtUtc: string;
  fundProfileId: string;
  ledgerBookId?: string | null;
  status: AccountingProductionReadinessStatus;
  score: number;
  components: AccountingProductionReadinessComponent[];
  issues: AccountingProductionReadinessIssue[];
  ledgerBookRollout?: LedgerBookRolloutAssessment | null;
  rulesStudioSummary?: AccountingRulesStudioSummary | null;
  ledgerBookWorkflows?: AccountingLedgerBookWorkflowReadiness | null;
  dimensionalReporting?: AccountingDimensionalReportingReadiness | null;
  externalGlProviderCount: number;
  certifiedExternalGlMappingProfileCount: number;
  externalGlLivePostingEnabled: boolean;
  migrationRunArtifacts?: AccountingMigrationRunArtifact[];
  migrationRolloutPlan?: AccountingMigrationRolloutPlanItem[];
  tenantAdministration?: AccountingTenantAdministrationReadiness | null;
  productionGaps?: AccountingProductionGap[];
  workflowCertificationArtifacts?: AccountingWorkflowCertificationArtifact[];
  dimensionalCertificationArtifacts?: AccountingDimensionalCertificationArtifact[];
  tenantAdminCertificationArtifacts?: AccountingTenantAdminCertificationArtifact[];
  criticalIssueCount: number;
  warningIssueCount: number;
}

export interface ChartOfAccountsNode {
  nodeId: string;
  path: string;
  accountName: string;
  accountType: string;
  accountCode?: string | null;
  parentPath?: string | null;
  symbol?: string | null;
  financialAccountId?: string | null;
  isArchived: boolean;
  intercompanyRole?: "Receivable" | "Payable" | "Revenue" | "Expense" | "TranslationReserve" | null;
}

export interface JournalEntryTemplateLine {
  lineId: string;
  accountPath: string;
  side: AccountingTemplateLineSide;
  amount: number;
  currency: string;
  description?: string | null;
}

export interface JournalEntryTemplate {
  templateId: string;
  displayName: string;
  description: string;
  lines: JournalEntryTemplateLine[];
  isArchived: boolean;
  version: string;
}

export interface AccountingRuleCondition {
  conditionId: string;
  field: string;
  operator: AccountingRuleConditionOperator;
  value?: string | null;
  secondValue?: string | null;
  isRequired: boolean;
  description?: string | null;
}

export interface AccountingRuleConditionGroup {
  groupId: string;
  operator: AccountingRuleConditionGroupOperator;
  conditions: AccountingRuleCondition[];
  isRequired: boolean;
  description?: string | null;
}

export interface AccountingRuleFormula {
  formulaId: string;
  kind: AccountingRuleFormulaKind;
  value: number;
  currency: string;
  description?: string | null;
}

export interface AllocationRule {
  allocationRuleId: string;
  basis: AllocationRuleBasis;
  weight: number;
  targetDimensions?: LedgerDimensionSet | null;
  formulaId?: string | null;
  description?: string | null;
}

export interface GeneratedPostingLine {
  lineId: string;
  accountPath: string;
  side: AccountingTemplateLineSide;
  amountFormulaId: string;
  amount: number;
  currency: string;
  dimensions?: LedgerDimensionSet | null;
  description?: string | null;
  /** Set by the dry run when the line posts a measured economic component. */
  economicComponentId?: AccountingEconomicComponentId | null;
}

export interface RulePromotionApproval {
  approvalId: string;
  requestedBy: string;
  requestedAtUtc: string;
  approvalState: ManualJournalEntryStatus;
  approvedBy?: string | null;
  approvedAtUtc?: string | null;
  notes?: string | null;
  evidenceLinks: string[];
}

export interface AccountingRuleVersion {
  version: string;
  createdAtUtc: string;
  createdBy: string;
  changeSummary: string;
  promotionApproval?: RulePromotionApproval | null;
  evidenceLinks: string[];
  /** Server-recorded operators who saved this version besides its author; none may approve it. */
  contributors?: string[];
}

export interface RulePromotionApproverSeparation {
  canApprove: boolean;
  reason: string | null;
  /** The identity the server resolved for this session. */
  approver: string;
}

export interface PostingRule {
  ruleId: string;
  displayName: string;
  sourceEventType: string;
  templateId: string;
  ruleVersion: string;
  isArchived: boolean;
  description?: string | null;
  effectiveFrom?: string | null;
  effectiveTo?: string | null;
  priority?: number;
  scope?: LedgerDimensionSet | null;
  conditions?: AccountingRuleCondition[] | null;
  conditionGroups?: AccountingRuleConditionGroup[] | null;
  formulas?: AccountingRuleFormula[] | null;
  allocations?: AllocationRule[] | null;
  generatedPostings?: GeneratedPostingLine[] | null;
  versions?: AccountingRuleVersion[] | null;
  promotionApproval?: RulePromotionApproval | null;
  requiresPromotionApproval?: boolean;
}

export interface AccountingConfigurationValidationIssue {
  code: string;
  severity: AccountingConfigurationValidationSeverity;
  message: string;
  targetId?: string | null;
  suggestedAction?: string | null;
}

export interface AccountingActionAuditEvent {
  auditEventId: string;
  recordedAtUtc: string;
  actor: string;
  action: string;
  fundProfileId?: string | null;
  ledgerBookId?: string | null;
  correlationId?: string | null;
  beforeHash: string;
  afterHash: string;
  validationIssues: AccountingConfigurationValidationIssue[];
  evidenceLinks: string[];
  companyId?: string | null;
  reportGroupPrincipalIds?: string[] | null;
}

export interface AccountingRulesStudioSummary {
  totalRules: number;
  activeRules: number;
  archivedRules: number;
  effectiveDatedRules: number;
  generatedPostingRules: number;
  templateMappingRules: number;
  rulesWithConditions: number;
  rulesWithFormulas: number;
  rulesWithAllocations: number;
  rulesRequiringPromotionApproval: number;
  approvedPromotionRules: number;
  pendingPromotionApprovalRules: number;
  savedTestCaseCount: number;
  rulesWithSavedRegressionTests: number;
  rulesMissingCurrentVersionRegressionTests: number;
  criticalIssueCount: number;
  warningIssueCount: number;
}

export interface AccountingRulesStudioRuleRow {
  ruleId: string;
  displayName: string;
  sourceEventType: string;
  ruleVersion: string;
  priority: number;
  effectiveFrom?: string | null;
  effectiveTo?: string | null;
  templateId: string;
  isArchived: boolean;
  usesGeneratedPostings: boolean;
  conditionCount: number;
  conditionGroupCount: number;
  formulaCount: number;
  allocationCount: number;
  generatedPostingLineCount: number;
  versionCount: number;
  savedTestCaseCount: number;
  savedTestEvidenceLinkCount: number;
  requiresPromotionApproval: boolean;
  isPromotionApproved: boolean;
  promotionApprovalState?: ManualJournalEntryStatus | null;
  promotionApprovalId?: string | null;
  criticalIssueCount: number;
  warningIssueCount: number;
  canDryRun: boolean;
  canRequestPromotion: boolean;
  canActivate: boolean;
  /** Author of the current rule version: the requester of the promotion. */
  promotionRequestedBy?: string | null;
  /** Approver-separation result for the current session, computed by the server on the workspace read. */
  promotionApproverSeparation?: RulePromotionApproverSeparation | null;
}

export interface AccountingRulesStudioPromotionQueueItem {
  ruleId: string;
  displayName: string;
  ruleVersion: string;
  requestedBy: string;
  requestedAtUtc?: string | null;
  approvalState?: ManualJournalEntryStatus | null;
  approvalId?: string | null;
  regressionTestCaseCount: number;
  missingRegressionEvidenceCount: number;
  criticalIssueCount: number;
  suggestedAction: string;
}

export interface AccountingRulesStudio {
  summary: AccountingRulesStudioSummary;
  rules: AccountingRulesStudioRuleRow[];
  promotionQueue: AccountingRulesStudioPromotionQueueItem[];
}

export interface AccountingConfigurationWorkspace {
  tenantId?: string | null;
  companyId?: string | null;
  fundProfileId: string;
  ledgerBookId?: string | null;
  status: AccountingConfigurationStatus;
  configurationVersion: string;
  updatedAtUtc: string;
  ledgerBooks: LedgerBook[];
  chartOfAccounts: ChartOfAccountsNode[];
  journalTemplates: JournalEntryTemplate[];
  postingRules: PostingRule[];
  validationIssues: AccountingConfigurationValidationIssue[];
  auditTrail: AccountingActionAuditEvent[];
  ruleTestCases?: AccountingRuleTestCase[] | null;
  rulesStudio?: AccountingRulesStudio | null;
  ledgerBookSetupCandidate?: LedgerBookSetupCandidate | null;
}

export interface AccountingJournalPreviewLine {
  accountPath: string;
  accountName: string;
  side: AccountingTemplateLineSide;
  amount: number;
  currency: string;
  description?: string | null;
}

export interface AccountingJournalTemplatePreview {
  templateId: string;
  displayName: string;
  isBalanced: boolean;
  totalDebits: number;
  totalCredits: number;
  lines: AccountingJournalPreviewLine[];
  validationIssues: AccountingConfigurationValidationIssue[];
}

export interface RuleDryRunRequest {
  fundProfileId: string;
  sourceEventType: string;
  eventAmount: number;
  currency: string;
  effectiveDate: string;
  actor: string;
  ledgerBookId?: string | null;
  dimensions?: LedgerDimensionSet | null;
  counterpartyId?: string | null;
  instrumentSymbol?: string | null;
  correlationId?: string | null;
  /** Measured parts of the event keyed by component id. A missing component is reported, never zero. */
  economicComponents?: Partial<Record<AccountingEconomicComponentId, number>> | null;
}

export interface AccountingRuleDryRunMatch {
  ruleId: string;
  displayName: string;
  ruleVersion: string;
  priority: number;
  isMatched: boolean;
  explanations: string[];
  validationIssues: AccountingConfigurationValidationIssue[];
}

export interface RuleDryRunResult {
  fundProfileId: string;
  ledgerBookId?: string | null;
  sourceEventType: string;
  effectiveDate: string;
  eventAmount: number;
  currency: string;
  isPostingBalanced: boolean;
  selectedRuleId?: string | null;
  ruleMatches: AccountingRuleDryRunMatch[];
  generatedLines: AccountingJournalPreviewLine[];
  generatedPostingLines?: GeneratedPostingLine[] | null;
  validationIssues: AccountingConfigurationValidationIssue[];
}

export type LedgerPostingKind = "Originating" | "Adjustment" | "ClosingEntry";
export type AccountingTreatmentKind =
  | "General"
  | "Accrual"
  | "Expense"
  | "PrepaidExpense"
  | "Amortization"
  | "Deferral"
  | "Reclassification"
  | "Reversal"
  | "FxTranslation"
  | "TaxLotRelief"
  | "DirectLendingAccrual"
  | "EquityMethodInvestment"
  | "Intercompany"
  | "ConsolidationElimination";
export type AccountingPostingIntent = "Originating" | "Adjustment" | "Reversal" | "Rebook" | "Restatement" | "AutomatedDraft";
export type AccountingPostingApprovalState = "NotRequired" | "Pending" | "Approved" | "Rejected";
export type AccountingPostingEvidenceKind =
  | "Source"
  | "Approval"
  | "Reconciliation"
  | "Settlement"
  | "PeriodLock"
  | "OperatorRationale"
  | "Correction"
  | "ReportOutput"
  | "AuditSupport";

export interface AccountingPostingEvidenceReference {
  evidenceId: string;
  uri: string;
  kind: AccountingPostingEvidenceKind;
  sourceSystem: string;
  retainedAtUtc: string;
  retainedBy: string;
  subjectId?: string | null;
  contentHash?: string | null;
  description?: string | null;
}

export interface AccountingPostingCommand {
  commandId: string;
  aggregateId: string;
  periodId: string;
  effectiveDate: string;
  postingDate: string;
  idempotencyKey: string;
  intent: AccountingPostingIntent;
  sourceEventId?: string | null;
  correlationId?: string | null;
  causationId?: string | null;
  sourceJournalEntryId?: string | null;
  expectedVersion?: number | null;
  sourceEventType?: string | null;
  treasuryContext?: TreasuryLedgerContext | null;
  approvalState: AccountingPostingApprovalState;
  approvalId?: string | null;
  operatorRationale?: string | null;
  evidence: AccountingPostingEvidenceReference[];
  actionOrigin: OperationsActionOrigin;
  ledgerBookId?: string | null;
  bookContext?: AccountingBookContext | null;
  bookPositionId?: string | null;
  economicEvent?: EconomicEventReference | null;
  projectionLineage?: ProjectionLineage | null;
  rulePackReference?: AccountingRulePackReference | null;
}

export interface PostingRuleJournalCandidateRequest {
  fundProfileId: string;
  sourceEventType: string;
  eventAmount: number;
  currency: string;
  effectiveDate: string;
  actor: string;
  aggregateId: string;
  periodId: string;
  accountingTimestamp: string;
  description: string;
  accountingBasis?: AccountingBasisKind;
  ledgerBookId?: string | null;
  dimensions?: LedgerDimensionSet | null;
  counterpartyId?: string | null;
  instrumentSymbol?: string | null;
  correlationId?: string | null;
  sourceEventId?: string | null;
  sourceJournalEntryId?: string | null;
  policyId?: string | null;
  treatmentKind?: AccountingTreatmentKind | null;
  postingKind?: LedgerPostingKind;
  treasuryContext?: TreasuryLedgerContext | null;
  evidenceLinks?: string[] | null;
  tenantId?: string | null;
  companyId?: string | null;
  /** Measured parts of the event keyed by component id; passed to the rule dry run unchanged. */
  economicComponents?: Partial<Record<AccountingEconomicComponentId, number>> | null;
  bookContext?: AccountingBookContext | null;
  bookPositionId?: string | null;
  economicEvent?: EconomicEventReference | null;
  projectionLineage?: ProjectionLineage | null;
  rulePackReference?: AccountingRulePackReference | null;
}

export interface PostingRuleJournalCandidateIssue {
  code: string;
  severity: AccountingConfigurationValidationSeverity;
  message: string;
  blocksCandidate: boolean;
  targetId?: string | null;
  suggestedAction?: string | null;
}

export interface PostingLineAccountBinding {
  lineId: string;
  accountPath: string;
  chartAccountNodeId: string;
  accountName: string;
  accountType: string;
  symbol?: string | null;
  financialAccountId?: string | null;
  securityId?: string | null;
  configuredSymbol?: string | null;
  configuredFinancialAccountId?: string | null;
  debit: string | number;
  credit: string | number;
  currency: string;
  dimensions?: LedgerDimensionSet | null;
}

export interface PostingRuleJournalCandidateResult {
  resolvedAccounts?: PostingLineAccountBinding[] | null;
  ruleEvidence?: import("./posting-rule-evidence").PostingRuleEvidence | null;
  dryRunResult: RuleDryRunResult;
  selectedRuleId?: string | null;
  selectedRuleVersion?: string | null;
  generatedPostingLines: GeneratedPostingLine[];
  postingCommand?: AccountingPostingCommand | null;
  bookContext?: AccountingBookContext | null;
  bookPositionId?: string | null;
  economicEvent?: EconomicEventReference | null;
  projectionLineage?: ProjectionLineage | null;
  rulePackReference?: AccountingRulePackReference | null;
  journalEntryId?: string | null;
  totalDebits: number;
  totalCredits: number;
  imbalance: number;
  isBalanced: boolean;
  hasBlockingIssues: boolean;
  canSubmitForApproval: boolean;
  canPostWithoutAdditionalApproval: boolean;
  evidenceLinks: string[];
  issues: PostingRuleJournalCandidateIssue[];
}

export interface AccountingRuleTestCase {
  testCaseId: string;
  displayName: string;
  request: RuleDryRunRequest;
  expectedRuleId?: string | null;
  expectedRuleVersion?: string | null;
  expectBalancedPosting: boolean;
  expectedIssueCodes: string[];
  expectedGeneratedPostingLines?: GeneratedPostingLine[] | null;
  evidenceLinks?: string[] | null;
}

export interface AccountingRuleTestCaseResult {
  testCaseId: string;
  displayName: string;
  passed: boolean;
  dryRunResult: RuleDryRunResult;
  assertionIssues: AccountingConfigurationValidationIssue[];
}

export interface AccountingRuleTestSuiteResult {
  fundProfileId: string;
  ledgerBookId?: string | null;
  executedAtUtc: string;
  actor: string;
  totalCount: number;
  passedCount: number;
  failedCount: number;
  results: AccountingRuleTestCaseResult[];
}

export interface ExecuteAccountingRuleTestCasesRequest {
  fundProfileId: string;
  actor: string;
  testCases?: AccountingRuleTestCase[] | null;
  ledgerBookId?: string | null;
  correlationId?: string | null;
}

export interface UpsertAccountingRuleTestCaseRequest {
  fundProfileId: string;
  testCase: AccountingRuleTestCase;
  actor: string;
  ledgerBookId?: string | null;
  correlationId?: string | null;
  evidenceLinks?: string[] | null;
  companyId?: string | null;
  reportGroupPrincipalIds?: string[] | null;
}

export interface ManualJournalEntryLine {
  lineId: string;
  side: AccountingTemplateLineSide;
  amount: number;
  currency: string;
  accountPath: string;
  entityId?: string | null;
  fundAllocationId?: string | null;
  securityId?: string | null;
  securityDisplayName?: string | null;
  taxLotId?: string | null;
  description?: string | null;
  evidenceLink?: string | null;
  ledgerAccountSymbol?: string | null;
  ledgerAccountFinancialAccountId?: string | null;
  /** Security Master key of a per-security ledger account; the account identity when set (F2). Round-tripped by corrections. */
  ledgerAccountSecurityId?: string | null;
  dimensions?: LedgerDimensionSet | null;
  transactionCurrency?: { currency: string; amount: string | number; fxRateToFunctional: string | number } | null;
}

export interface ManualJournalEntryEvidenceAttachment {
  attachmentId: string;
  displayName: string;
  evidenceKind: string;
  uri: string;
  sourceSystem: string;
  addedAtUtc: string;
  addedBy: string;
  lineId?: string | null;
  description?: string | null;
}

export interface JournalEntryReversal {
  originalJournalEntryId: string;
  reversalJournalEntryId: string;
  reason: string;
  createdAtUtc: string;
  createdBy: string;
}

export interface JournalEntryRebook {
  originalJournalEntryId: string;
  rebookJournalEntryId: string;
  reason: string;
  createdAtUtc: string;
  createdBy: string;
}

export interface TreasuryLedgerContext {
  effectiveDate?: string | null;
  idempotencyKey?: string | null;
  fundEventId?: string | null;
  fundEventType?: string | null;
  capitalAccountId?: string | null;
  investorId?: string | null;
  paymentIntentId?: string | null;
  settlementReference?: string | null;
}

export interface ManualJournalEntryDraft {
  reconciliationBreakId?: string | null;
  /** Server-retained bank evidence. A transfer names the receiving case as its counterpart. */
  bankMovement?: { counterpart?: { reconciliationBreakId?: string | null } | null } | null;
  intercompanyFx?: { amount: string | number; currency: string; rate: string | number; rateId: string | null;
    rateSetId: string; rateSetRevision: number; policyId: string; policyRevision: string; configurationHash: string } | null;
  /** Opaque server-retained asset candidate authority; the browser never authors it. */
  assetAccountingDraft?: unknown | null;
  assetAccountingPostIntent?: unknown | null;
  assetAccountingPostingResult?: unknown | null;
  journalEntryId: string;
  status: ManualJournalEntryStatus;
  fundProfileId: string;
  ledgerBookId?: string | null;
  accountingBasis: AccountingBasisKind;
  accountingDate: string;
  periodId?: string | null;
  entityId?: string | null;
  fundNodeId?: string | null;
  currency: string;
  memo: string;
  preparedBy: string;
  createdAtUtc: string;
  updatedAtUtc: string;
  version: number;
  lines: ManualJournalEntryLine[];
  evidenceLinks: string[];
  validationIssues: AccountingConfigurationValidationIssue[];
  evidenceAttachments?: ManualJournalEntryEvidenceAttachment[] | null;
  totalDebits: number;
  totalCredits: number;
  imbalance: number;
  approvalId?: string | null;
  submittedAtUtc?: string | null;
  submittedBy?: string | null;
  entryType: ManualJournalEntryType;
  treasuryContext?: TreasuryLedgerContext | null;
  dimensions?: LedgerDimensionSet | null;
  lifecycleTransitions?: JournalEntryLifecycleTransition[] | null;
  reversalOfJournalEntryId?: string | null;
  rebookedFromJournalEntryId?: string | null;
  approvedAtUtc?: string | null;
  approvedBy?: string | null;
  postedAtUtc?: string | null;
  postedBy?: string | null;
  closedLockedAtUtc?: string | null;
  closeLockedBy?: string | null;
  reversal?: JournalEntryReversal | null;
  rebook?: JournalEntryRebook | null;
  recurringJournalEvidenceJson?: string | null;
  recurringJournalEvidenceDigest?: string | null;
  requiresRecurringJournalEvidence?: boolean;
  tenantId?: string | null;
  companyId?: string | null;
}
