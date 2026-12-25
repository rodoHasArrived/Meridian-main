// Background walk-forward studies. Imported directly, not through @/lib/api.
import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { STRATEGY_BUILDER_API_ENDPOINTS, strategyBuilderStudyRunEndpoint } from "@/lib/workstation-endpoints.strategy-builder";
import type { StrategyBuilderWalkForwardRequest, StrategyBuilderWalkForwardResponse } from "@/types";
import type { StrategyBuilderStudyRunDetail, StrategyBuilderStudyRunList, StrategyBuilderStudyRunSummary } from "@/types/strategy-builder-study-runs.types";

export function getStrategyBuilderStudyRuns(options: ApiRequestOptions = {}) {
  return apiGetJson<StrategyBuilderStudyRunList>(STRATEGY_BUILDER_API_ENDPOINTS.studyRuns, options);
}

/** Starts a study. Sending the same `submissionId` and request again returns the study already stored. */
export function startStrategyBuilderStudyRun(submissionId: string, request: StrategyBuilderWalkForwardRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<StrategyBuilderStudyRunSummary>(STRATEGY_BUILDER_API_ENDPOINTS.studyRuns, { submissionId, request }, options);
}

export function getStrategyBuilderStudyRun(runId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<StrategyBuilderStudyRunDetail>(strategyBuilderStudyRunEndpoint(runId), options);
}

export function getStrategyBuilderStudyRunResult(runId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<StrategyBuilderWalkForwardResponse>(strategyBuilderStudyRunEndpoint(runId, "result"), options);
}

export function cancelStrategyBuilderStudyRun(runId: string, options: ApiRequestOptions = {}) {
  return apiPostJson<StrategyBuilderStudyRunSummary>(strategyBuilderStudyRunEndpoint(runId, "cancel"), undefined, options);
}
