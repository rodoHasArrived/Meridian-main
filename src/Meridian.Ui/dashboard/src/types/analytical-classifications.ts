/**
 * User-defined analytical classifications (`/api/portfolio/classifications`): sleeves, themes or
 * issuer groups that partition the caller's authorized cross-strategy exposure. They never change
 * instrument identity, asset class, accounting, valuation, risk limits or restrictions.
 */

export type AnalyticalClassificationScope = "personal" | "shared";

/** One symbol placed in one bucket. */
export interface AnalyticalClassificationAssignment {
  symbol: string;
  bucket: string;
}

/** One immutable revision; `change` is `Created`, `Revised` or `Restored`. */
export interface AnalyticalClassificationRevision {
  revision: number;
  name: string;
  description?: string | null;
  buckets: string[];
  assignments: AnalyticalClassificationAssignment[];
  changedBy: string;
  changedAtUtc: string;
  change: string;
  restoredFromRevision?: number | null;
}

/** A classification the caller can see, with every revision newest first. */
export interface AnalyticalClassificationScheme {
  schemeId: string;
  scope: AnalyticalClassificationScope | string;
  owner: string;
  canEdit: boolean;
  current: AnalyticalClassificationRevision;
  history: AnalyticalClassificationRevision[];
  /** Stored fields this host does not use; kept on save, never dropped. */
  compatibilityNotes: string[];
}

/** Visible classifications and the limits the host enforces. */
export interface AnalyticalClassificationCatalog {
  schemes: AnalyticalClassificationScheme[];
  maxBuckets: number;
  maxAssignments: number;
  unclassifiedBucket: string;
  reservedNames: string[];
  basis: string;
}

export interface CreateAnalyticalClassificationRequest {
  name: string;
  description?: string | null;
  scope: AnalyticalClassificationScope;
  buckets: string[];
  assignments: AnalyticalClassificationAssignment[];
}

/** `expectedRevision` must equal the current revision, or the save is refused with `stale_revision`. */
export interface UpdateAnalyticalClassificationRequest {
  expectedRevision: number;
  name: string;
  description?: string | null;
  buckets: string[];
  assignments: AnalyticalClassificationAssignment[];
}

export interface RestoreAnalyticalClassificationRequest {
  expectedRevision: number;
  fromRevision: number;
}

export interface ArchiveAnalyticalClassificationRequest {
  expectedRevision: number;
}

/** Exposure for one bucket; `shareOfGross` is a fraction of 1. */
export interface ClassifiedExposureBucket {
  bucket: string;
  isUnclassified: boolean;
  longExposure: number;
  shortExposure: number;
  grossExposure: number;
  netExposure: number;
  shareOfGross: number;
  symbols: string[];
}

/** Authorized exposure grouped by one classification revision; totals equal the ungrouped report. */
export interface ClassifiedExposureReport {
  schemeId: string;
  schemeName: string;
  scope: string;
  schemeRevision: number;
  asOf: string;
  grossExposure: number;
  netExposure: number;
  buckets: ClassifiedExposureBucket[];
  assignedSymbolsNotHeld: string[];
  basis: string;
}

export interface ClassificationSymbolMove {
  symbol: string;
  fromBucket: string;
  toBucket: string;
  grossExposure: number;
}

/** What saving a proposed revision would change. Nothing is saved. */
export interface ClassificationChangePreview {
  schemeId: string;
  currentRevision: number;
  revisionConflict: boolean;
  before: ClassifiedExposureReport;
  after: ClassifiedExposureReport;
  heldSymbolMoves: ClassificationSymbolMove[];
  unresolved: string[];
}
