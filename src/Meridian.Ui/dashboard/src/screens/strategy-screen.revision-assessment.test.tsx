import { render, screen, within } from "@testing-library/react";
import { vi } from "vitest";
import type { StrategyRevisionAssessment } from "@/types";
import { revisionEvidenceCount, revisionEvidenceStanding, StrategyRevisionAssessmentPanel } from "./strategy-screen.revision-assessment";

const apiGetJson = vi.hoisted(() => vi.fn());
vi.mock("@/lib/api", () => ({ apiGetJson }));

const revised: StrategyRevisionAssessment = {
  runId: "bt-v1", status: "compared", baseArtifactId: "sa1-a", baseLabel: "Backtest run bt-v1",
  targetArtifactId: "sa1-b", targetLabel: "Current saved design", isIdentical: false, approvalReusable: false,
  summary: "Retained for Backtest run bt-v1 and not for Current saved design: out-of-sample evidence, paper approval.",
  changedInputs: ["Parameters"],
  evidence: [
    { kind: "backtest", label: "Backtest", standing: "held-by-both", baseCount: 12, targetCount: 1,
      base: [{ runId: "bt-v1", promotionId: null, recordedAt: "2026-03-02T15:30:00+00:00", detail: "Backtest result, completed", state: null }],
      target: [{ runId: "bt-v2", promotionId: null, recordedAt: "2026-03-09T15:30:00+00:00", detail: "Backtest result, completed", state: null }],
      detail: "Each version retains its own records. Neither set stands in for the other." },
    { kind: "paper-approval", label: "Paper approval", standing: "to-produce-again", baseCount: 1, targetCount: 0,
      base: [{ runId: "bt-v1", promotionId: "promo-paper", recordedAt: "2026-03-03T14:30:00+00:00", detail: "Approved for paper by synthetic-reviewer", state: null }],
      target: [],
      detail: "Retained for Backtest run bt-v1 only. The records name that version and do not cover Current saved design." },
    { kind: "live-authorization", label: "Live authorization", standing: "unavailable", baseCount: null, targetCount: null,
      base: [], target: [], detail: "The approval history could not be read here, so this is unknown. Unknown is not none." }
  ],
  unattributedRunCount: 1, otherVersionRunCount: 0, unassignedApprovalCount: 0,
  notes: ["1 run(s) of this strategy retained no version and are counted for neither side."],
  authorityStatement: "This lists retained records by the strategy version they were made for. It approves, extends and withdraws nothing."
};

beforeEach(() => apiGetJson.mockReset());

it("lists each kind with what the run's version holds and the compared version does not", async () => {
  apiGetJson.mockResolvedValue(revised);
  render(<StrategyRevisionAssessmentPanel runId="bt-v1" />);

  const panel = screen.getByRole("region", { name: "Evidence and approvals by version" });
  expect(await within(panel).findByText(revised.summary)).toBeInTheDocument();
  expect(apiGetJson.mock.calls[0][0]).toBe("/api/workstation/runs/bt-v1/revision-assessment");

  const approval = within(panel).getByRole("listitem", { name: "Paper approval: Not held by the compared version" });
  expect(approval).toHaveTextContent("Approved for paper by synthetic-reviewer");
  expect(approval).toHaveTextContent("bt-v1 · 2026-03-03");
  expect(within(approval).getByText("Compared version").nextElementSibling).toHaveTextContent("0");

  const backtest = within(panel).getByRole("listitem", { name: "Backtest: Each version has its own" });
  expect(backtest).toHaveTextContent("11 earlier records not listed.");
  expect(panel).toHaveTextContent("counted for neither side");
  expect(panel).toHaveTextContent("It approves, extends and withdraws nothing.");
});

it("shows an unread source as unknown, never as zero", async () => {
  apiGetJson.mockResolvedValue(revised);
  render(<StrategyRevisionAssessmentPanel runId="bt-v1" />);

  const authorization = await screen.findByRole("listitem", { name: "Live authorization: Could not be read" });
  expect(within(authorization).getByText("This run's version").nextElementSibling).toHaveTextContent("Unknown");
  expect(within(authorization).getByText("Compared version").nextElementSibling).toHaveTextContent("Unknown");
  expect(revisionEvidenceCount(null)).toBe("Unknown");
  expect(revisionEvidenceCount(0)).toBe("0");
});

it("does not repeat the same records under a second heading when both sides are one version", async () => {
  apiGetJson.mockResolvedValue({
    ...revised, isIdentical: true, approvalReusable: true,
    summary: "Both sides are the same version. Its retained evidence and approvals belong to both.",
    evidence: [{ ...revised.evidence[1], standing: "same-version", targetCount: 1, target: revised.evidence[1].base }]
  });
  render(<StrategyRevisionAssessmentPanel runId="bt-v1" againstRunId="bt-b" />);

  const approval = await screen.findByRole("listitem", { name: "Paper approval: Same version" });
  expect(within(approval).getByText("Compared version").nextElementSibling).toHaveTextContent("Same records");
  expect(within(approval).getAllByText("Approved for paper by synthetic-reviewer")).toHaveLength(1);
  expect(apiGetJson.mock.calls[0][0]).toBe("/api/workstation/runs/bt-v1/revision-assessment?againstRunId=bt-b");
});

it("does not show a re-saved design as the same version", async () => {
  apiGetJson.mockResolvedValue({
    ...revised, isIdentical: true, approvalReusable: false,
    evidence: [{ ...revised.evidence[1], standing: "same-inputs-resaved", targetCount: 1, target: revised.evidence[1].base }]
  });
  render(<StrategyRevisionAssessmentPanel runId="bt-v1" />);

  const approval = await screen.findByRole("listitem", { name: "Paper approval: Design saved again since" });
  expect(within(approval).getByText("Design saved again since").closest("[data-severity]")).toHaveAttribute("data-severity", "review");
});

it("says the list is unavailable when the request fails or the answer is not an assessment", async () => {
  apiGetJson.mockRejectedValueOnce(new Error("501"));
  const { rerender } = render(<StrategyRevisionAssessmentPanel runId="bt-v1" />);
  expect(await screen.findByText("The list of evidence and approvals by version is unavailable for this run.")).toBeInTheDocument();
  expect(screen.queryByRole("list", { name: "Evidence kinds" })).not.toBeInTheDocument();

  apiGetJson.mockResolvedValueOnce({ unexpected: true });
  rerender(<StrategyRevisionAssessmentPanel runId="bt-v2" />);
  expect(await screen.findByText("The list of evidence and approvals by version is unavailable for this run.")).toBeInTheDocument();
});

it("labels a standing it does not know with the token itself", () => {
  expect(revisionEvidenceStanding("to-produce-again").severity).toBe("review");
  expect(revisionEvidenceStanding("later-token")).toEqual({ label: "later-token", severity: "info" });
});
