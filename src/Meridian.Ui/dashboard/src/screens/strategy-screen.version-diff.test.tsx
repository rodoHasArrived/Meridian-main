import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { vi } from "vitest";
import { StrategyVersionDiffPanel, type StrategyVersionDiff } from "./strategy-screen.version-diff";

const apiGetJson = vi.hoisted(() => vi.fn());
vi.mock("@/lib/api", () => ({ apiGetJson }));

const changed: StrategyVersionDiff = {
  runId: "run-1", status: "compared", baseArtifactId: "sa1-a", baseLabel: "Backtest run run-1",
  targetArtifactId: "sa1-b", targetLabel: "Current saved design", route: "Designer",
  isIdentical: false, approvalReusable: false,
  summary: "Changed: risk limits. An approval of one version does not cover the other.",
  sections: [
    { category: "Parameters", state: "unchanged", changes: [] },
    { category: "CostAssumptions", state: "not-recorded", changes: [], note: "Neither version recorded execution cost assumptions." },
    { category: "RiskLimits", state: "changed", changes: [
      { category: "RiskLimits", subject: "Volatility guard (max-volatility)", changeKind: "added", baseValue: null, targetValue: "formula/risk; VOLATILITY_20D < 0.4" }
    ] }
  ]
};

beforeEach(() => apiGetJson.mockReset());

it("shows which governed inputs changed and that approval cannot be reused", async () => {
  apiGetJson.mockResolvedValue(changed);
  render(<StrategyVersionDiffPanel runId="run-1" />);

  const panel = screen.getByRole("region", { name: "Strategy version changes" });
  expect(await within(panel).findByText("Approval cannot be reused:")).toBeInTheDocument();
  expect(panel).toHaveTextContent("Changed: risk limits.");
  const risk = within(panel).getByRole("list", { name: "Risk limits changes" });
  expect(within(risk).getByText("Volatility guard (max-volatility)")).toBeInTheDocument();
  expect(risk).toHaveTextContent("Not present");
  expect(risk).toHaveTextContent("VOLATILITY_20D < 0.4");
  expect(panel).toHaveTextContent("Neither version recorded execution cost assumptions.");
  expect(apiGetJson.mock.calls[0][0]).toBe("/api/workstation/runs/run-1/strategy-version-diff");
});

it("compares against another run when the reviewer picks one", async () => {
  apiGetJson.mockResolvedValue({ ...changed, isIdentical: true, approvalReusable: true, summary: "No governed input changed between these versions.", sections: [] });
  render(<StrategyVersionDiffPanel runId="run-1" otherRuns={[{ id: "run 2", label: "Paper run 2" }]} />);
  expect(await screen.findByText("Same version:")).toBeInTheDocument();

  await userEvent.selectOptions(screen.getByLabelText("Compare with"), "Paper run 2");

  await waitFor(() => expect(apiGetJson).toHaveBeenCalledWith(
    "/api/workstation/runs/run-1/strategy-version-diff?againstRunId=run+2", expect.anything()));
  // The evidence list follows the same choice, so both readings describe one pair of versions.
  await waitFor(() => expect(apiGetJson).toHaveBeenCalledWith(
    "/api/workstation/runs/run-1/revision-assessment?againstRunId=run+2", expect.anything()));
});

it("states plainly when a run cannot be compared or the request fails", async () => {
  apiGetJson.mockResolvedValueOnce({ ...changed, status: "unversioned", targetArtifactId: null, sections: [],
    summary: "This run did not retain a strategy version, so its inputs cannot be compared." });
  const { rerender } = render(<StrategyVersionDiffPanel runId="run-1" />);
  expect(await screen.findByText("Not compared:")).toBeInTheDocument();
  expect(screen.queryByRole("list")).not.toBeInTheDocument();

  apiGetJson.mockRejectedValueOnce(new Error("404"));
  rerender(<StrategyVersionDiffPanel runId="run-2" />);
  expect(await screen.findByText("The strategy version comparison is unavailable for this run.")).toBeInTheDocument();
});
