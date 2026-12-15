import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import type { StrategyRunBehaviourMeasure, StrategyRunReview, StrategyRunReviewHistory } from "@/types";
import { runReviewBlocker, StrategyRunReviewPanel } from "./strategy-screen.run-review";

function measure(overrides: Partial<StrategyRunBehaviourMeasure>): StrategyRunBehaviourMeasure {
  return {
    code: "fills-per-day", label: "Fills per weekday", unit: "per-day", research: 2, observed: 5, ratio: 2.5,
    lowerBound: 1, upperBound: 4, reading: "above-range", detail: "Above the range set from research.", ...overrides
  };
}

function history(overrides: Partial<StrategyRunReviewHistory> = {}): StrategyRunReviewHistory {
  return {
    runId: "paper-1", runMode: "Paper", standing: "none", standingDetail: "No review is retained for this run.",
    currentFingerprint: "fp-1",
    currentComparison: {
      runId: "paper-1", runMode: "Paper", researchRunId: "bt-1", status: "compared", summary: "1 of 2 measures is outside its range.",
      observed: null, research: null, observedStrategyArtifactId: "sa1-a", researchStrategyArtifactId: "sa1-a", sameStrategyVersion: true,
      measures: [measure({}), measure({ code: "max-drawdown", label: "Largest drawdown", unit: "fraction", reading: "within-range" })],
      notes: [], method: "method"
    },
    measuresToAcknowledge: ["fills-per-day"], canSupportNextStage: true, supportBlockers: [], changedSinceReview: [],
    promotionEvidenceReference: null, holdsLivePromotion: false, livePromotionHoldReason: null, unreadableRecordCount: 0, reviews: [],
    authorityStatement: "A review records one person's reading of a run.", ...overrides
  };
}

const review: StrategyRunReview = {
  reviewId: "rr-abc", sequence: 1, runId: "paper-1", runMode: "Paper", strategyId: "s", strategyArtifactId: "sa1-a",
  researchRunId: "bt-1", researchStrategyArtifactId: "sa1-a", sameStrategyVersion: true, conclusion: "supports-next-stage",
  rationale: "More active on a smaller book; accepted.", reviewedBy: "reviewer-1", reviewedAt: "2026-12-01T09:00:00Z",
  resultRecordedAt: "2026-11-20T21:00:00Z", comparisonStatus: "compared", comparisonSummary: "1 of 2 measures is outside its range.",
  measures: [{ code: "fills-per-day", label: "Fills per weekday", unit: "per-day", research: 2, observed: 5, reading: "above-range" }],
  acknowledgedMeasures: ["fills-per-day"], fingerprint: "fp-1"
};

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

afterEach(() => vi.unstubAllGlobals());

describe("runReviewBlocker", () => {
  const read = history();

  it("asks for a conclusion, then a reason", () => {
    expect(runReviewBlocker(read, "", "", [])).toBe("Choose a conclusion.");
    expect(runReviewBlocker(read, "do-not-proceed", "  ", [])).toBe("Write the reason for the conclusion.");
    expect(runReviewBlocker(read, "do-not-proceed", "No.", [])).toBeNull();
  });

  it("requires every flagged measure to be acknowledged before a supporting review", () => {
    expect(runReviewBlocker(read, "supports-next-stage", "Fine.", [])).toMatch(/Acknowledge each measure/);
    expect(runReviewBlocker(read, "supports-next-stage", "Fine.", ["fills-per-day"])).toBeNull();
  });

  it("gives the server's reason when a supporting review cannot be recorded at all", () => {
    const blocked = history({ canSupportNextStage: false, supportBlockers: ["The run and the backtest did not both retain the same strategy version."] });
    expect(runReviewBlocker(blocked, "supports-next-stage", "Fine.", ["fills-per-day"])).toBe(blocked.supportBlockers[0]);
    expect(runReviewBlocker(blocked, "reassess-research", "Backtest it.", [])).toBeNull();
  });
});

describe("StrategyRunReviewPanel", () => {
  it("records a supporting review with the fingerprint that was read and shows the reference to cite", async () => {
    const recorded = history({
      standing: "current", standingDetail: "The latest review was made on the figures this run retains now.",
      reviews: [review], promotionEvidenceReference: "PAPER_VALIDATION_REVIEWED:paper-review/rr-abc"
    });
    const fetchMock = vi.fn()
      .mockResolvedValueOnce(json(history()))
      .mockResolvedValueOnce(json({ status: "recorded", message: "The review was recorded.", review, currentFingerprint: "fp-1" }, 201))
      .mockResolvedValueOnce(json(recorded));
    vi.stubGlobal("fetch", fetchMock);
    const user = userEvent.setup();
    render(<StrategyRunReviewPanel runId="paper-1" />);

    const panel = await screen.findByRole("region", { name: "Review of this run" });
    expect(await within(panel).findByText("Not reviewed")).toBeInTheDocument();
    const submit = within(panel).getByRole("button", { name: /Record review/ });
    expect(submit).toBeDisabled();

    await user.selectOptions(within(panel).getByLabelText("Conclusion"), "supports-next-stage");
    await user.type(within(panel).getByLabelText("Reason"), "More active on a smaller book; accepted.");
    expect(submit).toBeDisabled();
    await user.click(within(panel).getByLabelText("Fills per weekday: Above range"));
    expect(within(panel).queryByLabelText(/Largest drawdown/)).not.toBeInTheDocument();
    await user.click(submit);

    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(3));
    const [path, init] = fetchMock.mock.calls[1] as [string, RequestInit];
    expect(path).toBe("/api/workstation/runs/paper-1/reviews");
    expect(init.method).toBe("POST");
    expect(JSON.parse(init.body as string)).toEqual({
      conclusion: "supports-next-stage", rationale: "More active on a smaller book; accepted.", researchRunId: "bt-1",
      acknowledgedMeasures: ["fills-per-day"], expectedFingerprint: "fp-1"
    });

    expect(await within(panel).findByText("Review is current")).toBeInTheDocument();
    expect(within(panel).getByText("PAPER_VALIDATION_REVIEWED:paper-review/rr-abc")).toBeInTheDocument();
    const list = within(panel).getByRole("list", { name: "Reviews of this run, newest first" });
    expect(within(list).getByText(/Review 1, .* by reviewer-1/)).toBeInTheDocument();
    expect(within(list).getByText("Acknowledged: Fills per weekday.")).toBeInTheDocument();
  });

  it("shows what changed since the latest review and that an adverse review holds a live promotion", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(json(history({
      standing: "superseded", standingDetail: "The latest review read figures that have since changed.",
      changedSinceReview: ["Fills per weekday read within range at the review and reads above range now."],
      holdsLivePromotion: true, livePromotionHoldReason: "A retained review of paper run paper-1 concludes do-not-proceed, and no later review supports the run.",
      reviews: [{ ...review, conclusion: "do-not-proceed" }]
    }))));
    render(<StrategyRunReviewPanel runId="paper-1" />);

    const panel = await screen.findByRole("region", { name: "Review of this run" });
    expect(await within(panel).findByText("Figures changed since review")).toBeInTheDocument();
    expect(within(within(panel).getByRole("list", { name: "Changed since the latest review" })).getByRole("listitem"))
      .toHaveTextContent("reads above range now");
    expect(within(panel).getByText(/A live promotion of this run is held\. A retained review of paper run paper-1 concludes do-not-proceed/)).toBeInTheDocument();
    expect(within(within(panel).getByRole("list", { name: "Reviews of this run, newest first" })).getByText("Do not put forward")).toBeInTheDocument();
    expect(within(panel).queryByText(/enter this evidence reference/)).not.toBeInTheDocument();
  });

  it("shows the server's refusal and reads the figures again", async () => {
    const fetchMock = vi.fn()
      .mockResolvedValueOnce(json(history({ measuresToAcknowledge: [] })))
      .mockResolvedValueOnce(json({ status: "conflict", message: "The run's figures changed after they were read. Read them again before recording a review.", currentFingerprint: "fp-2" }, 409))
      .mockResolvedValueOnce(json(history({
        measuresToAcknowledge: [], currentFingerprint: "fp-2",
        currentComparison: { ...history().currentComparison, measures: [measure({ observed: 9, reading: "above-range" })] }
      })));
    vi.stubGlobal("fetch", fetchMock);
    const user = userEvent.setup();
    render(<StrategyRunReviewPanel runId="paper-1" />);

    const panel = await screen.findByRole("region", { name: "Review of this run" });
    const figures = () => within(panel).getByRole("list", { name: "Figures this review will be recorded on" });
    expect(await within(panel).findByText(/Fills per weekday: backtest 2\.00, this run 5\.00 \(Above range\)/)).toBeInTheDocument();
    await user.selectOptions(within(panel).getByLabelText("Conclusion"), "continue-observing");
    await user.type(within(panel).getByLabelText("Reason"), "Too early.");
    await user.click(within(panel).getByRole("button", { name: /Record review/ }));

    expect(await within(panel).findByText(/figures changed after they were read/)).toBeInTheDocument();
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(3));
    expect(within(panel).getByLabelText("Reason")).toHaveValue("Too early.");
    // The figures shown are the ones the new fingerprint covers, not the ones read before the conflict.
    await waitFor(() => expect(figures()).toHaveTextContent("this run 9.00"));
    expect(figures()).not.toHaveTextContent("this run 5.00");
  });

  it("says so when the reviews cannot be loaded", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(json({ error: "Strategy run review service is not registered." }, 501)));
    render(<StrategyRunReviewPanel runId="paper-1" />);
    expect(await screen.findByText(/The reviews of this run could not be loaded/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Record review/ })).not.toBeInTheDocument();
  });
});
