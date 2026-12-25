// Strategy intervention-preview and research-comparison route helpers. They live here, and are
// imported from here, because workstation-endpoints.ts is at its 2,000-line ratchet.
import { queryString } from "./endpoint-query-string";
import { UI_API_ROUTES } from "./ui-api-routes.generated";
import { routeWithParam, strategyEndpoint } from "./workstation-endpoints";

/** What pausing or stopping a registered strategy would and would not do. Reading it changes nothing. */
export function strategyInterventionPreviewEndpoint(strategyId: string, action: "pause" | "stop"): string {
  return `${strategyEndpoint(strategyId)}/intervention-preview${queryString({ action })}`;
}

/** A paper or live run beside the backtest it descends from, or beside the named backtest. */
export function workstationRunResearchComparisonEndpoint(runId: string, researchRunId?: string | null): string {
  return `${routeWithParam(UI_API_ROUTES.RunsResearchComparison, "runId", runId)}${queryString({ researchRunId })}`;
}

/** Which retained evidence and approvals belong to a run's strategy version and not to another. */
export function workstationRunRevisionAssessmentEndpoint(runId: string, againstRunId?: string | null): string {
  return `${routeWithParam(UI_API_ROUTES.RunsRevisionAssessment, "runId", runId)}${queryString({ againstRunId })}`;
}

/** Several retained runs added together over the dates they share. Posting it changes nothing. */
export function workstationRunPortfolioStudyEndpoint(): string {
  return UI_API_ROUTES.RunsPortfolioStudy;
}

/** The reviews retained for a paper or live run. GET reads them; POST records one. */
export function workstationRunReviewsEndpoint(runId: string, maxAgeDays?: number | null): string {
  return `${routeWithParam(UI_API_ROUTES.RunsReviews, "runId", runId)}${queryString({ maxAgeDays })}`;
}

/** What a paper or live run has done so far, beside its research and its loss tolerance. Reading it changes nothing. */
export function workstationRunMonitoringEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.RunsMonitoring, "runId", runId);
}

/** The paper and live runs that need a reviewer, most pressing first. Reading it changes nothing. */
export function workstationRunReviewQueueEndpoint(maxAgeDays?: number | null, limit?: number | null): string {
  return `${UI_API_ROUTES.RunReviewQueue}${queryString({ maxAgeDays, limit })}`;
}

/** The investment theses a run's strategy version was researched under. */
export function workstationRunThesesEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.RunsTheses, "runId", runId);
}

/** One thesis with the evidence retained for its candidates now. */
export function investmentThesisEndpoint(thesisId: string): string {
  return routeWithParam(UI_API_ROUTES.InvestmentThesisById, "thesisId", thesisId);
}

export function investmentThesisCandidatesEndpoint(thesisId: string): string {
  return routeWithParam(UI_API_ROUTES.InvestmentThesisCandidates, "thesisId", thesisId);
}

export function investmentThesisConclusionsEndpoint(thesisId: string): string {
  return routeWithParam(UI_API_ROUTES.InvestmentThesisConclusions, "thesisId", thesisId);
}

/** The deployment drafts that concern a run: the wording its promotion cited, and drafts written from it. */
export function workstationRunDeploymentDraftsEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.RunsDeploymentDrafts, "runId", runId);
}

/** One deployment draft as it reads against its source run now. */
export function deploymentDraftEndpoint(draftId: string): string {
  return routeWithParam(UI_API_ROUTES.DeploymentDraftById, "draftId", draftId);
}

export function deploymentDraftRevisionsEndpoint(draftId: string): string {
  return routeWithParam(UI_API_ROUTES.DeploymentDraftRevisions, "draftId", draftId);
}

export function deploymentDraftWithdrawalsEndpoint(draftId: string): string {
  return routeWithParam(UI_API_ROUTES.DeploymentDraftWithdrawals, "draftId", draftId);
}

/**
 * One page of a run's decision-to-fill timeline, optionally for one decision or for the decision
 * behind one order (by its OMS client order id). Reading it changes nothing.
 */
export function workstationRunDecisionTimelineEndpoint(
  runId: string,
  options: { signalId?: string | null; clientOrderId?: string | null; offset?: number | null; limit?: number | null } = {}
): string {
  return `${routeWithParam(UI_API_ROUTES.RunsDecisionTimeline, "runId", runId)}${queryString({
    signalId: options.signalId, clientOrderId: options.clientOrderId, offset: options.offset, limit: options.limit
  })}`;
}

/** A paper or live run read against the envelope recorded at its promotion. Reading it changes nothing. */
export function workstationRunExpectedBehaviourEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.RunsExpectedBehaviour, "runId", runId);
}

/** A run's retained retirement post-mortem. GET reads it; POST retires the run (stopping it when open). */
export function workstationRunRetirementEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.RunsRetirement, "runId", runId);
}

/** The retained retirement post-mortems in the caller's scope, newest first. */
export function workstationRunRetirementsEndpoint(): string {
  return UI_API_ROUTES.RunRetirements;
}
