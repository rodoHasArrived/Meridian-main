import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import type { StrategyRunReviewQueue, StrategyRunReviewQueueCounts, StrategyRunReviewQueueItem } from "@/types";
import { reviewQueueCountsText, StrategyRunReviewQueuePanel } from "./strategy-screen.review-queue";

function counts(overrides: Partial<StrategyRunReviewQueueCounts> = {}): StrategyRunReviewQueueCounts {
  return {
    deployedRuns: 0, notEnded: 0, adverseReview: 0, reviewSuperseded: 0, awaitingReview: 0, reviewStale: 0,
    observing: 0, reviewedCurrent: 0, earlierUnreviewed: 0, ...overrides
  };
}

function item(overrides: Partial<StrategyRunReviewQueueItem> = {}): StrategyRunReviewQueueItem {
  return {
    itemId: "run-review/awaiting-review/paper-1/none", runId: "paper-1", runMode: "Paper", strategyId: "s-1", strategyName: "Mean reversion",
    strategyArtifactId: "sa1-a", fundAccountId: null, startedAt: "2026-11-01T14:30:00Z", endedAt: "2026-11-20T21:00:00Z", resultRetained: true,
    state: "awaiting-review", urgency: "review", reason: "The run ended on 2026-11-20 and no review of it is retained.",
    nextStep: "Read the run beside its research and record a review.", latestReviewId: null, latestConclusion: null, latestReviewedBy: null,
    latestReviewedAt: null, changedSinceReview: [], holdsLivePromotion: false, descendantLiveRunIds: [], earlierUnreviewedRunCount: 0, followUp: null,
    ...overrides
  };
}

function queue(overrides: Partial<StrategyRunReviewQueue> = {}): StrategyRunReviewQueue {
  return {
    asOf: "2026-12-16T08:00:00Z", maxAgeDays: null, items: [item()], totalItemCount: 1,
    counts: counts({ deployedRuns: 3, awaitingReview: 1, reviewedCurrent: 1, notEnded: 1 }), storeUnreadableReason: null,
    method: "run-review-queue/1", authorityStatement: "The queue is a reading of retained runs and retained reviews.", ...overrides
  };
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

afterEach(() => vi.unstubAllGlobals());

describe("reviewQueueCountsText", () => {
  it("says how each run was read and leaves out the counts that are zero", () => {
    expect(reviewQueueCountsText(counts({ deployedRuns: 3, awaitingReview: 1, reviewedCurrent: 1, notEnded: 1 })))
      .toBe("3 paper and live runs read: 1 ended without a review; 1 reviewed and unchanged; 1 still open with nothing to report.");
  });

  it("counts running runs that need attention first, and those past the age limit", () => {
    expect(reviewQueueCountsText(counts({ deployedRuns: 2, runningAttention: 1, runningReviewDue: 1 })))
      .toBe("2 paper and live runs read: 1 running and needing attention; 1 running for longer than the age limit without a review.");
  });

  it("does not report an empty library as nothing needing review", () => {
    expect(reviewQueueCountsText(counts())).toBe("No paper or live run is retained, so there is nothing to review.");
  });
});

describe("StrategyRunReviewQueuePanel", () => {
  it("lists a running run with what it shows", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => json(queue({
      items: [item({
        runId: "paper-3", state: "running-attention", urgency: "act", endedAt: null, reason: "The run has fallen further than the loss tolerance it was approved under.",
        runningFindings: [{ code: "loss-tolerance-exceeded", severity: "act", summary: "s", detail: "The largest fall between day closes is 10000.00.", since: "2026-11-03T13:00:00Z" }]
      })]
    }))));
    render(<StrategyRunReviewQueuePanel canOpenRun={() => true} onOpenRun={vi.fn()} />);

    expect(await screen.findByText("Running and needs attention")).toBeInTheDocument();
    expect(within(screen.getByRole("list", { name: "What run paper-3 shows" })).getByText("The largest fall between day closes is 10000.00.")).toBeInTheDocument();
  });

  it("lists what the server read and opens a run that is in the library", async () => {
    const adverse = item({
      itemId: "run-review/adverse-review/paper-2/rr-1", runId: "paper-2", state: "adverse-review", urgency: "act", holdsLivePromotion: true,
      reason: "Review rr-1 (2026-12-01, by reviewer-1) concludes reassess-research. A live promotion of this run is held until a later review supports it.",
      nextStep: "No run of this strategy has been started since the review. Research the strategy again, or record a later review if the conclusion no longer holds."
    });
    const fetchMock = vi.fn(async (_url: RequestInfo | URL, _init?: RequestInit) => json(queue({ items: [adverse, item()], totalItemCount: 2 })));
    vi.stubGlobal("fetch", fetchMock);
    const onOpenRun = vi.fn();

    render(<StrategyRunReviewQueuePanel canOpenRun={(runId) => runId === "paper-2"} onOpenRun={onOpenRun} />);

    const list = await screen.findByRole("list", { name: "Runs that need a reviewer, most pressing first" });
    const rows = within(list).getAllByRole("listitem");
    expect(rows).toHaveLength(2);
    expect(within(rows[0]).getByText("Review concludes against the run")).toBeInTheDocument();
    expect(within(rows[0]).getByText(/A live promotion of this run is held/)).toBeInTheDocument();
    expect(within(rows[1]).getByText("Ended without a review")).toBeInTheDocument();
    // A run outside the recent library cannot be opened from here, and the panel says so.
    expect(within(rows[1]).queryByRole("button")).not.toBeInTheDocument();
    expect(within(rows[1]).getByText(/Find it by its run ID/)).toBeInTheDocument();

    await userEvent.click(within(rows[0]).getByRole("button", { name: "Open run paper-2 to review it" }));
    expect(onOpenRun).toHaveBeenCalledWith("paper-2");
    expect(String(fetchMock.mock.calls[0][0])).toContain("/api/workstation/run-reviews/queue");
    expect(fetchMock.mock.calls.every(([, init]) => (init?.method ?? "GET") === "GET")).toBe(true);
  });

  it("asks the server again with the chosen age limit", async () => {
    const fetchMock = vi.fn(async (_url: RequestInfo | URL, _init?: RequestInit) => json(queue()));
    vi.stubGlobal("fetch", fetchMock);
    render(<StrategyRunReviewQueuePanel canOpenRun={() => true} onOpenRun={() => undefined} />);
    await screen.findByRole("list", { name: "Runs that need a reviewer, most pressing first" });

    await userEvent.selectOptions(screen.getByLabelText("A review is old after"), "90");

    await waitFor(() => expect(fetchMock.mock.calls.some(([url]) => String(url).includes("maxAgeDays=90"))).toBe(true));
  });

  it("puts an unreadable review store first", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => json(queue({ storeUnreadableReason: "The review store cannot be relied on: 1 record(s) cannot be read." }))));
    render(<StrategyRunReviewQueuePanel canOpenRun={() => true} onOpenRun={() => undefined} />);

    expect(await screen.findByRole("alert")).toHaveTextContent("The review store cannot be relied on");
  });

  it("does not present a queue that could not be read as an empty one", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => json({ error: "down" }, 503)));
    render(<StrategyRunReviewQueuePanel canOpenRun={() => true} onOpenRun={() => undefined} />);

    expect(await screen.findByText(/The review queue could not be loaded.*This does not mean no run needs a reviewer/)).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(screen.queryByText(/No run is listed for review/)).not.toBeInTheDocument();
  });

  it("says an unlisted run has not been found sound when nothing is listed", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => json(queue({ items: [], totalItemCount: 0, counts: counts({ deployedRuns: 2, reviewedCurrent: 2 }) }))));
    render(<StrategyRunReviewQueuePanel canOpenRun={() => true} onOpenRun={() => undefined} />);

    expect(await screen.findByText(/A run that is not listed has not been found sound/)).toBeInTheDocument();
  });
});
