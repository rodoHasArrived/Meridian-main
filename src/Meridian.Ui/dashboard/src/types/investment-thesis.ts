// Mirrors src/Meridian.Contracts/Workstation/InvestmentThesisDtos.cs.

export type InvestmentThesisMeasure =
  | "total-return" | "annualized-return" | "max-drawdown" | "sharpe-ratio"
  | "fill-count" | "out-of-sample-sharpe" | "walk-forward-degradation";
export type InvestmentThesisStage = "research" | "deployed";
export type InvestmentThesisReading = "met" | "not-met" | "unavailable";
export type InvestmentThesisConclusionKind = "supported-so-far" | "not-supported" | "inconclusive" | "withdrawn";
export type InvestmentThesisStatus = "open" | "concluded" | "conclusion-superseded";
export type InvestmentThesisRunRelation = "candidate-version" | "candidate-descendant" | "same-strategy-other-version";

export interface InvestmentThesisCriterion {
  code: string;
  measure: InvestmentThesisMeasure | string;
  comparator: "at-least" | "at-most" | string;
  threshold: number;
  stage: InvestmentThesisStage | string;
  note: string | null;
}

export interface InvestmentThesisRevision {
  revision: number;
  title: string;
  rationale: string;
  expectedReturnSource: string | null;
  universe: string | null;
  horizon: string | null;
  benchmark: string | null;
  invalidatedBy: string | null;
  criteria: InvestmentThesisCriterion[];
  statedBy: string;
  statedAt: string;
  revisionReason: string | null;
}

export interface InvestmentThesisCandidate {
  candidateId: string;
  runId: string;
  strategyId: string;
  strategyName: string;
  strategyArtifactId: string | null;
  label: string | null;
  linkedBy: string;
  linkedAt: string;
  linkedAtRevision: number;
  withdrawnBy?: string | null;
  withdrawnAt?: string | null;
  withdrawalReason?: string | null;
}

export interface InvestmentThesisCriterionReading {
  code: string;
  measure: InvestmentThesisMeasure | string;
  comparator: string;
  threshold: number;
  /** Null when the result does not retain the figure. Null is never zero. */
  observed: number | null;
  reading: InvestmentThesisReading | string;
  detail: string | null;
}

export interface InvestmentThesisStageEvidence {
  runId: string;
  runMode: string;
  from: string | null;
  to: string | null;
  resultRetained: boolean;
  readings: InvestmentThesisCriterionReading[];
  met: number;
  notMet: number;
  unavailable: number;
}

export interface InvestmentThesisCandidateEvidence {
  candidate: InvestmentThesisCandidate;
  /** Null when the named backtest is no longer visible. */
  research: InvestmentThesisStageEvidence | null;
  /** Null when the version has no paper or live run. */
  deployed: InvestmentThesisStageEvidence | null;
  backtestsOfVersion: number;
  backtestsOfVersionMeetingResearchCriteria: number | null;
  paperRunsOfVersion: number;
  liveRunsOfVersion: number;
  notes: string[];
}

export interface InvestmentThesisTrialDisclosure {
  candidateCount: number;
  withdrawnCandidateCount: number;
  backtestsOfCandidateVersions: number;
  otherBacktestsOfCandidateStrategies: number;
  criteriaStatedAfterResearchEnded: boolean;
  statement: string;
}

export interface InvestmentThesisConclusion {
  conclusionId: string;
  conclusion: InvestmentThesisConclusionKind | string;
  reason: string;
  revision: number;
  evidenceFingerprint: string;
  candidateCount: number;
  backtestsOfCandidateVersions: number;
  concludedBy: string;
  concludedAt: string;
}

export interface InvestmentThesis {
  thesisId: string;
  status: InvestmentThesisStatus | string;
  current: InvestmentThesisRevision;
  earlierRevisions: InvestmentThesisRevision[];
  candidates: InvestmentThesisCandidateEvidence[];
  withdrawnCandidates: InvestmentThesisCandidate[];
  trials: InvestmentThesisTrialDisclosure;
  conclusion: InvestmentThesisConclusion | null;
  conclusionCurrency: "current" | "superseded" | null;
  conclusionChanges: string[];
  earlierConclusions: InvestmentThesisConclusion[];
  evidenceFingerprint: string;
  notes: string[];
  method: string;
}

export interface InvestmentThesisSummary {
  thesisId: string;
  title: string;
  revision: number;
  candidateCount: number;
  latestConclusion: string | null;
  statedBy: string;
  statedAt: string;
  lastChangedAt: string;
}

export interface InvestmentThesisList {
  theses: InvestmentThesisSummary[];
  unreadableRecords: number;
}

export interface StrategyRunThesisLink {
  thesisId: string;
  title: string;
  revision: number;
  relation: InvestmentThesisRunRelation | string;
  candidateId: string;
  candidateRunId: string;
  candidateLabel: string | null;
  rationale: string;
  invalidatedBy: string | null;
  latestConclusion: string | null;
  detail: string;
}

export interface StrategyRunTheses {
  runId: string;
  runMode: string;
  strategyArtifactId: string | null;
  theses: StrategyRunThesisLink[];
  notes: string[];
}

export interface InvestmentThesisCriterionRequest {
  measure: InvestmentThesisMeasure;
  threshold: number;
  stage: InvestmentThesisStage;
  note?: string | null;
}

export interface StateInvestmentThesisRequest {
  title: string;
  rationale: string;
  expectedReturnSource?: string | null;
  universe?: string | null;
  horizon?: string | null;
  benchmark?: string | null;
  invalidatedBy?: string | null;
  criteria: InvestmentThesisCriterionRequest[];
  candidateRunId?: string | null;
  candidateLabel?: string | null;
}
