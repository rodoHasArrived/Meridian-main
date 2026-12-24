// Mirrors Meridian.Contracts.Workstation.StrategyDecisionTimelineDtos (GET /api/workstation/runs/{runId}/decision-timeline).

export type StrategyDecisionTimelineStage = "signal" | "intent" | "risk" | "broker" | "fill" | "posting";

export type StrategyDecisionTimelineStepStatus = "retained" | "not-retained" | "not-applicable" | "unavailable";

export interface StrategyDecisionTimelineStep {
  stage: StrategyDecisionTimelineStage;
  status: StrategyDecisionTimelineStepStatus;
  occurredAt: string | null;
  title: string;
  detail?: string | null;
  source?: string | null;
  references?: Record<string, string> | null;
}

export interface StrategyDecisionCondition {
  ruleId: string;
  reasonCode: string;
  explanation: string;
  severity: string;
  evidence: string[];
}

export interface StrategyDecisionTimelineItem {
  signalId: string;
  subjectId: string;
  outcome: string;
  decidedAt: string;
  intendedQuantity: number | null;
  referencePrice: number | null;
  orderId: string | null;
  clientOrderId: string | null;
  intentId: string | null;
  conditions: StrategyDecisionCondition[];
  steps: StrategyDecisionTimelineStep[];
}

export interface StrategyDecisionTimeline {
  runId: string;
  mode: string;
  traceRetained: boolean;
  totalDecisions: number;
  offset: number;
  limit: number;
  decisions: StrategyDecisionTimelineItem[];
  truncated: boolean;
  truncationNote: string | null;
  unreadableLines: number;
  coverageNote: string;
}
