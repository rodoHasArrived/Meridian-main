/**
 * Market-data lifecycle read models.
 *
 * Mirrors `/api/storage/lifecycle/*` in `Meridian.Ui.Shared.Endpoints.StorageLifecycleEndpoints`.
 * That group serializes with camelCase names and a string-enum converter, so decisions,
 * authorities and coverage statuses arrive as their C# member names. `DateOnly` values arrive
 * as `yyyy-MM-dd` strings.
 */

/** `MarketDataRetentionPolicyAuthority`: where the retention period an assessment applies came from. */
export type MarketDataRetentionPolicyAuthority =
  | "HostConfiguration"
  | "MaintenanceScheduleOverride"
  | "ImplicitDefault"
  | "OperatorWhatIf"
  /** Receipts of guarded orphan cleanup: a quiet period, not a retention period. */
  | "OrphanCleanup";

/** `MarketDataDispositionDecision`: whether retention may dispose of one expired file. */
export type MarketDataDispositionDecision =
  | "Eligible"
  | "BlockedByPreservationHold"
  | "BlockedByRetainedDependency"
  | "BlockedByIncompleteCoverage"
  | "BlockedByUnreadableHoldRegister"
  | "BlockedByUnidentifiedScope";

export type MarketDataDependencyCoverageStatus = "Complete" | "Unavailable";

export interface MarketDataRetentionPolicyBasis {
  retentionDays: number;
  /** Capacity receipts carry this limit and use zero for the inapplicable day count. */
  maxTotalBytes?: number | null;
  authority: MarketDataRetentionPolicyAuthority;
  explanation: string;
}

export interface MarketDataDependencyCoverageReport {
  sourceName: string;
  status: MarketDataDependencyCoverageStatus;
  dependencyCount: number;
  detail: string | null;
}

export interface MarketDataPartitionScope {
  symbol: string | null;
  eventType: string | null;
  periodStart: string | null;
  periodEnd: string | null;
}

export interface MarketDataDispositionItem {
  relativePath: string;
  sizeBytes: number;
  lastWriteUtc: string;
  scope: MarketDataPartitionScope;
  decision: MarketDataDispositionDecision;
  blockingReferences: string[];
  explanation: string;
  fileFingerprint: string;
}

/** `GET /api/storage/lifecycle/disposition-preview`. Read-only: nothing is deleted. */
export interface MarketDataDispositionPreview {
  generatedAtUtc: string;
  policy: MarketDataRetentionPolicyBasis;
  cutoffUtc: string;
  holdRevision: number | null;
  holdRegisterProblem: string | null;
  activeHoldCount: number;
  coverage: MarketDataDependencyCoverageReport[];
  dependencyCoverageComplete: boolean;
  basisFingerprint: string;
  candidateCount: number;
  truncated: boolean;
  eligibleCount: number;
  eligibleBytes: number;
  blockedCount: number;
  blockedBytes: number;
  items: MarketDataDispositionItem[];
  limitations: string[];
}

/** One host preservation hold. Holds never expire; a released hold is kept as evidence. */
export interface MarketDataPreservationHold {
  holdId: string;
  reason: string;
  symbols: string[];
  from: string | null;
  to: string | null;
  eventTypes: string[];
  placedBy: string;
  placedAtUtc: string;
  releasedBy: string | null;
  releasedAtUtc: string | null;
  releaseReason: string | null;
}

/** `GET /api/storage/lifecycle/holds`. */
export interface MarketDataPreservationHoldRegister {
  revision: number;
  activeCount: number;
  holds: MarketDataPreservationHold[];
}

/** Body of `POST /api/storage/lifecycle/holds`. */
export interface MarketDataPreservationHoldRequest {
  reason: string;
  symbols?: string[];
  from?: string | null;
  to?: string | null;
  eventTypes?: string[];
}

export interface MarketDataDisposedFile {
  relativePath: string;
  sizeBytes: number;
  contentSha256: string | null;
  outcome: string;
  detail: string | null;
}

export interface MarketDataDispositionReceipt {
  schemaVersion: number;
  receiptId: string;
  executionId: string;
  phase: "Intent" | "Outcome" | string;
  recordedAtUtc: string;
  policy: MarketDataRetentionPolicyBasis;
  basisFingerprint: string;
  holdRevision: number | null;
  coverage: MarketDataDependencyCoverageReport[];
  preservedCount: number;
  files: MarketDataDisposedFile[];
  note: string;
}

/** `GET /api/storage/lifecycle/disposition-receipts`: the latest receipts, newest first. */
export interface MarketDataDispositionReceiptLog {
  totalReceipts: number;
  interruptedReceiptIds: string[];
  receipts: MarketDataDispositionReceipt[];
}

export type MarketDataArchiveIntegrityStatus = "Verified" | "Missing" | "Altered" | "Unreadable" | "Unverifiable";

/** One archived logical partition re-checked against the hash recorded when tier migration archived it. */
export interface MarketDataArchiveIntegrityItem {
  logicalPath: string;
  scope: MarketDataPartitionScope;
  targetTier: string;
  targetRelativePath: string;
  receiptId: string;
  archivedAtUtc: string;
  expectedSha256: string | null;
  actualSha256: string | null;
  sourceStillPresent: boolean;
  status: MarketDataArchiveIntegrityStatus | string;
  explanation: string;
}

/** A tier migration that did not complete; nothing it wrote is a verified archive. */
export interface MarketDataFailedTierTransition {
  logicalPath: string;
  sourceRelativePath: string;
  targetTier: string;
  sourceRetained: boolean;
  recordedAtUtc: string;
  detail: string | null;
}

/** `GET /api/storage/lifecycle/archive-integrity`: read-only re-check of archived partitions. */
export interface MarketDataArchiveIntegrityReport {
  checkedAtUtc: string;
  totalReceipts: number;
  archivedPartitionCount: number;
  checkedCount: number;
  truncated: boolean;
  verifiedCount: number;
  missingCount: number;
  alteredCount: number;
  unreadableCount: number;
  unverifiableCount: number;
  items: MarketDataArchiveIntegrityItem[];
  failedTransitions: MarketDataFailedTierTransition[];
  limitations: string[];
}

export type MarketDataArchiveRetrievalReadiness =
  | "Retrievable"
  | "AlreadyAvailable"
  | "NoArchiveRecorded"
  | "ArchiveMissing"
  | "ArchiveAltered"
  | "ArchiveUnreadable"
  | "ArchiveUnverifiable"
  | "DestinationNotPermitted"
  | "UnsupportedRepresentation";

/**
 * `GET /api/storage/lifecycle/archive-retrieval/preview`: read-only assessment of copying one
 * archived partition back to its original location. A retrieval must name `receiptId`.
 */
export interface MarketDataArchiveRetrievalPreview {
  preparedAtUtc: string;
  logicalPath: string;
  scope: MarketDataPartitionScope | null;
  receiptId: string | null;
  archivedAtUtc: string | null;
  archiveTier: string | null;
  archiveRelativePath: string | null;
  archiveBytes: number | null;
  destinationTier: string | null;
  destinationRelativePath: string | null;
  expectedSha256: string | null;
  actualSha256: string | null;
  readiness: MarketDataArchiveRetrievalReadiness | string;
  canRetrieve: boolean;
  explanation: string;
  limitations: string[];
}

export interface MarketDataArchiveRetrievalRequest {
  logicalPath: string;
  expectedReceiptId: string;
  reason: string;
}

export type MarketDataArchiveRetrievalStatus = "Retrieved" | "Refused" | "StalePreview" | "Failed";

/** `POST /api/storage/lifecycle/archive-retrieval`: 201 Retrieved; 409 Refused or StalePreview; 500 Failed. */
export interface MarketDataArchiveRetrievalResult {
  status: MarketDataArchiveRetrievalStatus | string;
  retrievalId: string | null;
  destinationRelativePath: string | null;
  materializedSha256: string | null;
  materializedBytes: number | null;
  explanation: string;
  assessment: MarketDataArchiveRetrievalPreview;
}

export type StoredInformationClass =
  | "MarketData"
  | "FinancialAndOperationalRecords"
  | "LifecycleEvidence"
  | "WriteAheadLog"
  | "SystemState"
  | "Unclassified";

export interface StorageUsageBucket {
  name: string;
  bytes: number;
  files: number;
}

export interface StorageUsageClass {
  informationClass: StoredInformationClass | string;
  description: string;
  bytes: number;
  files: number;
  contributors: StorageUsageBucket[];
}

export interface MarketDataUsage {
  logicalPartitions: number;
  multiTierPartitions: number;
  additionalCopyBytes: number;
  byTier: StorageUsageBucket[];
  byEventType: StorageUsageBucket[];
  byAge: StorageUsageBucket[];
  multiTierExamples: string[];
}

/** `GET /api/storage/lifecycle/storage-usage`: read-only space by information class. */
export interface StorageUsageReport {
  measuredAtUtc: string;
  totalBytes: number;
  totalFiles: number;
  truncated: boolean;
  classes: StorageUsageClass[];
  marketData: MarketDataUsage;
  limitations: string[];
}
