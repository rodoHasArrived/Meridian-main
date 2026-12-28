// Parameter sweeps kept for a saved definition, split out of strategy-builder.types.ts, which is at
// the file-size limit.
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderDataSource,
  StrategyBuilderObjective,
  StrategyBuilderOverfittingEvidence,
  StrategyBuilderParameterRange,
  StrategyBuilderParameterStability,
  StrategyBuilderResearchRun,
  StrategyBuilderSelectionEvidence
} from "./strategy-builder.types";

/** What the trial ledger held for a kept sweep. */
export interface StrategyBuilderSweepTrialScope {
  definitionId: string;
  combinationsCounted: number;
  /** Null when the record could not be read. */
  countedPriorTrials?: number | null;
  declaredPriorTrials: number;
  /** False when this sweep's combinations are not on the ledger. */
  recorded: boolean;
  distinctTrialsOnRecord?: number | null;
}

/** One kept sweep with every cell, as the sweep computed it. */
export interface StrategyBuilderSweepExperiment {
  experimentId: string;
  definitionId: string;
  createdAt: string;
  definitionRevision: string;
  economicFingerprint: string;
  /** Sealed dataset identity, or `unpinned` when the sweep was not pinned to one verified sealed dataset. */
  datasetIdentity: string;
  workingSetId?: string | null;
  dataSources: StrategyBuilderDataSource[];
  /** Window, capital, costs and data selection; carries no definition. */
  assumptions: Omit<StrategyBuilderBacktestRequest, "definition"> & { definition?: null };
  objective: StrategyBuilderObjective;
  parameters: StrategyBuilderParameterRange[];
  /** In grid order. */
  runs: StrategyBuilderResearchRun[];
  bestRun?: number | null;
  selection?: StrategyBuilderSelectionEvidence | null;
  stability?: StrategyBuilderParameterStability | null;
  overfitting?: StrategyBuilderOverfittingEvidence | null;
  trials: StrategyBuilderSweepTrialScope;
  warnings: string[];
  contentHash: string;
}

/** The headline of one kept sweep. */
export interface StrategyBuilderSweepExperimentSummary {
  experimentId: string;
  createdAt: string;
  definitionRevision: string;
  datasetIdentity: string;
  from: string;
  to: string;
  objective: StrategyBuilderObjective;
  parameters: StrategyBuilderParameterRange[];
  combinations: number;
  combinationsFailed: number;
  bestParameters?: Record<string, number> | null;
  bestObjective?: number | null;
  deflatedSharpe?: number | null;
  probabilityOfOverfitting?: number | null;
  worstRetention?: number | null;
}

/** The sweeps kept for one saved definition, newest first. */
export interface StrategyBuilderSweepExperimentList {
  definitionId: string;
  experiments: StrategyBuilderSweepExperimentSummary[];
  /** Files that could not be read or failed their integrity check. */
  unreadable: number;
}
