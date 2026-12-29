// Deployment drafts: a proposed deployment of one retained run, read against that run. Mirrors
// src/Meridian.Contracts/Workstation/StrategyDeploymentDraftDtos.cs.

export type LossToleranceAction = "warn" | "pause";

export interface StrategyDeploymentDraftRevision {
  revision: number;
  name: string;
  plannedCapital: number;
  currency: string | null;
  /** Null when no tolerance was stated. It is never zero by default. */
  lossTolerance: number | null;
  fundAccountId: string | null;
  feedReference: string | null;
  evaluationSchedule: string | null;
  parameterOverrides: Record<string, string>;
  notes: string | null;
  reason: string | null;
  sourceStrategyArtifactId: string | null;
  sourceInputHashSha256: string | null;
  sourceParameterDigest: string;
  revisedBy: string;
  revisedAt: string;
  /** What happens when the deployed run passes the tolerance. Null when nothing was chosen, which warns. */
  lossToleranceAction?: LossToleranceAction | null;
}

/** `blocking` refuses a promotion that cites the draft; `review` and `information` refuse nothing. */
export interface StrategyDeploymentDraftFinding {
  code: string;
  severity: "blocking" | "review" | "information" | string;
  summary: string;
  detail: string | null;
}

export interface StrategyDeploymentDraftParameter {
  key: string;
  sourceValue: string | null;
  requestedValue: string;
  coveredBySource: boolean;
}

/** Arithmetic on retained values, not a forecast. A null figure is not retained; it is not zero. */
export interface StrategyDeploymentDraftCapital {
  plannedCapital: number;
  sourceCapital: number | null;
  capitalRatio: number | null;
  sourceMaxDrawdownFraction: number | null;
  drawdownAtPlannedCapital: number | null;
  lossTolerance: number | null;
  otherOpenDrafts: number;
  otherOpenDraftsCapital: number;
}

export interface StrategyDeploymentDraftGate {
  /** False when the host cannot read the promotion gate; nothing is then known of it. */
  read: boolean;
  eligible: boolean | null;
  reason: string | null;
  blockingReasons: string[];
}

export interface StrategyDeploymentDraftApproval {
  promotionId: string;
  targetRunId: string | null;
  citedRevision: number;
  approvedBy: string | null;
  approvedAt: string;
  revisedSinceApproval: boolean;
}

export interface StrategyDeploymentDraft {
  draftId: string;
  status: "open" | "withdrawn" | string;
  readiness: "citable" | "blocked" | "gate-blocked" | "approved" | "withdrawn" | string;
  readinessDetail: string;
  sourceRunId: string;
  sourceRunMode: string;
  targetMode: "paper" | "live" | string;
  strategyId: string;
  strategyName: string;
  current: StrategyDeploymentDraftRevision;
  revisions: StrategyDeploymentDraftRevision[];
  findings: StrategyDeploymentDraftFinding[];
  capital: StrategyDeploymentDraftCapital;
  parameters: StrategyDeploymentDraftParameter[];
  gate: StrategyDeploymentDraftGate;
  approval: StrategyDeploymentDraftApproval | null;
  /** Present only while a promotion approval may cite the current revision. */
  evidenceReference: string | null;
  createdBy: string;
  createdAt: string;
  withdrawnBy: string | null;
  withdrawnAt: string | null;
  withdrawalReason: string | null;
  unreadableRecords: number;
  authority: string;
}

export interface StrategyDeploymentDraftSummary {
  draftId: string;
  name: string;
  status: string;
  sourceRunId: string;
  targetMode: string;
  strategyId: string;
  strategyName: string;
  revision: number;
  plannedCapital: number;
  currency: string | null;
  fundAccountId: string | null;
  createdBy: string;
  createdAt: string;
  lastChangedAt: string;
}

export interface StrategyRunApprovedDeployment {
  draftId: string;
  promotionId: string;
  citedRevision: number;
  latestRevision: number | null;
  revisedSinceApproval: boolean;
  /** The cited wording, or null when it can no longer be read. */
  revision: StrategyDeploymentDraftRevision | null;
}

export interface StrategyRunDeploymentDrafts {
  runId: string;
  runMode: string;
  approvedUnder: StrategyRunApprovedDeployment | null;
  draftsFromThisRun: StrategyDeploymentDraftSummary[];
  notes: string[];
  /** True when a promotion created the run and what it was approved under can no longer be read. */
  approvalUnreadable?: boolean;
}

export interface CreateStrategyDeploymentDraftRequest {
  sourceRunId: string;
  name: string;
  plannedCapital: number;
  currency?: string | null;
  lossTolerance?: number | null;
  fundAccountId?: string | null;
  feedReference?: string | null;
  evaluationSchedule?: string | null;
  parameterOverrides?: Record<string, string> | null;
  notes?: string | null;
  lossToleranceAction?: LossToleranceAction | null;
}

export interface ReviseStrategyDeploymentDraftRequest extends Omit<CreateStrategyDeploymentDraftRequest, "sourceRunId"> {
  expectedRevision: number;
  reason: string;
}
