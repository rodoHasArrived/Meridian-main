// Strategy intervention-preview and research-comparison route helpers. They live here, and are
// imported from here, because workstation-endpoints.ts is at its 2,000-line ratchet.
import { queryString } from "./endpoint-query-string";
import { UI_API_ROUTES } from "./ui-api-routes.generated";
import { routeWithParam, strategyEndpoint } from "./workstation-endpoints";

/** What pausing or stopping a registered strategy would and would not do. Reading it changes nothing. */
export function strategyInterventionPreviewEndpoint(strategyId: string, action: "pause" | "stop"): string {
  return `${strategyEndpoint(strategyId)}/intervention-preview${queryString({ action })}`;
}

/** One retained run as the strategy library shows it, for a link to a run the library does not list. */
export function workstationStrategyRunEndpoint(runId: string): string {
  return routeWithParam(UI_API_ROUTES.WorkstationStrategyRunById, "runId", runId);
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
export function workstationRunMonitoringEndpoint(runId: string, asOf?: string): string {
  return routeWithParam(UI_API_ROUTES.RunsMonitoring, "runId", runId) + queryString({ asOf });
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

export function investmentThesisRetirementsEndpoint(thesisId: string): string {
  return routeWithParam(UI_API_ROUTES.InvestmentThesisRetirements, "thesisId", thesisId);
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

export function workstationAccountingEvidenceEndpoint(runId: string, asOf: string | null, observationId: string | null, cursor: string | null, statementRunId: string | null = null): string {
  return routeWithParam(UI_API_ROUTES.RunsAccountingEvidence, "runId", runId) + queryString({ asOf, observationId, cursor, statementRunId });
}
