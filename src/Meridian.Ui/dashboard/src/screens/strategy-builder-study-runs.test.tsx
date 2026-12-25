import { act, cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter, useLocation } from "react-router-dom";
import {
  cancelStrategyBuilderStudyRun,
  getStrategyBuilderStudyRun,
  getStrategyBuilderStudyRunResult,
  getStrategyBuilderStudyRuns,
  startStrategyBuilderStudyRun
} from "@/lib/api/strategy-builder-study-runs.api";
import { ApiError } from "@/lib/api-errors";
import type { StrategyBuilderWalkForwardRequest, StrategyBuilderWalkForwardResponse } from "@/types";
import type { StrategyBuilderStudyRunSummary } from "@/types/strategy-builder-study-runs.types";
import { BACKGROUND_NOT_ACCEPTING, BACKGROUND_RESULT_NOTICE } from "./strategy-builder-screen.copy";
import { BackgroundStartButton, StrategyBuilderStudyRunsPanel } from "./strategy-builder-study-runs";
import { useStrategyBuilderStudyRuns } from "./strategy-builder-study-runs.state";

vi.mock("@/lib/api/strategy-builder-study-runs.api", () => ({
  cancelStrategyBuilderStudyRun: vi.fn(),
  getStrategyBuilderStudyRun: vi.fn(),
  getStrategyBuilderStudyRunResult: vi.fn(),
  getStrategyBuilderStudyRuns: vi.fn(),
  startStrategyBuilderStudyRun: vi.fn()
}));

const ID = "0f8fad5bd9cb469fa16570867728950e";

const request = {
  backtest: { definition: { name: "Weekly dip" }, from: "2024-01-01", to: "2024-12-31", initialCash: 100000, slippageBasisPoints: 5 },
  parameters: [{ name: "threshold", values: [70, 95] }],
  trainingDays: 90, testDays: 30, stepDays: 0, anchoredTraining: false, objective: "NetPnl"
} as unknown as StrategyBuilderWalkForwardRequest;

const result: StrategyBuilderWalkForwardResponse = {
  validation: { isRunnable: true, diagnostics: [] }, objective: "NetPnl",
  windows: [{ index: 0, trainFrom: "2024-01-01", trainTo: "2024-03-30", testFrom: "2024-03-31", testTo: "2024-04-29", trainRunsFailed: 0, error: "No bars." }],
  outOfSampleClosedTrades: 0
};

function run(patch: Partial<StrategyBuilderStudyRunSummary> = {}): StrategyBuilderStudyRunSummary {
  return {
    runId: ID, status: "Running", definitionName: "Weekly dip", from: "2024-01-01", to: "2024-12-31", objective: "NetPnl",
    submittedBy: "researcher", submittedAt: "2026-01-05T10:00:00Z", windows: 12, backtestsPlanned: 360,
    startedAt: "2026-01-05T10:01:00Z", finishedAt: null, interruptionNoticedAt: null, cancelRequestedAt: null, cancelRequestedBy: null,
    message: null, progress: { windowsCompleted: 3, windows: 12, backtestsFinished: 87, backtestsPlanned: 360 }, waitsForOwnStudy: false, ...patch
  };
}

const list = (...runs: StrategyBuilderStudyRunSummary[]) => ({ runs, unreadable: 0, acceptingRuns: true });

function Harness() {
  const runs = useStrategyBuilderStudyRuns();
  return (
    <>
      <BackgroundStartButton runs={runs} blocker={null} prepare={() => request} />
      <StrategyBuilderStudyRunsPanel runs={runs} />
      <output aria-label="address">{useLocation().search}</output>
    </>
  );
}

function open(address = "/strategy/builder?definitionId=dip") {
  return render(<MemoryRouter initialEntries={[address]}><Harness /></MemoryRouter>);
}

const row = (id = ID) => screen.findByTestId(`study-run-${id}`);

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getStrategyBuilderStudyRuns).mockResolvedValue(list());
  vi.mocked(getStrategyBuilderStudyRun).mockResolvedValue({ run: run({ status: "Completed" }), request });
  vi.mocked(getStrategyBuilderStudyRunResult).mockResolvedValue(result);
});
afterEach(() => vi.useRealTimers());

describe("Background walk-forward studies", () => {
  it("shows progress after leaving and returning, then the result, without a page action", async () => {
    vi.mocked(getStrategyBuilderStudyRuns).mockResolvedValue(list(run()));
    open();
    expect(await row()).toHaveTextContent("Window 4 of 12 · 87 of up to 360 backtests");
    cleanup();

    vi.useFakeTimers({ shouldAdvanceTime: true });
    open();
    expect(await row()).toHaveTextContent("Window 4 of 12");
    vi.mocked(getStrategyBuilderStudyRuns).mockResolvedValue(list(run({ status: "Completed", progress: null, finishedAt: "2026-01-05T11:00:00Z" })));
    await act(() => vi.advanceTimersByTimeAsync(2_100));
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
    await user.click(await screen.findByRole("button", { name: /^Open result/ }));

    expect(await screen.findByTestId("strategy-builder-walk-forward-results")).toBeInTheDocument();
    expect(screen.getByLabelText("address")).toHaveTextContent(`?definitionId=dip&studyRun=${ID}`);
    const opened = within(screen.getByRole("region", { name: "Opened background study" }));
    expect(opened.getByText(BACKGROUND_RESULT_NOTICE)).toBeInTheDocument();
    expect(opened.getByText(/Varied: threshold \(70, 95\)/)).toHaveTextContent("Training 90 days, test 30 days, step 30 days");
    expect(opened.queryByRole("button", { name: /apply/i })).not.toBeInTheDocument();
  });

  it("opens the study the address names after a reload, even when the list has dropped it", async () => {
    const { container } = open(`/strategy/builder?studyRun=${ID}`);
    expect(await screen.findByTestId("strategy-builder-walk-forward-results")).toBeInTheDocument();
    expect(getStrategyBuilderStudyRunResult).toHaveBeenCalledTimes(1);
    expect((await axe(container)).violations).toEqual([]);
    await userEvent.setup().click(screen.getByRole("button", { name: "Close" }));
    expect(screen.getByLabelText("address")).toBeEmptyDOMElement();
  });

  it("words what is not known instead of showing zero", async () => {
    vi.mocked(getStrategyBuilderStudyRuns).mockResolvedValue({ runs: [
      run({ progress: null }),
      run({ runId: "a".repeat(32), status: "Queued", startedAt: null, progress: null }),
      run({ runId: "b".repeat(32), status: "Queued", startedAt: null, progress: null, waitsForOwnStudy: true })
    ], unreadable: 2, acceptingRuns: false });
    open();
    expect(await row()).toHaveTextContent("Running. Progress is not known yet.");
    expect(await row()).not.toHaveTextContent(/\b0\b/);
    expect(await row("a".repeat(32))).toHaveTextContent("Waiting to start");
    expect(await row("a".repeat(32))).not.toHaveTextContent("earlier study");
    expect(await row("a".repeat(32))).toHaveTextContent("Stored bars are read when it starts, not when it was submitted.");
    expect(await row("b".repeat(32))).toHaveTextContent("Waiting for an earlier study");
    expect(screen.getByText("2 study records could not be read.")).toBeInTheDocument();
    expect(screen.getByText(BACKGROUND_NOT_ACCEPTING, { selector: "p" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Run in background" })).toBeDisabled();
  });

  it("says a study was interrupted, with no finish time and no result to open", async () => {
    vi.mocked(getStrategyBuilderStudyRuns).mockResolvedValue(list(run({ status: "Interrupted", progress: null, interruptionNoticedAt: "2026-01-06T09:00:00Z" })));
    open();
    expect(await row()).toHaveTextContent("The host stopped while this study was running. No result was kept.");
    expect(await row()).not.toHaveTextContent(/Finished|Jan 6/);
    expect(screen.queryByRole("button", { name: /^Open result/ })).not.toBeInTheDocument();
  });

  it("never calls an unread list empty, and keeps the last good list marked", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    vi.mocked(getStrategyBuilderStudyRuns).mockRejectedValue(new ApiError({ path: "/x", status: 500 }));
    open();
    expect(await screen.findByText("Background studies could not be loaded")).toBeInTheDocument();
    expect(screen.queryByText("No background studies yet.")).not.toBeInTheDocument();
    cleanup();

    vi.mocked(getStrategyBuilderStudyRuns).mockResolvedValueOnce(list(run()));
    open();
    await row();
    await act(() => vi.advanceTimersByTimeAsync(2_100));
    expect(await screen.findByText(/may be out of date/)).toBeInTheDocument();
    expect(await row()).toHaveTextContent("Window 4 of 12");
  });

  it("resends the same identifier after a lost response, and a new one for the next study", async () => {
    const user = userEvent.setup();
    vi.mocked(startStrategyBuilderStudyRun).mockRejectedValueOnce(new TypeError("Failed to fetch"))
      .mockResolvedValue(run({ status: "Queued", startedAt: null, progress: null }));
    open();
    expect(await screen.findByText("No background studies yet.")).toBeInTheDocument();
    const start = screen.getByRole("button", { name: "Run in background" });
    await user.click(start);
    expect(await screen.findByText(/whether the study started is not known/)).toBeInTheDocument();
    await user.click(start);
    expect(await row()).toHaveTextContent("Waiting to start");
    await user.click(start);
    await waitFor(() => expect(startStrategyBuilderStudyRun).toHaveBeenCalledTimes(3));

    const ids = vi.mocked(startStrategyBuilderStudyRun).mock.calls.map(([id]) => id);
    expect(ids[1]).toBe(ids[0]);
    expect(ids[2]).not.toBe(ids[0]);
    expect(vi.mocked(startStrategyBuilderStudyRun).mock.calls[0][1]).toBe(request);
  });

  it("starts an interrupted study again as a new run with the stored request, and keeps the old row", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderStudyRuns).mockResolvedValue(list(run({ status: "Interrupted", progress: null })));
    vi.mocked(startStrategyBuilderStudyRun).mockResolvedValue(run({ runId: "c".repeat(32), status: "Queued", startedAt: null, progress: null }));
    open();
    await user.click(await screen.findByRole("button", { name: /^Start again/ }));
    expect(await row("c".repeat(32))).toHaveTextContent("Waiting to start");
    expect(await row()).toHaveTextContent("The host stopped");
    const [id, sent] = vi.mocked(startStrategyBuilderStudyRun).mock.calls[0];
    expect(id.replaceAll("-", "")).not.toBe(ID);
    expect(sent).toBe(request);
  });

  it("cancels, shows that it is waiting to stop, and reports a refusal in words", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderStudyRuns).mockResolvedValue(list(run()));
    vi.mocked(cancelStrategyBuilderStudyRun).mockRejectedValueOnce(new ApiError({ path: "/x", status: 403 }))
      .mockResolvedValue(run({ cancelRequestedAt: "2026-01-05T10:05:00Z", cancelRequestedBy: "researcher" }));
    open();
    await user.click(await screen.findByRole("button", { name: /^Cancel/ }));
    expect(await screen.findByText(/Your role can view strategies/)).toBeInTheDocument();
    await user.click(await screen.findByRole("button", { name: /^Cancel/ }));
    expect(await row()).toHaveTextContent("Cancel requested. Waiting for the study to stop.");
    expect(within(await row()).queryByRole("button", { name: /^Cancel/ })).not.toBeInTheDocument();
  });
});
