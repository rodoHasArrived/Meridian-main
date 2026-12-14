import { renderHook, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getStrategyRuns } from "@/lib/api";
import { ApiError } from "@/lib/api-errors";
import type { StrategyRunSummaryApiRecord } from "@/types";
import {
  buildDesignerRetainedRunsViewModel,
  DESIGNER_RETAINED_RUN_LIMIT,
  useDesignerRetainedRuns
} from "./strategy-designer-retained-runs";

vi.mock("@/lib/api", () => ({ getStrategyRuns: vi.fn() }));

const accountA = "da6b82e6-2dd9-4733-8e77-a079e25be637";
const accountB = "8b5a0f81-ce89-46fa-b67d-33a50f7a6e92";

function summary(runId: string, overrides: Partial<StrategyRunSummaryApiRecord> = {}): StrategyRunSummaryApiRecord {
  return {
    runId, strategyId: "design-1", strategyName: "Design", mode: "Backtest", engine: "MeridianNative",
    status: "Completed", startedAt: "2024-02-01T14:00:00Z", completedAt: null, datasetReference: null,
    feedReference: "strategy-designer:v1", portfolioId: null, ledgerReference: null, netPnl: -250.5,
    totalReturn: -0.0025, finalEquity: 99749.5, fillCount: 3, lastUpdatedAt: "2024-02-01T14:00:00Z",
    parameters: { designerDocumentId: "doc", workstationTenantId: "tenant", workstationCompanyId: "company" },
    ...overrides
  };
}

beforeEach(() => {
  vi.clearAllMocks();
});

describe("buildDesignerRetainedRunsViewModel", () => {
  it("asks for a saved revision before any run can be listed", () => {
    const vm = buildDesignerRetainedRunsViewModel({ kind: "unsaved" });
    expect(vm.canRefresh).toBe(false);
    expect(vm.rows).toEqual([]);
    expect(vm.emptyText).toContain("no saved revision");
  });

  it("distinguishes refusal, unavailability and a failed read", () => {
    expect(buildDesignerRetainedRunsViewModel({ kind: "denied" }).alertText)
      .toBe("You do not have permission to read retained strategy runs.");
    expect(buildDesignerRetainedRunsViewModel({ kind: "unavailable", detail: "Strategy run service is not registered." }))
      .toMatchObject({ description: "Strategy run history is not available on this host.", alertText: "Strategy run service is not registered." });
    expect(buildDesignerRetainedRunsViewModel({ kind: "error", detail: "Network down" }))
      .toMatchObject({ alertText: "Network down", canRefresh: true });
  });

  it("reports an empty history as a next step, not as a failure", () => {
    const vm = buildDesignerRetainedRunsViewModel({ kind: "ready", runs: [] });
    expect(vm.alertText).toBeNull();
    expect(vm.description).toBe("No backtest has been retained for this design yet.");
    expect(vm.emptyText).toContain("Run a backtest proof");
  });

  it("presents returns, P&L without an assumed currency, version, provenance and account context", () => {
    const vm = buildDesignerRetainedRunsViewModel({
      kind: "ready",
      runs: [
        summary("run-a", { fundAccountId: accountA, dataProvenanceToken: "simulated", strategyVersionSha256: "0123456789abcdef0123" }),
        summary("run-b", { fundAccountId: accountB, strategyVersionSha256: null, totalReturn: null, status: "Failed" })
      ]
    }, { latestRunId: "run-a", fundAccountId: accountA.toUpperCase() });

    expect(vm.description).toBe("2 retained backtests, newest first.");
    const [first, second] = vm.rows;
    expect(first).toMatchObject({
      totalReturnText: "-0.25%",
      versionText: "0123456789ab",
      versionTitle: "0123456789abcdef0123",
      simulated: true,
      otherAccount: false,
      isLatest: true,
      statusTone: "success"
    });
    expect(first.netPnlText).not.toContain("$");
    expect(first.netPnlText).toContain("250.50");
    expect(first.evidenceHref).toContain("subjectId=run-a");
    expect(second).toMatchObject({
      versionText: "Version unrecorded",
      otherAccount: true,
      isLatest: false,
      statusTone: "danger"
    });
    expect(second.totalReturnText).not.toBe("-0.25%");
  });

  it("shows the newest runs first and every run on request", () => {
    const total = DESIGNER_RETAINED_RUN_LIMIT + 3;
    const runs = Array.from({ length: total }, (_, index) => summary(`run-${index}`));
    const capped = buildDesignerRetainedRunsViewModel({ kind: "ready", runs });
    expect(capped.rows).toHaveLength(DESIGNER_RETAINED_RUN_LIMIT);
    expect(capped.overflowText).toBe(`Showing the ${DESIGNER_RETAINED_RUN_LIMIT} newest of ${total}.`);
    expect(capped.showAllLabel).toBe(`Show all ${total} runs`);

    const all = buildDesignerRetainedRunsViewModel({ kind: "ready", runs }, { showAll: true });
    expect(all.rows).toHaveLength(total);
    expect(all.overflowText).toBeNull();
    expect(all.showAllLabel).toBe(`Show the ${DESIGNER_RETAINED_RUN_LIMIT} newest`);
  });

  it("offers comparison only once two runs exist and links two selected runs to the comparison view", () => {
    expect(buildDesignerRetainedRunsViewModel({ kind: "ready", runs: [summary("only")] }).comparison).toBeNull();

    const runs = [
      summary("run-a", { strategyVersionSha256: "version-1" }),
      summary("run-b", { strategyVersionSha256: "version-2" }),
      summary("run-c", { strategyVersionSha256: "version-2" })
    ];
    const none = buildDesignerRetainedRunsViewModel({ kind: "ready", runs });
    expect(none.comparison).toMatchObject({ selectedCount: 0, href: null, summary: "Select two to 4 runs to compare them side by side." });

    const one = buildDesignerRetainedRunsViewModel({ kind: "ready", runs }, { selectedRunIds: ["run-a", "gone-after-refresh"] });
    expect(one.comparison).toMatchObject({ selectedCount: 1, href: null, summary: "Select at least one more run to compare." });

    const two = buildDesignerRetainedRunsViewModel({ kind: "ready", runs }, { selectedRunIds: ["run-a", "run-b"] });
    expect(two.comparison?.href).toBe("/strategy/promotions?compare=run-a%2Crun-b");
    expect(two.comparison?.summary).toBe("2 runs selected. They ran 2 different strategy versions.");
    expect(two.rows.find((row) => row.runId === "run-a")?.selectedForComparison).toBe(true);

    const same = buildDesignerRetainedRunsViewModel({ kind: "ready", runs }, { selectedRunIds: ["run-b", "run-c"] });
    expect(same.comparison?.summary).toBe("2 runs selected. They ran the same strategy version.");
  });

  it("refuses a fifth run once the comparison is full", () => {
    const runs = Array.from({ length: 5 }, (_, index) => summary(`run-${index}`));
    const vm = buildDesignerRetainedRunsViewModel({ kind: "ready", runs }, { selectedRunIds: ["run-0", "run-1", "run-2", "run-3"] });
    expect(vm.rows.find((row) => row.runId === "run-4")?.selectDisabled).toBe(true);
    expect(vm.rows.find((row) => row.runId === "run-0")?.selectDisabled).toBe(false);
  });
});

describe("useDesignerRetainedRuns", () => {
  it("does not read run history for an unsaved design", () => {
    const { result } = renderHook(() => useDesignerRetainedRuns(null, null, null));
    expect(result.current.state).toEqual({ kind: "unsaved" });
    expect(getStrategyRuns).not.toHaveBeenCalled();
  });

  it("reads backtests for the design, drops rows for other designs and sorts newest first", async () => {
    vi.mocked(getStrategyRuns).mockResolvedValue([
      summary("old", { startedAt: "2024-01-01T00:00:00Z" }),
      summary("foreign", { strategyId: "design-2" }),
      summary("new", { startedAt: "2024-03-01T00:00:00Z" })
    ]);
    const { result } = renderHook(() => useDesignerRetainedRuns("design-1", null, "doc"));

    await waitFor(() => expect(result.current.state.kind).toBe("ready"));
    expect(getStrategyRuns).toHaveBeenCalledWith("design-1", "backtest", expect.objectContaining({ signal: expect.any(AbortSignal) }));
    const state = result.current.state;
    expect(state.kind === "ready" ? state.runs.map((run) => run.runId) : []).toEqual(["new", "old"]);
  });

  it("rejects a malformed response or a live run instead of presenting a backtest history", async () => {
    vi.mocked(getStrategyRuns).mockResolvedValueOnce(null as unknown as StrategyRunSummaryApiRecord[])
      .mockResolvedValueOnce([summary("wrong-mode", { mode: "Live" })]);
    const malformed = renderHook(() => useDesignerRetainedRuns("design-1", null, "doc"));
    await waitFor(() => expect(malformed.result.current.state.kind).toBe("error"));
    const live = renderHook(() => useDesignerRetainedRuns("design-1", null, "doc"));
    await waitFor(() => expect(live.result.current.state.kind).toBe("error"));
  });

  it("never renders the old design's rows under the next document id", async () => {
    vi.mocked(getStrategyRuns).mockResolvedValueOnce([summary("old")]).mockResolvedValueOnce([]);
    const observed: string[] = [];
    const hook = renderHook((id: string) => {
      const { state } = useDesignerRetainedRuns(id, null, "doc");
      if (state.kind === "ready") observed.push(id + "/" + state.runs.map((run) => run.runId).join(","));
      return state;
    }, { initialProps: "design-1" });
    await waitFor(() => expect(hook.result.current.kind).toBe("ready"));
    hook.rerender("design-2");
    await waitFor(() => expect(observed).toContain("design-2/"));
    expect(observed).not.toContain("design-2/old");
  });

  it("never guesses a strategy id or presents unscoped evidence as a saved design run", async () => {
    const missing = renderHook(() => useDesignerRetainedRuns(null, null, "doc"));
    expect(missing.result.current.state.kind).toBe("unavailable");
    expect(getStrategyRuns).not.toHaveBeenCalled();
    vi.mocked(getStrategyRuns).mockResolvedValueOnce([summary("legacy", { parameters: null })]);
    const unverified = renderHook(() => useDesignerRetainedRuns("design-1", null, "doc"));
    await waitFor(() => expect(unverified.result.current.state.kind).toBe("error"));
  });

  it("maps a 403 to a permission state and a 501 to unavailability", async () => {
    vi.mocked(getStrategyRuns).mockRejectedValueOnce(new ApiError({ path: "/api/strategies/design-1/runs", status: 403 }));
    const denied = renderHook(() => useDesignerRetainedRuns("design-1", null, "doc"));
    await waitFor(() => expect(denied.result.current.state).toEqual({ kind: "denied" }));

    vi.mocked(getStrategyRuns).mockRejectedValueOnce(new ApiError({ path: "/api/strategies/design-1/runs", status: 501, detail: "Strategy run service is not registered." }));
    const unavailable = renderHook(() => useDesignerRetainedRuns("design-1", null, "doc"));
    await waitFor(() => expect(unavailable.result.current.state.kind).toBe("unavailable"));
  });

  it("reloads when a new run is retained and ignores a response for a design that is no longer open", async () => {
    let resolveFirst!: (value: StrategyRunSummaryApiRecord[]) => void;
    vi.mocked(getStrategyRuns)
      .mockImplementationOnce(() => new Promise((resolve) => { resolveFirst = resolve; }))
      .mockResolvedValue([summary("design-2-run", { strategyId: "design-2" })]);
    const { result, rerender } = renderHook(
      ({ id, key }: { id: string; key: string | null }) => useDesignerRetainedRuns(id, key, "doc"),
      { initialProps: { id: "design-1", key: null as string | null } }
    );

    rerender({ id: "design-2", key: null });
    resolveFirst([summary("stale-design-1-run")]);
    await waitFor(() => expect(result.current.state.kind).toBe("ready"));
    const state = result.current.state;
    expect(state.kind === "ready" ? state.runs.map((run) => run.runId) : []).toEqual(["design-2-run"]);

    const calls = vi.mocked(getStrategyRuns).mock.calls.length;
    rerender({ id: "design-2", key: "new-run" });
    await waitFor(() => expect(vi.mocked(getStrategyRuns).mock.calls.length).toBe(calls + 1));
  });
});
