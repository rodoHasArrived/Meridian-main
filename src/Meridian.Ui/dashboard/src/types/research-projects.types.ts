// StrategyBuilder/ResearchModels.cs. Dates and instants remain the original ISO strings.
import type {
  StrategyBuilderBacktestEvidence, StrategyBuilderDataQualityReport, StrategyBuilderDataSource, StrategyBuilderEconomicInputEvidence,
  StrategyBuilderEvidenceAssumptions, StrategyBuilderHistoricalPriceBasis
} from "./strategy-builder.types";
import type { StrategyBuilderStudyRunStatus } from "./strategy-builder-study-runs.types";
import type { BenchmarkRelativeMetrics } from "./strategy-builder-research-surfaces.types";

export interface ResearchScope {
  tenantId: string;
  companyId: string;
}

export interface ResearchProjectInput {
  name: string;
  description?: string | null;
  hypothesis?: string | null;
  tags?: string[];
  definitionIds?: string[];
}

/** Full replacement. A null or omitted baseline clears the selection. */
export interface ResearchProjectUpdate {
  expectedRevision: number;
  project: ResearchProjectInput;
  baselineExperimentId?: string | null;
}

export interface ResearchProjectArchive {
  expectedRevision: number;
}

export interface ResearchProject extends Required<ResearchProjectInput> {
  projectId: string;
  scope: ResearchScope;
  owner: string;
  baselineExperimentId: string | null;
  createdAt: string;
  updatedAt: string;
  updatedBy: string;
  revision: number;
  archived: boolean;
}

export interface ResearchPage<T> {
  items: T[];
  offset: number;
  nextOffset: number | null;
}

export type ResearchDatasetStatus = "VerifiedImmutable" | "Mutable" | "Missing" | "Incomplete" | "Changed" | "Unavailable";

export interface ResearchDataset {
  status: ResearchDatasetStatus;
  workingSetId: string | null;
  datasetIdentity: string | null;
  verifiedAt: string | null;
  findings: string[];
  replayPermitted: boolean;
}

export type ResearchAssumptions = Omit<StrategyBuilderEvidenceAssumptions, "cashEvents" | "barSources"> & {
  cashEvents?: StrategyBuilderEvidenceAssumptions["cashEvents"] | null;
  barSources?: string[] | null;
  warmupFrom?: string | null;
};

export type ResearchExperimentCreate = {
  expectedProjectRevision: number;
  definitionId: string;
  definitionRevision: string;
  parentExperimentId?: string | null;
} & (
  | { assumptions: ResearchAssumptions; parameterOverrides?: Record<string, number>; sourceEvidenceId?: never }
  | { sourceEvidenceId: string; assumptions?: never; parameterOverrides?: never }
);

export interface ResearchExperiment {
  experimentId: string;
  projectId: string;
  projectRevision: number;
  scope: ResearchScope;
  parentExperimentId: string | null;
  definitionId: string;
  definitionRevision: string;
  authoringRoute: "ComposedResearch";
  strategyArtifactId: string | null;
  parameters: Record<string, number>;
  universe: string[];
  assumptions: ResearchAssumptions;
  dataset: ResearchDataset;
  currency: string | null;
  /** Requested treatment. The bar declarations belong to observedPriceBases on a result. */
  priceBasis: "Adjusted" | "AsStored" | null;
  calendar: string | null;
  engineVersion: string | null;
  sourceEvidenceId: string | null;
  sourceOutcomeFingerprint: string | null;
  createdBy: string;
  createdAt: string;
  status: "Configured" | "Historical";
}

export type ResearchAttemptKind = "Backtest" | "RecordBacktest" | "Reproduce";
export type ResearchReproductionStatus = "NotAttempted" | "Reproduced" | "Diverged" | "Unavailable";
export type ResearchProgress = "CheckingInputs" | "RunningBacktest" | "Comparing" | "Saving";

export type ResearchSubmission = { submissionId: string; retryOfAttemptId?: string } & (
  | { kind: "Backtest" | "RecordBacktest"; sourceAttemptId?: never }
  | { kind: "Reproduce"; sourceAttemptId?: string }
);

export interface ResearchAttempt {
  attemptId: string;
  experimentId: string;
  projectId: string;
  submissionId: string;
  requestFingerprint: string;
  kind: ResearchAttemptKind;
  sourceAttemptId: string | null;
  retryOfAttemptId: string | null;
  submittedBy: string;
  submittedAt: string;
  status: StrategyBuilderStudyRunStatus;
  startedAt: string | null;
  completedAt: string | null;
  interruptionNoticedAt: string | null;
  cancelRequestedAt: string | null;
  cancelRequestedBy: string | null;
  resultId: string | null;
  evidenceId: string | null;
  reproductionCheckId: string | null;
  reproduction: ResearchReproductionStatus;
  failure: string | null;
  /** Unknown while queued or observed from a different worker host. */
  progress: ResearchProgress | null;
  datasetStatus: ResearchDatasetStatus | null;
  sourceEvidenceId: string | null;
}

export interface ResearchHistoricalResult {
  resultId: string;
  attemptId: string;
  experimentId: string;
  engineVersion: string;
  backtest: StrategyBuilderBacktestEvidence & {
    datasetIdentity?: string | null;
    economicInputs?: StrategyBuilderEconomicInputEvidence[] | null;
    securityTermInputs?: Array<{
      securityId: string; streamVersion: number; alias: string; symbol: string;
      termPath: string; referenceField: string; sourceValue: string; engineValue: number;
    }> | null;
    biasWarnings?: Array<{
      code: string; severity: "Info" | "Caution" | "Warning"; title: string; detail: string;
    }> | null;
  };
  warnings: string[];
  dataset: ResearchDataset;
  dataSources: StrategyBuilderDataSource[] | null;
  dataReceivedThroughUtc: string | null;
  benchmark: BenchmarkRelativeMetrics | null;
  instrumentCoverage: Array<{
    instrument: string; status: string; calendar: string | null;
    observedSessions: number; expectedSessions: number | null; missingSessions: string[];
  }> | null;
  securityInputsHash: string | null;
  differences: string[] | null;
  sourceMixHash: string | null;
  dataRevisions: Array<{
    revisionId: string; contentHash: string; servingProvider: string; instrument: string; granularity: string;
  }> | null;
  dataQuality: StrategyBuilderDataQualityReport | null;
  observedPriceBases: Record<string, StrategyBuilderHistoricalPriceBasis> | null;
  /** Strategy, warm-up and benchmark rows in replay order. Null when no bars were observed. */
  replayBarsHash: string | null;
}

export interface ResearchLineage {
  projectId: string;
  projectRevision: number;
  definitionId: string;
  definitionRevision: string;
  experimentId: string;
  parentExperimentId: string | null;
  attemptId: string | null;
  sourceAttemptId: string | null;
  resultId: string | null;
  evidenceId: string | null;
  reproductionCheckId: string | null;
  publishedRunId: string | null;
  researchArtifactId: string | null;
  executableArtifactId: string | null;
  paperDeploymentId: string | null;
  liveDeploymentId: string | null;
  originalDataset: ResearchDataset;
  currentDataset: ResearchDataset;
  reproduction: ResearchReproductionStatus;
  limitations: string[];
  sourceEvidenceId: string | null;
  sourcePublishedRunId: string | null;
}

export type ResearchErrorCode =
  | "InvalidRequest" | "NotFound" | "RevisionConflict" | "Archived" | "SubmissionConflict" | "ResultUnavailable"
  | "QueueFull" | "WorkerUnavailable" | "StorageUnavailable" | "IntegrityFailure";

export interface ResearchError {
  code: ResearchErrorCode;
  error: string;
  currentRevision: number | null;
}
