import { type ReactNode } from "react";
import { act, renderHook, waitFor } from "@testing-library/react";
import { MemoryRouter, useNavigate } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as projects from "@/lib/api/research-projects.api";
import * as builder from "@/lib/api/strategy-builder.api";
import { ApiError } from "@/lib/api-errors";
import { createBlankDefinition } from "@/screens/strategy-builder-screen.view-model";
import type {
  ResearchAttempt, ResearchExperiment, ResearchHistoricalResult, ResearchProject, StrategyBuilderResearchFile,
  StrategyBuilderSavedDefinition
} from "@/types";
import { createResearchEdits, useResearchEdits } from "./edits";
import { useCommand } from "./command";
import { WorkspaceLocation } from "./shell";
import { useBuilderData } from "./builder-data";
import { activity, latestActivity, observed } from "./activity";
import { recordingLimit } from "./builder-actions";
import { builderRow } from "./library-model";
import { useAttemptData } from "./attempt-data";
import { runtime, type RetainedRun } from "./catalog";

const page = <T,>(items: T[]) => ({ offset: 0, nextOffset: null, items });
const desk = createResearchEdits("desk");
const project = { projectId: "P", revision: 3, definitionIds: ["A"] } as ResearchProject;
const experiment = {
  experimentId: "E", projectId: "P", projectRevision: 2, definitionId: "A", definitionRevision: "V"
} as ResearchExperiment;
const attempt = { attemptId: "H", projectId: "P", experimentId: "E", status: "Completed", resultId: "result" } as ResearchAttempt;
const file = {
  definitionId: "A", currentRevision: "V", evidence: [],
  thesisHistory: ["earlier", "latest"].map(rationale => ({ definitionRevision: "V", thesis: { rationale } }))
} as unknown as StrategyBuilderResearchFile;

function mockDefinition() {
  vi.spyOn(builder, "getStrategyBuilderDefinition").mockResolvedValue({ definitionId: "A", revision: "V" } as StrategyBuilderSavedDefinition);
  vi.spyOn(builder, "getStrategyBuilderResearch").mockResolvedValue(file);
  vi.spyOn(projects, "listResearchProjects").mockResolvedValue(page([project]));
  vi.spyOn(projects, "listResearchExperiments").mockResolvedValue(page([]));
}

afterEach(() => vi.restoreAllMocks());

describe("research identity", () => {
  it("reads the latest thesis for the selected revision and refuses a missing experiment", async () => {
    mockDefinition();
    const { result } = renderHook(() => useBuilderData("A", new URLSearchParams("projectId=P&experimentId=E&workspace=backtest"), desk));
    expect(result.current.waiting).toBe(true);
    await waitFor(() => expect(result.current.invalid).toMatch(/Experiment not found/));
    expect(result.current.thesis?.rationale).toBe("latest");
  });

  it("surfaces the failed experiment read and retries that source", async () => {
    mockDefinition();
    vi.mocked(projects.listResearchExperiments).mockRejectedValueOnce(new ApiError({ path: "/research", status: 403 }));
    const { result } = renderHook(() => useBuilderData("A", new URLSearchParams("projectId=P&experimentId=E"), desk));
    await waitFor(() => expect(result.current.failed?.error).toMatch(/Access denied/));
    act(() => result.current.failed?.refresh());
    await waitFor(() => expect(result.current.invalid).toMatch(/Experiment not found/));
    expect(projects.listResearchExperiments).toHaveBeenCalledTimes(2);
    expect(builder.getStrategyBuilderDefinition).toHaveBeenCalledTimes(1);
  });

  it("allows an archive only when deletion is confirmed and evidence belongs to that ID", async () => {
    mockDefinition();
    vi.mocked(builder.getStrategyBuilderDefinition).mockRejectedValue(new ApiError({ path: "/definition", status: 404 }));
    vi.mocked(builder.getStrategyBuilderResearch).mockResolvedValue({ ...file, currentRevision: null });
    const { result } = renderHook(() => useBuilderData("A", new URLSearchParams("revision=V"), desk));
    await waitFor(() => expect(result.current.retired).toBe(true));
    expect(result.current.current).toBe(false);
    expect(result.current.invalid).toBeNull();
  });

  it("checks for a completed output only once while the selected evidence reloads", async () => {
    mockDefinition();
    vi.mocked(projects.listResearchExperiments).mockResolvedValue(page([experiment]));
    vi.spyOn(projects, "getResearchProject").mockResolvedValue({ ...project, revision: 2 });
    vi.spyOn(projects, "listResearchAttempts").mockResolvedValue(page([attempt]));
    vi.spyOn(projects, "getResearchAttempt").mockResolvedValue({ ...attempt, kind: "RecordBacktest", evidenceId: "pending-output" });
    vi.spyOn(projects, "getExperimentResult").mockResolvedValue(attempt as unknown as ResearchHistoricalResult);
    const { result, rerender } = renderHook(() => useBuilderData("A", new URLSearchParams("projectId=P&experimentId=E&attemptId=H"), desk));
    await waitFor(() => expect(builder.getStrategyBuilderResearch).toHaveBeenCalledTimes(2));
    rerender();
    await waitFor(() => expect(result.current.research.loading).toBe(false));
    expect(builder.getStrategyBuilderResearch).toHaveBeenCalledTimes(2);
  });

  it("keeps edits in the current shell and isolates projects, configuration revisions and operators", () => {
    const session = createResearchEdits("first");
    const scoped = renderHook(({ store, revision, projectId }) => useResearchEdits(store, "A", projectId, revision),
      { initialProps: { store: session, revision: "V", projectId: "P" } });
    act(() => {
      scoped.result.current.edit({ name: "idea", hypothesis: "private", tags: "" });
      scoped.result.current.configure({ cash: "42", overrides: { days: "5" }, fees: {
        commissionMinimum: "0", commissionPerShare: "1", maxParticipationRate: "0.1", slippageBasisPoints: "2"
      } });
    });
    scoped.rerender({ store: session, revision: "W", projectId: "P" });
    expect(scoped.result.current.draft?.name).toBe("idea");
    expect(scoped.result.current.configuration).toBeUndefined();
    scoped.rerender({ store: session, revision: "V", projectId: "Other" });
    expect(scoped.result.current.draft).toBeUndefined();
    scoped.rerender({ store: createResearchEdits("second"), revision: "V", projectId: "P" });
    expect(scoped.result.current.draft).toBeUndefined();
    scoped.unmount();
    const reopened = renderHook(() => useResearchEdits(session, "A", "P", "V"));
    expect(reopened.result.current.draft?.hypothesis).toBe("private");
    expect(reopened.result.current.configuration?.cash).toBe("42");
  });

  it("uses a matching observed result for freshness, even with a later failed attempt", async () => {
    const { signal } = new AbortController();
    const date = "2026-01-01T12:00:00Z";
    const finished = { ...attempt, kind: "Backtest", submittedAt: date };
    const failure = { ...attempt, attemptId: "failed", resultId: null, status: "Failed", submittedAt: "2026-01-02T12:00:00Z", failure: "No inputs" };
    vi.spyOn(projects, "listResearchAttempts")
      .mockResolvedValueOnce({ offset: 0, nextOffset: 1, items: [failure as ResearchAttempt] })
      .mockResolvedValueOnce({ offset: 1, nextOffset: null, items: [finished as ResearchAttempt] });
    const snapshot = {
      ...experiment, createdAt: date, dataset: { workingSetId: "US" },
      assumptions: { from: "2025-01-01", to: "2026-01-01", benchmarkSymbol: "SPY", dataReceivedThroughUtc: "2035-01-01T12:00:00Z" }
    } as ResearchExperiment;
    const entry = builderRow({ definitionId: "A", revision: "V", updatedAt: date, description: "", symbols: [], name: "Pair" }, [], undefined, [snapshot]);
    expect(entry.freshness).toBe("Unknown");
    const current = await activity(snapshot, signal);
    const { row, selected } = latestActivity(entry, [current!]);
    expect(row).toMatchObject({
      activity: failure.submittedAt, backtest: date, blockers: "No inputs",
      result: { attemptId: "H", dataset: "US", researchFrom: "2025-01-01", benchmark: "SPY" },
      review: { attemptId: "failed", dataset: "US", researchTo: "2026-01-01" }
    });
    expect(latestActivity({ ...entry, revision: "different" }, [current!]).selected).toBeUndefined();
    vi.spyOn(projects, "getExperimentResult").mockResolvedValue({
      ...attempt, warnings: [], dataReceivedThroughUtc: date, dataset: { findings: [] },
      backtest: { dataQualityWarnings: [], biasWarnings: [{ severity: "Warning", title: "Survivorship", detail: "Check the index" }] }
    } as unknown as ResearchHistoricalResult);
    await expect(observed(selected!, signal)).resolves.toEqual({ freshness: date, warnings: ["Warning · Survivorship · Check the index"] });
    expect(projects.listResearchAttempts).toHaveBeenCalledTimes(2);
  });

  it("recovers an unacknowledged submission across tools only for the same operator and experiment", async () => {
    const session = createResearchEdits("owner");
    const request = { submissionId: "first", kind: "RecordBacktest" } as const;
    const list = vi.spyOn(projects, "listResearchAttempts").mockResolvedValue(page([]));
    const original = renderHook(() => useAttemptData(experiment, null, session));
    await waitFor(() => expect(original.result.current.list.data).toEqual([]));
    act(() => original.result.current.rememberIntent(request));
    original.unmount();
    const reopened = renderHook(({ owner, current }) => useAttemptData(current, null, owner),
      { initialProps: { owner: session, current: experiment } });
    await waitFor(() => expect(reopened.result.current.uncertain).toEqual(request));
    reopened.rerender({ owner: session, current: { ...experiment, experimentId: "other" } });
    expect(reopened.result.current.uncertain).toBeUndefined();
    reopened.rerender({ owner: createResearchEdits("other"), current: experiment });
    expect(reopened.result.current.uncertain).toBeUndefined();
    list.mockResolvedValue(page([{ ...attempt, ...request }]));
    vi.spyOn(projects, "getResearchAttempt").mockResolvedValue({ ...attempt, ...request, status: "Failed", resultId: null });
    const acknowledged = renderHook(() => useAttemptData(experiment, null, session));
    await waitFor(() => expect(acknowledged.result.current.selected).toBe("H"));
    expect(acknowledged.result.current.uncertain).toBeUndefined();
  });

  it("rejects a returned result for a different attempt", async () => {
    vi.spyOn(projects, "listResearchAttempts").mockResolvedValue(page([attempt]));
    vi.spyOn(projects, "getResearchAttempt").mockResolvedValue(attempt);
    vi.spyOn(projects, "getExperimentResult").mockResolvedValue({ ...attempt, attemptId: "other" } as unknown as ResearchHistoricalResult);
    const { result } = renderHook(() => useAttemptData(experiment, "H", desk));
    await waitFor(() => expect(result.current.result.error).toMatch(/does not match/));
    expect(result.current.result.data).toBeUndefined();
  });

  it("never loads metrics for failed attempts and tracks active siblings", async () => {
    const failed = { ...attempt, status: "Failed" } as ResearchAttempt;
    const active = { ...attempt, attemptId: "other", status: "Running" } as ResearchAttempt;
    vi.spyOn(projects, "listResearchAttempts").mockResolvedValue(page([failed, active]));
    vi.spyOn(projects, "getResearchAttempt").mockResolvedValue(failed);
    const resultRead = vi.spyOn(projects, "getExperimentResult");
    const { result } = renderHook(() => useAttemptData(experiment, "H", desk));
    await waitFor(() => expect(result.current.receipt.data?.status).toBe("Failed"));
    expect(result.current.otherActive?.attemptId).toBe("other");
    expect(resultRead).not.toHaveBeenCalled();
  });

  it("detaches a late write when switching selections and permits a fresh intent after Back", async () => {
    const wrapper = ({ children }: { children: ReactNode }) => <MemoryRouter><WorkspaceLocation>{children}</WorkspaceLocation></MemoryRouter>;
    const { result } = renderHook(() => ({ command: useCommand("P"), navigate: useNavigate() }), { wrapper });
    const accept = vi.fn();
    let finish!: () => void;
    const delayed = vi.fn(() => new Promise<void>(resolve => { finish = resolve; }));
    act(() => {
      void result.current.command.run(delayed, accept);
      void result.current.command.run(delayed, accept);
    });
    expect(delayed).toHaveBeenCalledTimes(1);
    expect(result.current.command.pending).toBe(true);
    await act(async () => { await result.current.navigate("?experimentId=E"); });
    await act(async () => { await result.current.navigate(-1); });
    await act(async () => finish());
    expect(accept).not.toHaveBeenCalled();
    expect(result.current.command.pending).toBe(false);
    await act(async () => result.current.command.run(async () => "new", accept));
    expect(accept).toHaveBeenCalledWith("new");
  });

  it("owns an acknowledgement by the browser entry at submission, including an immediate return to the form", async () => {
    const wrapper = ({ children }: { children: ReactNode }) => <MemoryRouter><WorkspaceLocation>{children}</WorkspaceLocation></MemoryRouter>;
    const original = window.history.state;
    const url = window.location.href;
    const { result } = renderHook(() => useCommand("P"), { wrapper });
    const accept = vi.fn();
    try {
      // BrowserRouter can still expose the prior key for the same visible form.
      window.history.replaceState({ key: "back-at-form" }, "", "/");
      await act(async () => result.current.run(async () => "created", accept));
      expect(accept).toHaveBeenCalledWith("created");
      expect(result.current.pending).toBe(false);
      // If history actually moves after submission, the response cannot navigate.
      await act(async () => result.current.run(async () => {
        window.history.replaceState({ key: "other" }, "", "/?projectId=other");
        return "detached";
      }, accept));
      expect(accept).toHaveBeenCalledTimes(1);
      expect(result.current.pending).toBe(false);
      const send = vi.fn();
      await act(async () => result.current.run(send, accept));
      expect(send).not.toHaveBeenCalled();
    } finally {
      window.history.replaceState(original, "", url);
    }
  });

  it("offers recording only for matching saved inputs, apart from ordinary experiment attempts", () => {
    const snapshot: ResearchExperiment = {
      ...experiment, parameters: { threshold: 0 }, assumptions: { from: "2025-01-01", to: "2026-01-01", benchmarkSymbol: null }
    };
    const saved: StrategyBuilderSavedDefinition = {
      definitionId: "A", revision: "V", updatedBy: "Desk", updatedAt: "2026-01-01T12:00:00Z",
      definition: { ...createBlankDefinition(), parameters: { threshold: 0 } }
    };
    expect(recordingLimit(snapshot, saved, false)).toBeUndefined();
    expect(recordingLimit(snapshot, saved, true)).toMatch(/edits/);
    expect(recordingLimit(snapshot, { ...saved, revision: "W" }, false)).toMatch(/current/);
    expect(recordingLimit({ ...snapshot, parameters: { threshold: 1 } }, saved, false)).toMatch(/parameter/);
    expect(recordingLimit({ ...snapshot, assumptions: { ...snapshot.assumptions, benchmarkSymbol: "INDEX" } }, saved, false)).toMatch(/benchmark/);
  });

  it("does not translate an open run into active paper or live trading", () => {
    expect(runtime({ mode: "Paper", status: "Running" } as RetainedRun)).toMatch(/unverified/);
    expect(runtime({ mode: "Live", status: "Running", liveStatus: { isSessionActive: false } } as RetainedRun)).toMatch(/inactive/);
  });
});
