import type { EvidenceVaultIdentity } from "./workstation-2";
import type { StatementColumnMapping, StatementImportIssue, StatementRecordPreview } from "./workstation-3";

export interface StatementKindSummary {
  kind: string;
  recordCount: number;
  sampleRecords: StatementRecordPreview[];
}

export interface StatementProfileSuggestion {
  profileId: string;
  displayName: string;
  score: number;
}

export interface StatementImportReviewRow {
  rowId: string;
  normalizedIndex: number;
  sourceRowNumber: number | null;
  record: StatementRecordPreview & {
    quantityExact?: string;
    priceExact?: string;
    cashAmountExact?: string;
    securityId?: string | null;
    reportedRealizedGain?: string | null;
  };
  issues: StatementImportIssue[];
  canExclude: boolean;
  exclusionDisabledReason?: string | null;
  canAcceptAsBreak: boolean;
}
export interface StatementImportRowDisposition {
  rowId: string;
  disposition: "Exclude" | "AcceptAsBreak";
  reason: string;
}
export interface StatementImportRowOutcome {
  rowId: string;
  normalizedIndex: number;
  disposition: string;
  reason?: string | null;
  status: string;
  runId?: string | null;
  caseIds?: string[];
}
export interface StatementImportRowPage { rows: StatementImportReviewRow[]; totalRows: number; offset: number; limit: number }
export interface StatementImportOutcomePage { rowOutcomes: StatementImportRowOutcome[]; totalRows: number; offset: number; limit: number }

export interface StatementImportAccount {
  accountId: string;
  accountCode: string;
  institution: string;
  supportsBankPublication?: boolean;
  supportsInbox?: boolean;
}

export interface StatementImportPreview {
  bankStatement?: {
    profileId: string; profileVersion: number; profileDigest: string; sourceDigest: string; normalizedDigest: string;
    statementDate: string | null; revision: number; currency: string | null; received: number; accepted: number;
    duplicates: number; rejected: number; inflows: string; outflows: string; closingBalance: string | null; driftDetected: boolean;
  } | null;
  quarantineToken?: string | null;
  quarantinedRows?: number[];
  reviewId?: string | null;
  rows?: StatementImportReviewRow[];
  totalRows?: number;
  rowsRoute?: string | null;
  connectorId: string;
  connectorDisplayName: string;
  profileId: string | null;
  fileName: string;
  fileSizeBytes: number;
  detectedColumns: string[];
  columnMappings: StatementColumnMapping[];
  recordCount: number;
  kindSummaries: StatementKindSummary[];
  issues: StatementImportIssue[];
  profileSuggestions: StatementProfileSuggestion[];
  status: "ReadyToImport" | "NeedsAttention" | string;
  nextAction: string;
  accountSnapshots?: StatementAccountSnapshotPreview[];
  activitySubtypeSummaries?: StatementActivitySubtypeSummary[];
  activityCompleteness?: StatementActivityCompleteness[];
  taxLotCount?: number;
  borrowPositionCount?: number;
}

export interface StatementAccountSnapshotPreview {
  providerId: string;
  accountId: string;
  asOf: string;
  currency: string;
  status: string;
  marginRegime: string;
  cash: number;
  equity: number;
  buyingPower: number;
  initialMargin: number | null;
  maintenanceMargin: number | null;
  excessLiquidity: number | null;
  marginLoan: number | null;
  multiplier: number | null;
  tradingBlocked: boolean | null;
  transfersBlocked: boolean;
  accountBlocked: boolean;
  /** Null when the statement did not report short permission. */
  shortingEnabled: boolean | null;
  optionsApprovedLevel: number | null;
  optionsTradingLevel: number | null;
  restrictions: string[];
}

export interface StatementActivitySubtypeSummary {
  category: string;
  subtype: string;
  recordCount: number;
}

export interface StatementActivityCompleteness {
  lastEventId: string | null;
  highWatermark: string | null;
  pageCount: number;
  sourceRecordCount: number;
  isComplete: boolean;
}

export interface StatementImportCommitResult {
  quarantinedRows?: number[];
  retryReviewId?: string | null;
  reviewId?: string | null;
  rowOutcomes?: StatementImportRowOutcome[];
  outcomesRoute?: string | null;
  totalRows?: number;
  runId: string;
  duplicate: boolean;
  recordCount: number;
  kindSummaries: StatementKindSummary[];
  breakCount: number;
  caseCount: number;
  retainedSourcePath: string;
  retainedCanonicalPath: string;
  status: string;
  nextAction: string;
  evidenceVaultIdentity?: EvidenceVaultIdentity | null;
  evidenceWorkbenchRoute?: string | null;
  reconciliationRoute?: string | null;
  breakIds?: string[];
  caseIds?: string[];
  reconciliationCaseRoutes?: string[];
  reconciliationCaseLinks?: StatementImportReconciliationCaseLink[];
  nextActions?: string[];
  retainedCanonicalEvidencePath?: string | null;
  statementReconciliationReportWorkflowId?: string | null;
  statementReconciliationReportStatusRoute?: string | null;
  operationsWorkflowId?: string | null;
  closeHandoff?: { fundAccountId: string; entityId: string; workflowVersion: number } | null;
  accountingScope?: StatementReconciliationAccountingScope | null;
}

export interface StatementImportReconciliationCaseLink {
  caseId: string;
  breakId?: string | null;
  route: string;
  label: string;
  status: string;
  priority: string;
  reason: string;
  suggestedNextAction: string;
}

export interface StatementFetchSchedule {
  progress?: {
    version: number; status: string; attempt: number; attemptedAt: string;
    retrievedAt?: string | null; importedAt?: string | null;
    records: number; pages: number; runId?: string | null; hasRetainedDocument: boolean;
  } | null;
  scheduleId: string;
  connectorId: string;
  externalAccountId: string;
  fundAccountId: string;
  sourceInstitution: string;
  mappingProfileId: string | null;
  toleranceProfileId: string;
  cadenceHours: number;
  enabled: boolean;
  lastRunAtUtc: string | null;
  lastRunStatus: string | null;
  nextDueAtUtc: string | null;
  sourceKind: StatementImportSourceKind;
  periodStart: string | null;
  periodEnd: string | null;
  accountingScope: StatementReconciliationAccountingScope | null;
  /** Moves to the next open ledger period once the current one has settled and been fetched. */
  rollForward?: boolean;
}

export interface StatementReconciliationAccountingScope {
  fundProfileId: string;
  ledgerBookId: string;
  accountingPeriodId: string;
  asOfDate: string;
}

export type StatementImportSourceKind = "broker" | "custodian";
export type StatementFetchDatasets = "activity" | "positions" | "all";

export interface StatementRecovery {
  reviewId: string;
  periodStart: string;
  periodEnd: string;
  toleranceProfileId?: string | null;
  rowDispositions: StatementImportRowDisposition[];
}
export type StatementInput = File | { deliveryId: string; name: string; recovery?: StatementRecovery | null };

export interface StatementImportPreviewRequest {
  retryReviewId?: string | null;
  toleranceProfileId?: string | null;
  file: StatementInput;
  connectorId?: string | null;
  mappingProfileId?: string | null;
  externalAccountId: string;
  sourceKind: StatementImportSourceKind;
  sourceInstitution: string;
  fundAccountId: string;
  periodStart: string;
  periodEnd: string;
}

export interface StatementFetchPreviewRequest {
  connectorId: string;
  externalAccountId: string;
  fundAccountId: string;
  sourceInstitution: string;
  sourceKind: StatementImportSourceKind;
  since?: string | null;
  mappingProfileId?: string | null;
  datasets?: StatementFetchDatasets | null;
}

export interface StatementFetchScheduleUpsertRequest {
  scheduleId?: string | null;
  connectorId: string;
  externalAccountId: string;
  fundAccountId: string;
  sourceInstitution: string;
  mappingProfileId?: string | null;
  toleranceProfileId?: string | null;
  cadenceHours: number;
  enabled: boolean;
  sourceKind?: StatementImportSourceKind | null;
  periodStart: string;
  periodEnd: string;
  rollForward?: boolean;
}
