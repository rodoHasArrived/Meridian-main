import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError, ApiResponseFormatError } from "@/lib/api-errors";
import {
  archiveResearchProject, cancelResearchAttempt, createResearchExperiment, createResearchProject,
  getExperimentResult, getResearchAttempt, getResearchExperiment, getResearchLineage, getResearchProject,
  listResearchAttempts, listResearchExperiments, listResearchProjects, researchError, submitResearchAttempt, updateResearchProject
} from "./research-projects.api";

const projects = "/api/workstation/strategy/builder/research-projects";
const projectId = "1".repeat(32);
const experimentId = "2".repeat(32);
const attemptId = "3".repeat(32);
const project = `${projects}/${projectId}`;
const experiment = `${project}/experiments/${experimentId}`;
const attempt = `${experiment}/attempts/${attemptId}`;
const fetcher = vi.fn<typeof fetch>();

describe("scoped Strategy Builder research", () => {
  beforeEach(() => {
    fetcher.mockReset().mockImplementation(async () => Response.json({}));
    vi.stubGlobal("fetch", fetcher);
  });

  afterEach(() => {
    document.cookie = "mdc-csrf=; Max-Age=0; path=/";
    vi.unstubAllGlobals();
  });

  it("pages collections and reads exact references with the original signal and no cache", async () => {
    const options = { signal: new AbortController().signal };
    await listResearchProjects({ offset: 0, limit: 12, includeArchived: true }, options);
    await getResearchProject(projectId, options);
    await getResearchProject(projectId, { ...options, revision: 2 });
    await listResearchExperiments(projectId, { offset: 2 }, options);
    await getResearchExperiment(projectId, experimentId, options);
    await listResearchAttempts(projectId, experimentId, { limit: 20 }, options);
    await getResearchAttempt(projectId, experimentId, attemptId, options);
    await getExperimentResult(projectId, experimentId, attemptId, options);
    await getResearchLineage(projectId, experimentId, undefined, options);
    await getResearchLineage(projectId, experimentId, attemptId, options);

    expect(fetcher.mock.calls.map(([path]) => path)).toEqual([
      projects + "?offset=0&limit=12&includeArchived=true", project, project + "?revision=2", project + "/experiments?offset=2", experiment,
      experiment + "/attempts?limit=20", attempt, attempt + "/result", experiment + "/lineage", experiment + "/lineage?attemptId=" + attemptId
    ]);
    for (const [, init] of fetcher.mock.calls) {
      expect(init).toMatchObject({ cache: "no-store", redirect: "error", signal: options.signal });
    }
  });

  it("uses the shared mutation transport and preserves the submission body on resends", async () => {
    document.cookie = "mdc-csrf=scoped-token; path=/";
    const input = { name: "Weekly dips", definitionIds: ["strategy"] };
    const update = { project: input, expectedRevision: 3, baselineExperimentId: experimentId };
    const branch = {
      expectedProjectRevision: 4, definitionId: "strategy", definitionRevision: "a".repeat(64), parentExperimentId: experimentId,
      parameterOverrides: { threshold: 95 }, assumptions: { from: "2021-03-01", to: "2021-03-19", workingSetId: "sealed" }
    };
    const submission = { submissionId: "7899aa7f-a120-48a8-a855-361a10c204ab", kind: "Backtest" } as const;
    const retry = { ...submission, submissionId: "e5f80354-0830-486d-8f30-00018bef286c", retryOfAttemptId: attemptId };
    const options = { signal: new AbortController().signal };
    await createResearchProject(input, options);
    await updateResearchProject(projectId, update, options);
    await createResearchExperiment(projectId, branch, options);
    await submitResearchAttempt(projectId, experimentId, submission, options);
    await submitResearchAttempt(projectId, experimentId, submission, options);
    await cancelResearchAttempt(projectId, experimentId, attemptId, options);
    await submitResearchAttempt(projectId, experimentId, retry, options);
    await archiveResearchProject(projectId, { expectedRevision: 4 }, options);

    expect(fetcher.mock.calls.map(([path, init]) => [
      path, init?.method, init?.body && JSON.parse(String(init.body))
    ])).toEqual([
      [projects, "POST", input], [project, "PUT", update], [project + "/experiments", "POST", branch],
      [experiment + "/attempts", "POST", submission], [experiment + "/attempts", "POST", submission],
      [attempt + "/cancel", "POST", undefined], [experiment + "/attempts", "POST", retry],
      [project + "/archive", "POST", { expectedRevision: 4 }]
    ]);
    for (const [, init] of fetcher.mock.calls) {
      expect(init?.signal).toBe(options.signal);
      expect(new Headers(init?.headers).get("X-CSRF-Token")).toBe("scoped-token");
    }
  });

  it("preserves the current revision without treating arbitrary HTTP errors as research conflicts", async () => {
    const conflict = { code: "RevisionConflict", error: "Reload the project.", currentRevision: 9 };
    fetcher.mockResolvedValueOnce(Response.json(conflict, { status: 409 }));
    const error = await archiveResearchProject(projectId, { expectedRevision: 3 }).catch((failure: unknown) => failure);
    expect(error).toBeInstanceOf(ApiError);
    expect(researchError(error)).toEqual(conflict);
    for (const body of ["bad json", '{"code":"Unknown","error":"bad"}', '{"code":"Archived","error":1}']) {
      expect(researchError(new ApiError({ path: projects, status: 409, responseBody: body }))).toBeNull();
    }
  });

  it("refuses partial, empty and development responses and propagates network cancellation", async () => {
    fetcher.mockResolvedValueOnce(Response.json({}, { status: 206 }))
      .mockResolvedValueOnce(Response.json(null))
      .mockResolvedValueOnce(Response.json({}, { headers: { "x-meridian-dev-fixture": "true" } }))
      .mockRejectedValueOnce(new DOMException("Cancelled", "AbortError"));
    for (let i = 0; i < 3; i++) {
      await expect(getExperimentResult(projectId, experimentId, attemptId)).rejects.toBeInstanceOf(ApiResponseFormatError);
    }
    await expect(listResearchProjects()).rejects.toMatchObject({ name: "AbortError" });
  });

  it("rejects invalid references before they can fall back to a current revision or configuration", () => {
    expect(() => getResearchProject("..")).toThrow();
    for (const revision of [0, -1, 1.5, Number.NaN, Number.POSITIVE_INFINITY]) {
      expect(() => getResearchProject(projectId, { revision })).toThrow();
    }
    expect(() => getResearchAttempt(projectId, "other/path", attemptId)).toThrow();
    expect(() => getResearchLineage(projectId, experimentId, " ")).toThrow();
    expect(fetcher).not.toHaveBeenCalled();
  });
});
