// Research working sets: sealed, hash-identified selections of locally stored market data that a
// research backtest can read without a provider or network connection. Shapes mirror
// `src/Meridian.Storage/Lifecycle/ResearchWorkingSet.cs` and
// `src/Meridian.Ui.Shared/Endpoints/ResearchWorkingSetEndpoints.cs`.

/** `NotEstablished`: Meridian does not record the provider's licensing terms for stored data. */
export type ResearchWorkingSetUsageRights = "NotEstablished" | (string & {});

/** Whether the stored data still matches the seal. */
export type ResearchWorkingSetIntegrity = "Intact" | "Changed" | (string & {});

/** Body for `POST /api/storage/working-sets`. Dates are `yyyy-MM-dd`. */
export interface ResearchWorkingSetRequest {
  name: string;
  symbols: string[];
  from: string;
  to: string;
  /** Omit to seal every stored event type; a backtest refuses a set sealed for fewer types than are stored. */
  eventTypes?: string[];
  purpose?: string;
}

/** One working set in a listing, without its partition list. */
export interface ResearchWorkingSetSummary {
  workingSetId: string;
  name: string;
  purpose: string | null;
  symbols: string[];
  from: string;
  to: string;
  eventTypes: string[];
  /** SHA-256 over the layout and the sealed partitions' paths, sizes and hashes. */
  datasetIdentity: string;
  partitionCount: number;
  totalBytes: number;
  /** Weekdays (summed over symbols) with at least one sealed partition. */
  coveredWeekdays: number;
  expectedWeekdays: number;
  sources: string[];
  usageRights: ResearchWorkingSetUsageRights;
  sealedBy: string;
  sealedAtUtc: string;
  isActive: boolean;
  retiredAtUtc: string | null;
  retireReason: string | null;
}

/** A manifest the host could not read, reported instead of skipped. */
export interface ResearchWorkingSetProblem {
  fileName: string;
  problem: string;
}

export interface ResearchWorkingSetListing {
  /** False when at least one manifest could not be read. */
  complete: boolean;
  problems: ResearchWorkingSetProblem[];
  workingSets: ResearchWorkingSetSummary[];
}

export interface ResearchWorkingSetSymbolCoverage {
  symbol: string;
  expectedWeekdays: number;
  coveredWeekdays: number;
  missingWeekdays: string[];
  missingTruncated: boolean;
  eventTypes: string[];
}

/**
 * The full manifest the seal and retire endpoints return. It has no `isActive` field: a working set
 * is active while `retiredAtUtc` is null.
 */
export interface ResearchWorkingSetManifest {
  schemaVersion: number;
  workingSetId: string;
  name: string;
  purpose: string | null;
  symbols: string[];
  from: string;
  to: string;
  eventTypes: string[];
  datasetIdentity: string;
  totalBytes: number;
  entries: Array<{ relativePath: string; sizeBytes: number; sha256: string; symbol: string; eventType: string | null }>;
  coverage: ResearchWorkingSetSymbolCoverage[];
  completenessBasis: string;
  unidentifiedFilesExcluded: number;
  sources: string[];
  usageRights: ResearchWorkingSetUsageRights;
  usageRightsExplanation: string;
  sealedBy: string;
  sealedAtUtc: string;
  retiredBy: string | null;
  retiredAtUtc: string | null;
  retireReason: string | null;
  contentHash: string;
}

/** Result of re-reading the sealed data. Read-only on the host. */
export interface ResearchWorkingSetVerification {
  workingSetId: string;
  datasetIdentity: string;
  verifiedAtUtc: string;
  integrity: ResearchWorkingSetIntegrity;
  isActive: boolean;
  filesChecked: number;
  missing: string[];
  modified: string[];
  unsealed: string[];
  listsTruncated: boolean;
  explanation: string;
}
