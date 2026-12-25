import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import type { InvestmentThesis, StrategyRunTheses } from "@/types";
import { StrategyRunThesisPanel } from "./strategy-screen.thesis";
import { buildThesisCriteria, describeThesisCriterion, formatThesisFigure, thesisErrorMessages } from "./strategy-screen.thesis.format";

const apiGetJson = vi.hoisted(() => vi.fn());
const apiPostJson = vi.hoisted(() => vi.fn());
vi.mock("@/lib/api", () => ({ apiGetJson, apiPostJson }));

const links: StrategyRunTheses = {
  runId: "paper-a", runMode: "Paper", strategyArtifactId: "sa1-a",
  theses: [{
    thesisId: "thesis-1", title: "Momentum persists", revision: 1, relation: "candidate-version", candidateId: "cand-2",
    candidateRunId: "bt-a", candidateLabel: "20/50 crossover", rationale: "Investors under-react to gradual news.",
    invalidatedBy: "A research drawdown beyond 10%.", latestConclusion: null,
    detail: "This run's strategy version is a candidate of the thesis. Its criteria are read on this version's runs."
  }],
  notes: []
};

const thesis: InvestmentThesis = {
  thesisId: "thesis-1", status: "open",
  current: {
    revision: 1, title: "Momentum persists", rationale: "Investors under-react to gradual news.", expectedReturnSource: null,
    universe: null, horizon: null, benchmark: null, invalidatedBy: "A research drawdown beyond 10%.",
    criteria: [], statedBy: "analyst-1", statedAt: "2026-12-01T09:00:00+00:00", revisionReason: null
  },
  earlierRevisions: [],
  candidates: [{
    candidate: {
      candidateId: "cand-2", runId: "bt-a", strategyId: "mean-reversion", strategyName: "Mean reversion", strategyArtifactId: "sa1-a",
      label: "20/50 crossover", linkedBy: "analyst-1", linkedAt: "2026-12-01T09:00:00+00:00", linkedAtRevision: 1
    },
    research: {
      runId: "bt-a", runMode: "Backtest", from: "2024-01-01", to: "2024-12-31", resultRetained: true, met: 1, notMet: 1, unavailable: 1,
      readings: [
        { code: "c1", measure: "total-return", comparator: "at-least", threshold: 0.1, observed: 0.131, reading: "met", detail: null },
        { code: "c2", measure: "max-drawdown", comparator: "at-most", threshold: 0.1, observed: 0.22, reading: "not-met", detail: null },
        { code: "c3", measure: "fill-count", comparator: "at-least", threshold: 100, observed: null, reading: "unavailable", detail: "The result does not retain a fill count." }
      ]
    },
    deployed: null, backtestsOfVersion: 4, backtestsOfVersionMeetingResearchCriteria: 1, paperRunsOfVersion: 0, liveRunsOfVersion: 0, notes: []
  }],
  withdrawnCandidates: [],
  trials: {
    candidateCount: 1, withdrawnCandidateCount: 0, backtestsOfCandidateVersions: 4, otherBacktestsOfCandidateStrategies: 0,
    criteriaStatedAfterResearchEnded: true,
    statement: "1 candidate version(s) with 4 retained backtest(s) between them are read under this thesis. No adjustment is applied."
  },
  conclusion: null, conclusionCurrency: null, conclusionChanges: [], earlierConclusions: [],
  evidenceFingerprint: "fp-1", notes: [], method: "Each criterion is read on one retained result."
};

function serve(run: StrategyRunTheses, byId: Record<string, InvestmentThesis>) {
  apiGetJson.mockImplementation((path: string) => {
    if (path.endsWith("/theses") && path.includes("/runs/")) return Promise.resolve(run);
    const id = path.split("/").pop() ?? "";
    return byId[id] ? Promise.resolve(byId[id]) : Promise.reject(new Error("not found"));
  });
}

beforeEach(() => { apiGetJson.mockReset(); apiPostJson.mockReset(); });

it("shows the rationale and each criterion read on the candidate's research", async () => {
  serve(links, { "thesis-1": thesis });
  render(<StrategyRunThesisPanel runId="paper-a" isBacktest={false} />);

  const card = await screen.findByRole("listitem", { name: "Thesis Momentum persists" });
  expect(apiGetJson.mock.calls[0][0]).toBe("/api/workstation/runs/paper-a/theses");
  expect(apiGetJson.mock.calls[1][0]).toBe("/api/workstation/theses/thesis-1");
  expect(card).toHaveTextContent("Investors under-react to gradual news.");
  expect(card).toHaveTextContent("A research drawdown beyond 10%.");
  expect(within(card).getByText("No conclusion")).toBeInTheDocument();

  const candidate = within(card).getByRole("listitem", { name: "Candidate 20/50 crossover" });
  expect(within(candidate).getByRole("listitem", { name: "Net return at least 10%: Met" })).toHaveTextContent("13.1%");
  expect(within(candidate).getByRole("listitem", { name: "Largest drawdown at most 10%: Not met" })).toHaveTextContent("22%");
  expect(candidate).toHaveTextContent("4 retained backtests of this version; 1 meets every research criterion.");
  expect(candidate).toHaveTextContent("Latest paper or live run: none is retained for this version.");
  expect(card).toHaveTextContent("No adjustment is applied.");
  expect(screen.queryByText("State a thesis for this backtest")).not.toBeInTheDocument();
});

it("shows a figure the result does not retain as not available, never as zero", async () => {
  serve(links, { "thesis-1": thesis });
  render(<StrategyRunThesisPanel runId="paper-a" isBacktest={false} />);

  const fills = await screen.findByRole("listitem", { name: "Fills at least 100: Not available" });
  expect(fills).toHaveTextContent("The result does not retain a fill count.");
  expect(fills).not.toHaveTextContent(/\b0\b/);
  expect(formatThesisFigure("fill-count", null)).toBe("Not available");
  expect(formatThesisFigure("fill-count", 1524)).toBe("1,524");
  expect(formatThesisFigure("total-return", 0)).toBe("0%");
  expect(formatThesisFigure("sharpe-ratio", 1.234)).toBe("1.23");
  expect(describeThesisCriterion({ measure: "max-drawdown", comparator: "at-most", threshold: 0.125 })).toBe("Largest drawdown at most 12.5%");
});

it("records a conclusion against the fingerprint of the figures shown, then reads again", async () => {
  serve(links, { "thesis-1": thesis });
  apiPostJson.mockResolvedValue({});
  const user = userEvent.setup();
  render(<StrategyRunThesisPanel runId="paper-a" isBacktest={false} />);

  await user.selectOptions(await screen.findByLabelText("Thesis conclusion"), "not-supported");
  await user.type(screen.getByLabelText("Reason for the conclusion"), "Drawdown is twice the limit.");
  await user.click(screen.getByRole("button", { name: "Record conclusion" }));

  await waitFor(() => expect(apiPostJson).toHaveBeenCalledTimes(1));
  expect(apiPostJson.mock.calls[0][0]).toBe("/api/workstation/theses/thesis-1/conclusions");
  expect(apiPostJson.mock.calls[0][1]).toEqual({ conclusion: "not-supported", reason: "Drawdown is twice the limit.", expectedFingerprint: "fp-1" });
  await waitFor(() => expect(apiGetJson.mock.calls.filter(([path]) => path === "/api/workstation/runs/paper-a/theses")).toHaveLength(2));
});

it("shows each reason the server gives for refusing a conclusion", async () => {
  serve(links, { "thesis-1": thesis });
  apiPostJson.mockRejectedValue(new ApiError({
    path: "/api/workstation/theses/thesis-1/conclusions", status: 400,
    responseBody: JSON.stringify({ error: "first", errors: ["No candidate meets every research criterion with no deployed criterion unmet.", "Candidate 20/50 crossover: 1 research criterion(s) not met and 1 unavailable."] })
  }));
  const user = userEvent.setup();
  render(<StrategyRunThesisPanel runId="paper-a" isBacktest={false} />);

  await user.selectOptions(await screen.findByLabelText("Thesis conclusion"), "supported-so-far");
  await user.type(screen.getByLabelText("Reason for the conclusion"), "Return is high.");
  await user.click(screen.getByRole("button", { name: "Record conclusion" }));

  const alert = await screen.findByRole("alert");
  expect(alert).toHaveTextContent("No candidate meets every research criterion");
  expect(alert).toHaveTextContent("1 research criterion(s) not met and 1 unavailable");
  expect(thesisErrorMessages(new Error("boom"), "Fallback.")).toEqual(["Fallback."]);
});

it("offers retirement only on a current conclusion, sends it, and shows the retained record", async () => {
  const conclusion = {
    conclusionId: "tc-1", conclusion: "not-supported", reason: "Costs ate the return.", revision: 1, evidenceFingerprint: "fp-1",
    candidateCount: 1, backtestsOfCandidateVersions: 4, concludedBy: "analyst-1", concludedAt: "2026-12-02T09:00:00+00:00"
  };
  const superseded: InvestmentThesis = { ...thesis, conclusion, conclusionCurrency: "superseded" };
  serve(links, { "thesis-1": superseded });
  const first = render(<StrategyRunThesisPanel runId="paper-a" isBacktest={false} />);
  await screen.findByRole("listitem", { name: "Thesis Momentum persists" });
  expect(screen.queryByText("Retire a strategy version")).not.toBeInTheDocument();
  first.unmount();

  serve(links, { "thesis-1": { ...superseded, conclusionCurrency: "current" } });
  apiPostJson.mockRejectedValueOnce(new ApiError({
    path: "/api/workstation/theses/thesis-1/retirements", status: 400,
    responseBody: JSON.stringify({ errors: ["1 order(s) of this version are still open. Cancel them or let them finish."] })
  })).mockResolvedValue({});
  const user = userEvent.setup();
  render(<StrategyRunThesisPanel runId="paper-a" isBacktest={false} />);
  await user.click(await screen.findByText("Retire a strategy version"));
  await user.type(screen.getByLabelText("What was learned"), "Costs were too high.");
  await user.click(screen.getByRole("button", { name: "Retire version" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("1 order(s) of this version are still open.");

  serve(links, { "thesis-1": { ...superseded, conclusionCurrency: "current", retirements: [{
    retirementId: "retirement-1", candidateId: "cand-2", strategyId: "mean-reversion", strategyName: "Mean reversion",
    strategyArtifactId: "sa1-a", label: "20/50 crossover", thesisRevision: 1, conclusion, lessons: "Costs were too high.",
    research: null, deployed: null, comparison: null, holdingsNote: "Moved to account B.", retiredBy: "analyst-1", retiredAt: "2026-12-03T09:00:00+00:00",
    runs: [{ runId: "live-a", runMode: "Live", endedAt: "2026-12-01T00:00:00Z", flat: false, holdings: "Run live-a still holds 3 AAPL by its own fills.", liveAuthorization: "Revoked" }]
  }] } });
  await user.click(screen.getByLabelText("End its paused or waiting runs for good"));
  await user.click(screen.getByRole("button", { name: "Retire version" }));

  const record = await screen.findByRole("listitem", { name: "Retired 20/50 crossover" });
  expect(apiPostJson.mock.calls[1]).toEqual(["/api/workstation/theses/thesis-1/retirements",
    { candidateId: "cand-2", lessons: "Costs were too high.", holdingsNote: null, expectedFingerprint: "fp-1", endIdleRuns: true }, { allowDevelopmentFallback: false }]);
  expect(record).toHaveTextContent("Thesis outcome: Not supported");
  expect(record).toHaveTextContent("Run live-a still holds 3 AAPL by its own fills. Live authorization: revoked.");
  expect(record).toHaveTextContent("Remaining positions: Moved to account B.");
  expect(screen.queryByText("Retire a strategy version")).not.toBeInTheDocument();
});

it("states a thesis from a backtest with percentages sent as fractions and the run as first candidate", async () => {
  serve({ runId: "bt-new", runMode: "Backtest", strategyArtifactId: "sa1-n", theses: [], notes: [] }, {});
  apiPostJson.mockResolvedValue({});
  const user = userEvent.setup();
  render(<StrategyRunThesisPanel runId="bt-new" isBacktest />);

  expect(await screen.findByText(/No thesis is recorded for this run's strategy\./)).toBeInTheDocument();
  await user.click(screen.getByText("State a thesis for this backtest"));
  await user.type(screen.getByLabelText("Thesis title"), "Carry pays");
  await user.type(screen.getByLabelText("Thesis rationale"), "Compensation for crash risk.");
  await user.type(screen.getByLabelText("Minimum net return percent"), "8");
  await user.type(screen.getByLabelText("Maximum drawdown percent"), "12.5");
  await user.click(screen.getByRole("button", { name: "Record thesis" }));

  await waitFor(() => expect(apiPostJson).toHaveBeenCalledTimes(1));
  expect(apiPostJson.mock.calls[0][0]).toBe("/api/workstation/theses");
  expect(apiPostJson.mock.calls[0][1]).toEqual({
    title: "Carry pays", rationale: "Compensation for crash risk.", invalidatedBy: null, candidateRunId: "bt-new",
    criteria: [
      { measure: "total-return", threshold: 0.08, stage: "research" },
      { measure: "max-drawdown", threshold: 0.125, stage: "research" }
    ]
  });
});

it("refuses a criterion that is not a number instead of sending zero", () => {
  const built = buildThesisCriteria({ minimumReturnPercent: "ten", maximumDrawdownPercent: "", minimumFills: "100", deployedMaximumDrawdownPercent: "12" });
  expect(built.errors).toEqual(["Minimum net return is not a number."]);
  expect(built.criteria).toEqual([
    { measure: "fill-count", threshold: 100, stage: "research" },
    { measure: "max-drawdown", threshold: 0.12, stage: "deployed" }
  ]);
});

it("offers to link a backtest of another version, and says when the thesis cannot be read", async () => {
  const other: StrategyRunTheses = {
    ...links, runId: "bt-revised",
    theses: [{ ...links.theses[0], relation: "same-strategy-other-version", detail: "Another version of this strategy is a candidate. This run's version has not been linked." }]
  };
  serve(other, {});
  apiPostJson.mockResolvedValue({});
  const user = userEvent.setup();
  render(<StrategyRunThesisPanel runId="bt-revised" isBacktest />);

  const card = await screen.findByRole("listitem", { name: "Thesis Momentum persists" });
  expect(card).toHaveTextContent("has not been linked");
  expect(card).toHaveTextContent("The evidence for this thesis could not be read.");
  await user.click(within(card).getByRole("button", { name: "Link this backtest as a candidate" }));
  await waitFor(() => expect(apiPostJson).toHaveBeenCalledWith(
    "/api/workstation/theses/thesis-1/candidates", { runId: "bt-revised" }, { allowDevelopmentFallback: false }));
});

it("says the theses are unavailable when the read fails", async () => {
  apiGetJson.mockRejectedValue(new Error("offline"));
  render(<StrategyRunThesisPanel runId="paper-a" isBacktest={false} />);
  expect(await screen.findByText("The theses for this run are unavailable.")).toBeInTheDocument();
});
