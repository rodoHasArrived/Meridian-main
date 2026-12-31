// Imported directly, like the Strategy Builder study client. No caller supplies scope or actor.
import { ApiError } from "@/lib/api-errors";
import { apiGetJson, apiPostJson, apiPutJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { queryString } from "@/lib/endpoint-query-string";
import {
  STRATEGY_BUILDER_API_ENDPOINTS, researchAttemptEndpoint, researchExperimentEndpoint, researchProjectEndpoint
} from "@/lib/workstation-endpoints.strategy-builder";
import type {
  ResearchAttempt, ResearchError, ResearchErrorCode, ResearchExperiment, ResearchExperimentCreate, ResearchHistoricalResult,
  ResearchLineage, ResearchPage, ResearchProject, ResearchProjectArchive, ResearchProjectInput, ResearchProjectUpdate, ResearchSubmission
} from "@/types";

type Options = Pick<ApiRequestOptions, "signal">;
type Paging = { offset?: number; limit?: number };
const projects = STRATEGY_BUILDER_API_ENDPOINTS.researchProjects;

function read<T>(path: string, { signal }: Options): Promise<T> {
  return apiGetJson<T>(path, { signal, allowDevelopmentFallback: false, requireCompleteResponse: true });
}

export function listResearchProjects(page: Paging & { includeArchived?: boolean } = {}, options: Options = {}) {
  return read<ResearchPage<ResearchProject>>(projects + queryString(page), options);
}

export function getResearchProject(projectId: string, options: Options & { revision?: number } = {}) {
  // The shared query encoder omits non-finite values. A bad revision must never select the latest hypothesis.
  if (options.revision !== undefined && (!Number.isSafeInteger(options.revision) || options.revision < 1)) {
    throw new Error("Select a positive project revision or omit it.");
  }
  return read<ResearchProject>(researchProjectEndpoint(projectId) + queryString({ revision: options.revision }), options);
}

export function createResearchProject(project: ResearchProjectInput, options: Options = {}) {
  return apiPostJson<ResearchProject>(projects, project, options);
}

export function updateResearchProject(projectId: string, update: ResearchProjectUpdate, options: Options = {}) {
  return apiPutJson<ResearchProject>(researchProjectEndpoint(projectId), update, options);
}

export function archiveResearchProject(projectId: string, archive: ResearchProjectArchive, options: Options = {}) {
  return apiPostJson<ResearchProject>(researchProjectEndpoint(projectId, "archive"), archive, options);
}

export function listResearchExperiments(projectId: string, page: Paging = {}, options: Options = {}) {
  return read<ResearchPage<ResearchExperiment>>(researchProjectEndpoint(projectId, "experiments") + queryString(page), options);
}

export function getResearchExperiment(projectId: string, experimentId: string, options: Options = {}) {
  return read<ResearchExperiment>(researchExperimentEndpoint(projectId, experimentId), options);
}

export function createResearchExperiment(projectId: string, experiment: ResearchExperimentCreate, options: Options = {}) {
  return apiPostJson<ResearchExperiment>(researchProjectEndpoint(projectId, "experiments"), experiment, options);
}

export function listResearchAttempts(projectId: string, experimentId: string, page: Paging = {}, options: Options = {}) {
  return read<ResearchPage<ResearchAttempt>>(researchExperimentEndpoint(projectId, experimentId, "attempts") + queryString(page), options);
}

/** After a transport failure, resubmit the original body. A deliberate retry uses a fresh submissionId and retryOfAttemptId. */
export function submitResearchAttempt(projectId: string, experimentId: string, submission: ResearchSubmission, options: Options = {}) {
  return apiPostJson<ResearchAttempt>(researchExperimentEndpoint(projectId, experimentId, "attempts"), submission, options);
}

export function getResearchAttempt(projectId: string, experimentId: string, attemptId: string, options: Options = {}) {
  return read<ResearchAttempt>(researchAttemptEndpoint(projectId, experimentId, attemptId), options);
}

export function cancelResearchAttempt(projectId: string, experimentId: string, attemptId: string, options: Options = {}) {
  return apiPostJson<ResearchAttempt>(researchAttemptEndpoint(projectId, experimentId, attemptId, "cancel"), undefined, options);
}

export function getExperimentResult(projectId: string, experimentId: string, attemptId: string, options: Options = {}) {
  return read<ResearchHistoricalResult>(researchAttemptEndpoint(projectId, experimentId, attemptId, "result"), options);
}

/** Omitting the attempt asks only about the immutable configuration and any explicit historical reference. */
export function getResearchLineage(projectId: string, experimentId: string, attemptId?: string, options: Options = {}) {
  const path = researchExperimentEndpoint(projectId, experimentId, "lineage");
  if (attemptId !== undefined && !attemptId.trim()) throw new Error("Select a research attempt or omit it.");
  return read<ResearchLineage>(path + queryString({ attemptId }), options);
}

const codes: ReadonlySet<ResearchErrorCode> = new Set([
  "InvalidRequest", "NotFound", "RevisionConflict", "Archived", "SubmissionConflict", "ResultUnavailable",
  "QueueFull", "WorkerUnavailable", "StorageUnavailable", "IntegrityFailure"
]);

/** Preserve ApiError for shared operator messages and decode only a recognized research refusal. */
export function researchError(error: unknown): ResearchError | null {
  if (!(error instanceof ApiError) || !error.responseBody) return null;
  try {
    const value: Partial<ResearchError> | null = JSON.parse(error.responseBody);
    if (!value?.code || !codes.has(value.code) || typeof value.error !== "string") return null;
    const currentRevision = value.currentRevision ?? null;
    if (currentRevision !== null && (!Number.isSafeInteger(currentRevision) || currentRevision < 1)) return null;
    return { code: value.code, error: value.error, currentRevision };
  } catch {
    return null;
  }
}
