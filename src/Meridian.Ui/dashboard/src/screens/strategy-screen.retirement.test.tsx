import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { ApiError } from "@/lib/api-errors";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { StrategyRunPostMortem } from "@/types/strategy-governance-evidence";
import { StrategyRunRetirementPanel } from "./strategy-screen.retirement";
import {
  buildPostMortemFields,
  isDefiniteRetirementRefusal,
  postMortemFiguresNote,
  readPostMortemFromRefusal,
  RETIREMENT_REASON_CODES,
  retirementBlocker
} from "./strategy-screen.retirement.view-model";

function postMortem(overrides: Partial<StrategyRunPostMortem> = {}): StrategyRunPostMortem {
  return {
    postMortemId: "pm-1", runId: "run-paper-7", strategyId: "strat-1", strategyName: "Reversal", runMode: "Paper",
    strategyArtifactId: "sa1-abc", tenantId: null, companyId: null,
    reasonCode: "Decay", reasonText: "Hit rate fell by half over six weeks.", retiredBy: "ops-user",
    retiredAt: "2026-12-01T10:00:00Z", stoppedByRetirement: true, stopOperationId: "op-9",
    theses: [{
      thesisId: "th-1", title: "Short-horizon reversal", revision: 1, relation: "candidate-version", candidateId: "c-1",
      candidateRunId: "bt-1", candidateLabel: null, rationale: "Liquidity providers are paid.", invalidatedBy: null,
      latestConclusion: "not-supported", detail: ""
    }],
    expectedBehaviour: {
      runId: "run-paper-7", runMode: "Paper", status: "no-realized-result", promotionId: "promo-1", envelope: null, comparison: null,
      detail: "The run retained no result to read against the envelope."
    },
    realized: {
      startedAt: "2026-11-01T00:00:00Z", endedAt: "2026-12-01T10:00:00Z", terminalStatus: "Stopped",
      netPnl: -1250.5, totalReturn: -0.0125, maxDrawdown: 2100, sharpeRatio: -0.4, fillCount: 42, totalCommissions: 84
    },
    ...overrides
  };
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

afterEach(() => vi.unstubAllGlobals());

describe("retirement rules", () => {
  it("offers the server's taxonomy in its order and needs a reason and the operator's words", () => {
    expect(RETIREMENT_REASON_CODES).toEqual(["Decay", "Data", "ExecutionCost", "Capacity", "Operator", "Other"]);
    expect(retirementBlocker("", "Edge decayed.")).toBe("Choose why the run is being retired.");
    expect(retirementBlocker("Other", "   ")).toBe("Say in your own words why the run is being retired.");
    expect(retirementBlocker("Decay", "x".repeat(4001))).toBe("Keep the reason within 4,000 characters.");
    expect(retirementBlocker("Decay", " Edge decayed. ")).toBeNull();
  });

  it("reads the earlier post-mortem a conflict sent back and nothing from other refusals", () => {
    const earlier = postMortem();
    const conflict = new ApiError({ path: "/x", status: 409, detail: "The run was already retired.", responseBody: JSON.stringify({ error: "already", postMortem: earlier }) });
    expect(readPostMortemFromRefusal(conflict)).toEqual(earlier);
    expect(readPostMortemFromRefusal(new ApiError({ path: "/x", status: 409, responseBody: JSON.stringify({ error: "open" }) }))).toBeNull();
    expect(readPostMortemFromRefusal(new ApiError({ path: "/x", status: 400, responseBody: JSON.stringify({ postMortem: earlier }) }))).toBeNull();
    expect(readPostMortemFromRefusal(new Error("network"))).toBeNull();
  });

  it("treats only a client refusal as proof the run was not retired", () => {
    for (const status of [400, 401, 403, 404, 409, 422, 429]) {
      expect(isDefiniteRetirementRefusal(new ApiError({ path: "/x", status }))).toBe(true);
    }
    for (const status of [408, 500, 502, 503, 504]) {
      expect(isDefiniteRetirementRefusal(new ApiError({ path: "/x", status }))).toBe(false);
    }
    expect(isDefiniteRetirementRefusal(new TypeError("Failed to fetch"))).toBe(false);
  });

  it("states what was realized and never shows an absent figure as zero", () => {
    const fields = Object.fromEntries(buildPostMortemFields(postMortem()).map((field) => [field.label, field.value]));
    expect(fields.Reason).toBe("Edge decayed");
    expect(fields.Stop).toBe("The run was open and the retirement stopped it (operation op-9).");
    expect(fields["Net P&L"]).toBe("-$1,250.50");
    expect(fields.Fills).toBe("42");

    const withheld = postMortem({ stoppedByRetirement: false, stopOperationId: null, realized: { ...postMortem().realized, netPnl: null, totalReturn: null, maxDrawdown: null, sharpeRatio: null, totalCommissions: null } });
    const withheldFields = Object.fromEntries(buildPostMortemFields(withheld).map((field) => [field.label, field.value]));
    expect(withheldFields["Net P&L"]).toBe(VALUE_STATE_LABELS.unavailable);
    expect(withheldFields.Stop).toBe("The run had already ended.");
    expect(postMortemFiguresNote(withheld)).toMatch(/^Net figures are not available/);
    expect(postMortemFiguresNote(postMortem())).toBeNull();
  });
});

describe("StrategyRunRetirementPanel", () => {
  it("retires a run only after a reason, the operator's words and a separate confirmation", async () => {
    const user = userEvent.setup();
    const fetchMock = vi.fn()
      .mockResolvedValueOnce(json({}, 404))
      .mockResolvedValueOnce(json(postMortem()));
    vi.stubGlobal("fetch", fetchMock);
    render(<StrategyRunRetirementPanel runId="run-paper-7" runMode="Paper" />);
    const panel = screen.getByRole("region", { name: "Retirement" });

    await user.click(await within(panel).findByRole("button", { name: "Retire this run…" }));
    const review = within(panel).getByRole("button", { name: "Review retirement" });
    expect(review).toBeDisabled();
    await user.selectOptions(within(panel).getByLabelText("Reason"), "Decay");
    expect(within(panel).getByText("Realized behaviour drifted away from the research.")).toBeInTheDocument();
    expect(review).toBeDisabled();
    await user.type(within(panel).getByLabelText("In your own words"), "  Hit rate fell by half over six weeks. ");
    await user.click(review);

    // Nothing is sent until the retirement is confirmed.
    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(within(panel).getByText(/is permanent: it is not promoted again\. If the run is still open it is stopped first/)).toBeInTheDocument();
    expect(within(panel).getByLabelText("Reason")).toBeDisabled();
    await user.click(within(panel).getByRole("button", { name: "Confirm retirement" }));

    const [path, init] = fetchMock.mock.calls[1]!;
    expect(path).toBe("/api/workstation/runs/run-paper-7/retirement");
    expect(init.method).toBe("POST");
    expect(JSON.parse(init.body as string)).toEqual({ reasonCode: "Decay", reasonText: "Hit rate fell by half over six weeks." });
    const view = await within(panel).findByRole("group", { name: "Post-mortem of run run-paper-7" });
    expect(view).toHaveTextContent("Hit rate fell by half over six weeks.");
    expect(within(view).getByRole("list", { name: "Investment theses at retirement" })).toHaveTextContent("Short-horizon reversal (latest conclusion: Not supported)");
    expect(view).toHaveTextContent("The run retained no result to read against the envelope.");
    expect(within(panel).queryByRole("button", { name: "Retire this run…" })).not.toBeInTheDocument();
  });

  it("goes back to the form without sending anything and keeps the form after a refusal", async () => {
    const user = userEvent.setup();
    const fetchMock = vi.fn()
      .mockResolvedValueOnce(json({}, 404))
      .mockResolvedValueOnce(json({ error: "The run is still open and this host cannot stop it. Stop the run, then retire it.", errors: [] }, 409));
    vi.stubGlobal("fetch", fetchMock);
    render(<StrategyRunRetirementPanel runId="run-live-2" runMode="Live" />);

    await user.click(await screen.findByRole("button", { name: "Retire this run…" }));
    await user.selectOptions(screen.getByLabelText("Reason"), "Operator");
    await user.type(screen.getByLabelText("In your own words"), "Risk appetite changed.");
    await user.click(screen.getByRole("button", { name: "Review retirement" }));
    await user.click(screen.getByRole("button", { name: "Back" }));
    expect(screen.getByLabelText("Reason")).toBeEnabled();
    expect(fetchMock).toHaveBeenCalledTimes(1);

    await user.click(screen.getByRole("button", { name: "Review retirement" }));
    await user.click(screen.getByRole("button", { name: "Confirm retirement" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("The run was not retired: The run is still open and this host cannot stop it");
    expect(screen.getByLabelText("In your own words")).toHaveValue("Risk appetite changed.");
    expect(screen.getByRole("button", { name: "Review retirement" })).toBeEnabled();
  });

  it("shows the earlier post-mortem when the run was already retired by another request", async () => {
    const user = userEvent.setup();
    const earlier = postMortem({ reasonText: "Retired by a colleague.", theses: [], expectedBehaviour: null });
    vi.stubGlobal("fetch", vi.fn()
      .mockResolvedValueOnce(json({}, 404))
      .mockResolvedValueOnce(json({ error: "The run was retired by another request at the same time.", errors: [], postMortem: earlier }, 409)));
    render(<StrategyRunRetirementPanel runId="run-paper-7" runMode="Paper" />);

    await user.click(await screen.findByRole("button", { name: "Retire this run…" }));
    await user.selectOptions(screen.getByLabelText("Reason"), "Data");
    await user.type(screen.getByLabelText("In your own words"), "Feed is unreliable.");
    await user.click(screen.getByRole("button", { name: "Review retirement" }));
    await user.click(screen.getByRole("button", { name: "Confirm retirement" }));

    const view = await screen.findByRole("group", { name: "Post-mortem of run run-paper-7" });
    expect(view).toHaveTextContent("Retired by a colleague.");
    expect(view).toHaveTextContent("No investment thesis was linked to the run when it was retired.");
    expect(view).toHaveTextContent("No envelope reading was recorded with the retirement.");
    expect(screen.getByRole("alert")).toHaveTextContent("retired by another request");
  });

  async function confirmRetirement(user: ReturnType<typeof userEvent.setup>) {
    await user.click(await screen.findByRole("button", { name: "Retire this run…" }));
    await user.selectOptions(screen.getByLabelText("Reason"), "Decay");
    await user.type(screen.getByLabelText("In your own words"), "Edge decayed.");
    await user.click(screen.getByRole("button", { name: "Review retirement" }));
    await user.click(screen.getByRole("button", { name: "Confirm retirement" }));
  }

  it("tells the screen to reload once a retirement succeeded", async () => {
    const user = userEvent.setup();
    const onRetired = vi.fn();
    vi.stubGlobal("fetch", vi.fn()
      .mockResolvedValueOnce(json({}, 404))
      .mockResolvedValueOnce(json(postMortem())));
    render(<StrategyRunRetirementPanel runId="run-paper-7" runMode="Paper" onRetired={onRetired} />);

    await confirmRetirement(user);

    await screen.findByRole("group", { name: "Post-mortem of run run-paper-7" });
    expect(onRetired).toHaveBeenCalledTimes(1);
  });

  it("does not call a lost answer a refusal: it reads the retirement again and shows the run retired", async () => {
    const user = userEvent.setup();
    const onRetired = vi.fn();
    const fetchMock = vi.fn()
      .mockResolvedValueOnce(json({}, 404))
      .mockRejectedValueOnce(new TypeError("Failed to fetch"))
      .mockResolvedValueOnce(json(postMortem()));
    vi.stubGlobal("fetch", fetchMock);
    render(<StrategyRunRetirementPanel runId="run-live-2" runMode="Live" onRetired={onRetired} />);

    await confirmRetirement(user);

    expect(await screen.findByRole("group", { name: "Post-mortem of run run-paper-7" })).toBeInTheDocument();
    const alert = screen.getByRole("alert");
    expect(alert).toHaveTextContent("The answer to the retirement was lost");
    expect(alert).toHaveTextContent("but the run is retired");
    expect(alert).not.toHaveTextContent("was not retired");
    expect(fetchMock.mock.calls[2]![1]?.method ?? "GET").toBe("GET");
    expect(onRetired).toHaveBeenCalledTimes(1);
  });

  it("says the run was not retired after a lost answer only when reading it again finds no retirement", async () => {
    const user = userEvent.setup();
    vi.stubGlobal("fetch", vi.fn()
      .mockResolvedValueOnce(json({}, 404))
      .mockRejectedValueOnce(new TypeError("Failed to fetch"))
      .mockResolvedValueOnce(json({}, 404)));
    render(<StrategyRunRetirementPanel runId="run-paper-7" runMode="Paper" />);

    await confirmRetirement(user);

    expect(await screen.findByRole("alert")).toHaveTextContent("The run was not retired: Failed to fetch.");
    expect(screen.getByRole("button", { name: "Review retirement" })).toBeEnabled();
  });

  it("says the outcome is unknown when the server failed and the retirement cannot be read again", async () => {
    const user = userEvent.setup();
    const onRetired = vi.fn();
    vi.stubGlobal("fetch", vi.fn()
      .mockResolvedValueOnce(json({}, 404))
      .mockResolvedValueOnce(json({ title: "Upstream timed out." }, 504))
      .mockRejectedValueOnce(new TypeError("Failed to fetch")));
    render(<StrategyRunRetirementPanel runId="run-live-2" runMode="Live" onRetired={onRetired} />);

    await confirmRetirement(user);

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent(/^Whether the run was retired is not known: /);
    expect(alert).toHaveTextContent("Refresh before acting on this run.");
    expect(alert).not.toHaveTextContent("was not retired");
    expect(onRetired).not.toHaveBeenCalled();
    expect(screen.getByLabelText("In your own words")).toHaveValue("Edge decayed.");
  });

  it("shows a retained post-mortem without offering to retire again, and an error without offering to retire", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValueOnce(json(postMortem())));
    const { unmount } = render(<StrategyRunRetirementPanel runId="run-paper-7" runMode="Paper" />);
    expect(await screen.findByRole("group", { name: "Post-mortem of run run-paper-7" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Retire this run…" })).not.toBeInTheDocument();
    unmount();

    vi.stubGlobal("fetch", vi.fn().mockResolvedValueOnce(json({ title: "Run retirement services are not registered." }, 501)));
    render(<StrategyRunRetirementPanel runId="run-paper-7" runMode="Paper" />);
    expect(await screen.findByText(/^Whether this run was retired could not be read: /)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Retire this run…" })).not.toBeInTheDocument();
  });
});
