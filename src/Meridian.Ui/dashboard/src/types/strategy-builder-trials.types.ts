/** What has been counted for one saved definition: the distinct variants run against it. */
export interface StrategyBuilderTrialSummary {
  definitionId: string;
  /** False when the record exists and could not be read; the count is then unknown, not zero. */
  readable: boolean;
  /** Distinct variants run to a result; null when unknown. */
  distinctTrials?: number | null;
  /** Part of the count added after the record was full, where a repeat could not be recognized. */
  unremembered: number;
  firstTriedAt?: string | null;
  lastTriedAt?: string | null;
  /** What is and is not counted. */
  notes: string[];
}
