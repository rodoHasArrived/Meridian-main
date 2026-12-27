/**
 * Saved portfolio watch conditions (`/api/portfolio/watch-conditions`). A condition is a named,
 * revisable check over the cross-strategy exposure the operator can read. Its only action is to flag
 * the portfolio for investigation; it never blocks, sizes or submits orders or changes a risk limit.
 */

/** A metric a condition can measure, with its unit and accepted thresholds. */
export interface PortfolioWatchMetricDescriptor {
  metric: string;
  label: string;
  /** `money` (base currency at cost basis), `percent` (0–100) or `count`. */
  unit: string;
  description: string;
  minimumThreshold: number | null;
  maximumThreshold: number | null;
  allowsSymbol: boolean;
}

/** The editable part of a condition; every revision stores one whole. */
export interface PortfolioWatchConditionDefinition {
  name: string;
  metric: string;
  /** `above` or `below`. */
  comparator: string;
  threshold: number;
  symbol?: string | null;
  /** Always `flag-for-investigation`; anything else is refused by the host. */
  action?: string | null;
  note?: string | null;
}

export interface PortfolioWatchConditionRevision {
  revision: number;
  definition: PortfolioWatchConditionDefinition;
  changedBy: string;
  changedAtUtc: string;
  reason: string;
  restoredFromRevision: number | null;
}

/** One retained evaluation, with the revision and threshold it used. */
export interface PortfolioWatchEvaluation {
  conditionId: string;
  revision: number;
  /** `flagged`, `clear` or `not-evaluable`. */
  state: string;
  observedValue: number | null;
  threshold: number;
  unit: string;
  explanation: string;
  previousState: string | null;
  changed: boolean;
  evaluatedBy: string;
  evaluatedAtUtc: string;
}

export interface PortfolioWatchCondition {
  conditionId: string;
  /** `personal` or `shared`. */
  visibility: string;
  owner: string;
  isArchived: boolean;
  current: PortfolioWatchConditionRevision;
  /** Newest first. */
  history: PortfolioWatchConditionRevision[];
  /** The signed-in operator's own last evaluation. */
  lastEvaluation: PortfolioWatchEvaluation | null;
  compatibilityNotes: string[];
}

export interface PortfolioWatchConditionCatalog {
  schemaVersion: number;
  metrics: PortfolioWatchMetricDescriptor[];
  conditions: PortfolioWatchCondition[];
  compatibilityNotes: string[];
  authority: string;
}

export interface CreatePortfolioWatchConditionRequest {
  visibility: string;
  definition: PortfolioWatchConditionDefinition;
  reason: string;
}

export interface RevisePortfolioWatchConditionRequest {
  expectedRevision: number;
  definition: PortfolioWatchConditionDefinition;
  reason: string;
}

export interface RestorePortfolioWatchConditionRequest {
  expectedRevision: number;
  revision: number;
  reason: string;
}

export interface ArchivePortfolioWatchConditionRequest {
  expectedRevision: number;
  reason: string;
}

export interface PreviewPortfolioWatchConditionRequest {
  definition: PortfolioWatchConditionDefinition;
}

/** What a draft would report now. Nothing is saved or retained. */
export interface PortfolioWatchConditionPreview {
  definition: PortfolioWatchConditionDefinition;
  unit: string;
  state: string;
  observedValue: number | null;
  explanation: string;
  asOf: string;
  limitations: string[];
}

export interface PortfolioWatchEvaluationRun {
  asOf: string;
  results: PortfolioWatchEvaluation[];
  limitations: string[];
}
