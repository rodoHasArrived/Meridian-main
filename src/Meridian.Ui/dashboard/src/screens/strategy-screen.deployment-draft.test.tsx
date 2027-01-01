import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import type { StrategyDeploymentDraft, StrategyRunDeploymentDrafts } from "@/types";
import { StrategyRunDeploymentDraftPanel } from "./strategy-screen.deployment-draft";
import { buildDeploymentDraft, draftErrorMessages } from "./strategy-screen.deployment-draft.format";

const apiGetJson = vi.hoisted(() => vi.fn());
const apiPostJson = vi.hoisted(() => vi.fn());
vi.mock("@/lib/api", () => ({ apiGetJson, apiPostJson }));

const revision = {
  revision: 1, name: "Mean reversion paper sleeve", plannedCapital: 250000, currency: "USD", lossTolerance: 15000,
  fundAccountId: null, feedReference: "alpaca-iex", evaluationSchedule: "Daily at the close",
  parameterOverrides: { threshold: "2.0" }, notes: null, reason: null, sourceStrategyArtifactId: "sa1-a",
  sourceInputHashSha256: "hash-a", sourceParameterDigest: "digest-a", revisedBy: "operator-1", revisedAt: "2026-12-01T09:00:00+00:00"
};

// Source run: 1,000,000 starting capital and a largest drawdown of 8%. 8% of 250,000 is 20,000.
const blocked: StrategyDeploymentDraft = {
  draftId: "dd-1", status: "open", readiness: "blocked",
  readinessDetail: "A promotion that cites this draft is refused while a blocking finding stands.",
  sourceRunId: "bt-1", sourceRunMode: "Backtest", targetMode: "paper", strategyId: "mean-reversion", strategyName: "Mean reversion",
  current: revision, revisions: [revision],
  findings: [
    { code: "drawdown-exceeds-tolerance", severity: "blocking", summary: "The source run's largest drawdown applied to the planned capital is 20000, above the stated loss tolerance of 15000.", detail: "This is arithmetic on the retained result, not a forecast." },
    { code: "parameter-not-researched", severity: "blocking", summary: "Parameter threshold is 2.0 in the draft and 1.5 in the source run.", detail: null },
    { code: "not-enforced", severity: "information", summary: "Planned capital, feed and schedule are retained for the approver and are not enforced.", detail: null }
  ],
  capital: {
    plannedCapital: 250000, sourceCapital: 1000000, capitalRatio: 0.25, sourceMaxDrawdownFraction: 0.08,
    drawdownAtPlannedCapital: 20000, lossTolerance: 15000, otherOpenDrafts: 0, otherOpenDraftsCapital: 0
  },
  parameters: [{ key: "threshold", sourceValue: "1.5", requestedValue: "2.0", coveredBySource: false }],
  gate: { read: false, eligible: null, reason: null, blockingReasons: [] },
  approval: null, evidenceReference: null, createdBy: "operator-1", createdAt: "2026-12-01T09:00:00+00:00",
  withdrawnBy: null, withdrawnAt: null, withdrawalReason: null, unreadableRecords: 0,
  authority: "A deployment draft records a proposed configuration and reads it against its source run."
};

const citable: StrategyDeploymentDraft = {
  ...blocked, readiness: "citable", readinessDetail: "A promotion approval may cite this revision.",
  current: { ...revision, lossTolerance: null, parameterOverrides: {} }, findings: [blocked.findings[2]], parameters: [],
  capital: { ...blocked.capital, sourceMaxDrawdownFraction: null, drawdownAtPlannedCapital: null, lossTolerance: null },
  evidenceReference: "DEPLOYMENT_DRAFT:deployment-draft/dd-1@1"
};

const summary = {
  draftId: "dd-1", name: revision.name, status: "open", sourceRunId: "bt-1", targetMode: "paper", strategyId: "mean-reversion",
  strategyName: "Mean reversion", revision: 1, plannedCapital: 250000, currency: "USD", fundAccountId: null,
  createdBy: "operator-1", createdAt: revision.revisedAt, lastChangedAt: revision.revisedAt
};

function serve(run: StrategyRunDeploymentDrafts, byId: Record<string, StrategyDeploymentDraft> = {}) {
  apiGetJson.mockImplementation((path: string) => {
    if (path.includes("/runs/")) return Promise.resolve(run);
    const id = path.split("/").pop() ?? "";
    return byId[id] ? Promise.resolve(byId[id]) : Promise.reject(new Error("not found"));
  });
}

const fromRun = (drafts = [summary]): StrategyRunDeploymentDrafts =>
  ({ runId: "bt-1", runMode: "Backtest", approvedUnder: null, draftsFromThisRun: drafts, notes: [] });

beforeEach(() => { apiGetJson.mockReset(); apiPostJson.mockReset(); });

it("shows a blocked draft's capital beside the source run and each finding", async () => {
  serve(fromRun(), { "dd-1": blocked });
  render(<StrategyRunDeploymentDraftPanel runId="bt-1" mode="research" />);

  const card = await screen.findByRole("listitem", { name: "Deployment draft Mean reversion paper sleeve" });
  expect(screen.getByRole("heading", { level: 5, name: "Deployment drafts" })).toBeInTheDocument();
  expect(within(card).getByText("Blocked")).toBeInTheDocument();
  expect(within(card).getByText("0.25×")).toBeInTheDocument();
  expect(within(card).getByText("8%")).toBeInTheDocument();
  expect(within(card).getByText(/20,000/)).toBeInTheDocument();
  expect(within(card).getByText("Source run: 1.5")).toBeInTheDocument();
  expect(within(card).getAllByText("Blocks citation")).toHaveLength(2);
  expect(within(card).queryByText(/add this to the promotion approval/)).not.toBeInTheDocument();
});

it("names a figure the source run did not retain as unavailable, never as zero, and shows the citation", async () => {
  serve(fromRun(), { "dd-1": citable });
  render(<StrategyRunDeploymentDraftPanel runId="bt-1" mode="research" />);

  const card = await screen.findByRole("listitem", { name: "Deployment draft Mean reversion paper sleeve" });
  // The source drawdown and the drawdown at planned capital are not retained; the tolerance and account are not stated.
  expect(within(card).getAllByText("Not available")).toHaveLength(2);
  expect(within(card).getAllByText("Not stated", { selector: "dd" })).toHaveLength(2);
  expect(within(card).getByText("DEPLOYMENT_DRAFT:deployment-draft/dd-1@1")).toBeInTheDocument();
});

it("saves a draft for the run with a blank tolerance as none and reloads", async () => {
  serve(fromRun([]));
  apiPostJson.mockResolvedValue({});
  const user = userEvent.setup();
  render(<StrategyRunDeploymentDraftPanel runId="bt-1" mode="research" />);

  expect(await screen.findByText("No deployment has been drafted from this run.")).toBeInTheDocument();
  await user.click(screen.getByText("Draft a paper deployment from this run"));
  await user.type(screen.getByLabelText("Draft name"), "Paper sleeve");
  await user.type(screen.getByLabelText("Draft planned capital"), "250,000");
  await user.type(screen.getByLabelText("Draft parameter changes"), "threshold=2.0");
  await user.click(screen.getByRole("button", { name: "Save draft" }));

  await waitFor(() => expect(apiPostJson).toHaveBeenCalledTimes(1));
  expect(apiPostJson.mock.calls[0][1]).toEqual({
    sourceRunId: "bt-1", name: "Paper sleeve", plannedCapital: 250000, currency: null, lossTolerance: null, lossToleranceAction: "warn",
    feedReference: null, evaluationSchedule: null, parameterOverrides: { threshold: "2.0" }, notes: null
  });
  await waitFor(() => expect(apiGetJson.mock.calls.filter(([path]) => String(path).includes("/runs/"))).toHaveLength(2));
});

it("sends the choice to pause, says what it does, and refuses it without a tolerance to act on", async () => {
  serve(fromRun([]));
  apiPostJson.mockResolvedValue({});
  const user = userEvent.setup();
  render(<StrategyRunDeploymentDraftPanel runId="bt-1" mode="research" />);

  await user.click(await screen.findByText("Draft a paper deployment from this run"));
  await user.type(screen.getByLabelText("Draft name"), "Paper sleeve");
  await user.type(screen.getByLabelText("Draft planned capital"), "250000");
  expect(screen.getByLabelText("Draft loss tolerance action")).toHaveValue("warn");
  await user.selectOptions(screen.getByLabelText("Draft loss tolerance action"), "pause");
  expect(screen.getByText(/Open orders and positions stay as they are/)).toBeInTheDocument();
  await user.click(screen.getByRole("button", { name: "Save draft" }));
  expect(await screen.findByText("State the loss tolerance at which the run is to be paused.")).toBeInTheDocument();
  expect(apiPostJson).not.toHaveBeenCalled();

  await user.type(screen.getByLabelText("Draft loss tolerance"), "15000");
  await user.click(screen.getByRole("button", { name: "Save draft" }));
  await waitFor(() => expect(apiPostJson).toHaveBeenCalledTimes(1));
  expect(apiPostJson.mock.calls[0][1]).toMatchObject({ lossTolerance: 15000, lossToleranceAction: "pause" });
});

it("shows the retained choice and keeps it when another field is revised", async () => {
  serve(fromRun(), { "dd-1": { ...citable, current: { ...revision, lossToleranceAction: "pause" } } });
  apiPostJson.mockResolvedValue({});
  const user = userEvent.setup();
  render(<StrategyRunDeploymentDraftPanel runId="bt-1" mode="research" />);

  expect((await screen.findByText("Past the loss tolerance")).parentElement).toHaveTextContent("Pause the run");
  await user.click(screen.getByText("Revise or withdraw"));
  await user.type(screen.getByLabelText("Reason for the revision"), "Notes only");
  await user.click(screen.getByRole("button", { name: "Record revision" }));
  await waitFor(() => expect(apiPostJson).toHaveBeenCalledTimes(1));
  expect(apiPostJson.mock.calls[0][1]).toMatchObject({ lossTolerance: 15000, lossToleranceAction: "pause" });
});

it("does not send a draft whose capital is not an amount, and shows the server's reasons when it refuses", async () => {
  serve({ ...fromRun([]), runId: "paper-1", runMode: "Paper" });
  const user = userEvent.setup();
  render(<StrategyRunDeploymentDraftPanel runId="paper-1" mode="paper" />);

  await user.click(await screen.findByText("Draft a live deployment from this run"));
  await user.type(screen.getByLabelText("Draft name"), "Live sleeve");
  await user.type(screen.getByLabelText("Draft planned capital"), "1e6");
  await user.click(screen.getByRole("button", { name: "Save draft" }));
  expect(await screen.findByText("Planned capital is not an amount.")).toBeInTheDocument();
  expect(apiPostJson).not.toHaveBeenCalled();

  apiPostJson.mockRejectedValue(new ApiError({ path: "/api/workstation/deployment-drafts", status: 400, responseBody: JSON.stringify({ errors: ["A loss tolerance cannot exceed the planned capital."] }) }));
  await user.clear(screen.getByLabelText("Draft planned capital"));
  await user.type(screen.getByLabelText("Draft planned capital"), "1000");
  await user.click(screen.getByRole("button", { name: "Save draft" }));
  expect(await screen.findByText("A loss tolerance cannot exceed the planned capital.")).toBeInTheDocument();
});

it("revises with the revision that was read and withdraws with a reason", async () => {
  serve(fromRun(), { "dd-1": citable });
  apiPostJson.mockResolvedValue({});
  const user = userEvent.setup();
  render(<StrategyRunDeploymentDraftPanel runId="bt-1" mode="research" />);

  await user.click(await screen.findByText("Revise or withdraw"));
  await user.clear(screen.getByLabelText("Revision planned capital"));
  await user.type(screen.getByLabelText("Revision planned capital"), "200000");
  await user.type(screen.getByLabelText("Reason for the revision"), "Lower capital");
  await user.click(screen.getByRole("button", { name: "Record revision" }));

  await waitFor(() => expect(apiPostJson).toHaveBeenCalledTimes(1));
  expect(apiPostJson.mock.calls[0][0]).toContain("/deployment-drafts/dd-1/revisions");
  expect(apiPostJson.mock.calls[0][1]).toMatchObject({ expectedRevision: 1, reason: "Lower capital", plannedCapital: 200000, lossTolerance: null });

  await user.click(await screen.findByText("Revise or withdraw"));
  expect(screen.getByRole("button", { name: "Withdraw draft" })).toBeDisabled();
  await user.type(screen.getByLabelText("Reason for withdrawing the draft"), "Not going ahead");
  await user.click(screen.getByRole("button", { name: "Withdraw draft" }));
  await waitFor(() => expect(apiPostJson).toHaveBeenCalledTimes(2));
  expect(apiPostJson.mock.calls[1][0]).toContain("/deployment-drafts/dd-1/withdrawals");
  expect(apiPostJson.mock.calls[1][1]).toEqual({ reason: "Not going ahead" });
});

it("shows the wording a live run was approved under and offers no draft from a live run", async () => {
  serve({
    runId: "live-1", runMode: "Live", draftsFromThisRun: [], notes: [],
    approvedUnder: { draftId: "dd-9", promotionId: "promo-1", citedRevision: 1, latestRevision: 2, revisedSinceApproval: true, revision }
  });
  render(<StrategyRunDeploymentDraftPanel runId="live-1" mode="live" />);

  const approved = await screen.findByLabelText("Deployment this run was approved under");
  expect(within(approved).getByText("promo-1")).toBeInTheDocument();
  expect(within(approved).getByText(/250,000/)).toBeInTheDocument();
  expect(within(approved).getByText("Past the loss tolerance").parentElement).toHaveTextContent("Warn only");
  expect(within(approved).getByText(/now at revision 2/)).toBeInTheDocument();
  expect(screen.queryByText(/Draft a .* deployment from this run/)).not.toBeInTheDocument();
});

it("says the drafts are unavailable when the read fails or is not the expected shape", async () => {
  apiGetJson.mockRejectedValue(new Error("offline"));
  const { unmount } = render(<StrategyRunDeploymentDraftPanel runId="bt-1" mode="research" />);
  expect(await screen.findByText("The deployment drafts for this run are unavailable.")).toBeInTheDocument();
  unmount();

  apiGetJson.mockResolvedValue({ draftsFromThisRun: "none" });
  render(<StrategyRunDeploymentDraftPanel runId="bt-1" mode="research" />);
  expect(await screen.findByText("The deployment drafts for this run are unavailable.")).toBeInTheDocument();
});

it("reads the form into a request and refuses text that is not an amount or a parameter change", () => {
  const form = {
    name: " Sleeve ", plannedCapital: "250,000.50", currency: "usd", lossTolerance: "", lossToleranceAction: "warn" as const, feedReference: " ", evaluationSchedule: "Daily",
    parameterChanges: "lookback=20\n threshold = 2.0 ", notes: ""
  };
  expect(buildDeploymentDraft(form)).toEqual({
    draft: {
      name: "Sleeve", plannedCapital: 250000.5, currency: "USD", lossTolerance: null, lossToleranceAction: "warn", feedReference: null,
      evaluationSchedule: "Daily", parameterOverrides: { lookback: "20", threshold: "2.0" }, notes: null
    },
    errors: []
  });
  expect(buildDeploymentDraft({ ...form, name: "", plannedCapital: "", lossTolerance: "0x10", parameterChanges: "lookback\nx=1\nx=2" })).toEqual({
    draft: null,
    errors: [
      "Name the draft.", "State the planned capital.", "Loss tolerance is not an amount.",
      "\"lookback\" is not a parameter change. Write name=value.", "Parameter x is listed more than once."
    ]
  });
  expect(buildDeploymentDraft({ ...form, plannedCapital: "0" }).errors).toEqual(["Planned capital must be greater than zero."]);
});

it("explains a refusal from the server's own reasons, then the permission, then the fallback", () => {
  expect(draftErrorMessages(new ApiError({ path: "/x", status: 409, responseBody: JSON.stringify({ error: "The draft is at revision 2, not 1." }) }), "fallback"))
    .toEqual(["The draft is at revision 2, not 1."]);
  expect(draftErrorMessages(new ApiError({ path: "/x", status: 403, responseBody: "forbidden" }), "fallback"))
    .toEqual(["Recording a deployment draft needs permission to manage strategies."]);
  expect(draftErrorMessages(new Error("offline"), "fallback")).toEqual(["fallback"]);
});

it("reports the current gate findings and withholds edit actions for a read-only investigation", async () => {
  serve(fromRun(), { "dd-1": blocked });
  const onReview = vi.fn();
  render(<StrategyRunDeploymentDraftPanel runId="bt-1" mode="research" onReview={onReview} headingLevel={4} readOnly />);
  expect(screen.getByRole("heading", { level: 4, name: "Deployment drafts" })).toBeInTheDocument();
  await waitFor(() => expect(onReview).toHaveBeenCalledWith("bt-1", expect.arrayContaining([blocked.findings[0].summary])));
  expect(screen.queryByText("Revise or withdraw")).not.toBeInTheDocument();
  expect(screen.queryByText(/Draft a .* deployment from this run/)).not.toBeInTheDocument();
});

it("keeps a draft returned for a different source out of the selected run", async () => {
  serve(fromRun(), { "dd-1": { ...blocked, sourceRunId: "different" } });
  render(<StrategyRunDeploymentDraftPanel runId="bt-1" mode="research" />);
  expect(await screen.findByText(/draft from this run could not be read/)).toBeInTheDocument();
  expect(screen.queryByText(/No deployment has been drafted/)).not.toBeInTheDocument();
  expect(screen.queryByText("Revise or withdraw")).not.toBeInTheDocument();
});
