import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import type { StrategyDecisionTimeline, StrategyDecisionTimelineItem } from "@/types/strategy-decision-timeline";
import { StrategyRunDecisionTimelinePanel } from "./strategy-screen.decision-timeline";
import { decisionStepStatus, decisionTimelinePage } from "./strategy-screen.decision-timeline.view-model";

function item(overrides: Partial<StrategyDecisionTimelineItem> = {}): StrategyDecisionTimelineItem {
  return {
    signalId: "sig-1", subjectId: "SPY", outcome: "Enter", decidedAt: "2026-11-10T15:00:00Z", intendedQuantity: 10,
    referencePrice: 101, orderId: "order-1", clientOrderId: "mlt-paper-1-order1", intentId: "order-1",
    conditions: [{ ruleId: "price-gate", reasonCode: "ENTRY_GATE_PASSED", explanation: "Price gate `PRICE > 100` passed (PRICE=101)", severity: "Info", evidence: ["PRICE=101"] }],
    steps: [
      { stage: "signal", status: "retained", occurredAt: "2026-11-10T15:00:00Z", title: "Enter SPY", source: "StrategyDecisionTrace" },
      { stage: "intent", status: "retained", occurredAt: "2026-11-10T15:00:00Z", title: "Governed order intent submitted", references: { clientOrderId: "mlt-paper-1-order1" } },
      { stage: "risk", status: "not-retained", occurredAt: null, title: "No risk verdict retained", detail: "The execution audit retains warnings and rejections; a clean pass can leave no record." },
      { stage: "broker", status: "retained", occurredAt: "2026-11-10T15:00:01Z", title: "OrderSubmitted: Filled", references: { auditId: "audit-1" } },
      { stage: "fill", status: "retained", occurredAt: "2026-11-10T15:00:01Z", title: "Filled 10 SPY at 101", references: { fillId: "fill-1" } },
      { stage: "posting", status: "not-retained", occurredAt: null, title: "No posting retained for this fill", references: { fillId: "fill-1" } }
    ],
    ...overrides
  };
}

function timeline(overrides: Partial<StrategyDecisionTimeline> = {}): StrategyDecisionTimeline {
  return {
    runId: "paper-1", mode: "Paper", traceRetained: true, totalDecisions: 1, offset: 0, limit: 25, decisions: [item()],
    truncated: false, truncationNote: null, unreadableLines: 0, coverageNote: "Retained evidence only.", ...overrides
  };
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

afterEach(() => vi.unstubAllGlobals());

describe("decisionTimelinePage", () => {
  it("pages forward and back over the server's total", () => {
    const decisions = Array.from({ length: 25 }, (_, index) => item({ signalId: `sig-${index}` }));
    const first = decisionTimelinePage(timeline({ totalDecisions: 60, decisions }));
    expect(first.summary).toBe("Decisions 1–25 of 60");
    expect(first.canGoBack).toBe(false);
    expect(first.canGoForward).toBe(true);
    expect(first.nextOffset).toBe(25);

    const last = decisionTimelinePage(timeline({ totalDecisions: 60, offset: 50, decisions: decisions.slice(0, 10) }));
    expect(last.summary).toBe("Decisions 51–60 of 60");
    expect(last.canGoForward).toBe(false);
    expect(last.previousOffset).toBe(25);
  });

  it("raises every reason the page may be incomplete", () => {
    const page = decisionTimelinePage(timeline({ traceRetained: false, totalDecisions: 0, decisions: [], truncated: true, truncationNote: "Cap reached.", unreadableLines: 2 }));
    expect(page.summary).toBe("No decisions retained.");
    expect(page.notices).toEqual([
      expect.stringContaining("retained no decision trace"),
      "Cap reached.",
      "2 retained trace line(s) could not be read and are not shown."
    ]);
  });

  it("says when the run's trace does not name the order it was opened for", () => {
    const page = decisionTimelinePage(timeline({ totalDecisions: 0, decisions: [] }), { clientOrderId: "mlt-paper-1-other" });
    expect(page.summary).toBe("No retained decision placed order mlt-paper-1-other.");
    expect(page.notices).toEqual([expect.stringContaining("do not name order mlt-paper-1-other")]);

    const untraced = decisionTimelinePage(timeline({ traceRetained: false, totalDecisions: 0, decisions: [] }), { clientOrderId: "mlt-paper-1-other" });
    expect(untraced.summary).toBe("No decisions retained.");
    expect(untraced.notices).toEqual([expect.stringContaining("retention policy removed the trace")]);
  });

  it("never reads an unknown step status as retained", () => {
    expect(decisionStepStatus("not-retained")).toEqual({ label: "Not retained", severity: "action" });
    expect(decisionStepStatus("something-new")).toEqual({ label: "something-new", severity: "info" });
  });
});

describe("StrategyRunDecisionTimelinePanel", () => {
  it("shows each stage of a decision, including the links that are not retained", async () => {
    const fetchMock = vi.fn().mockResolvedValue(json(timeline()));
    vi.stubGlobal("fetch", fetchMock);

    render(<StrategyRunDecisionTimelinePanel runId="paper-1" />);

    const path = await screen.findByRole("list", { name: "Path from Enter SPY decision to posting" });
    const steps = within(path).getAllByRole("listitem");
    expect(steps).toHaveLength(6);
    expect(within(steps[2]!).getByText("Risk verdict")).toBeInTheDocument();
    expect(within(steps[2]!).getByText("Not retained")).toBeInTheDocument();
    expect(within(steps[2]!).getByText(/clean pass can leave no record/)).toBeInTheDocument();
    expect(within(steps[4]!).getByText("fill-1")).toBeInTheDocument();
    expect(within(steps[5]!).getByText("Not retained")).toBeInTheDocument();
    expect(screen.getByText("ENTRY_GATE_PASSED")).toBeInTheDocument();
    expect(String(fetchMock.mock.calls[0]![0])).toContain("/api/workstation/runs/paper-1/decision-timeline?offset=0&limit=25");
  });

  it("asks for the decision behind one order when opened for that order", async () => {
    const fetchMock = vi.fn().mockResolvedValue(json(timeline()));
    vi.stubGlobal("fetch", fetchMock);

    render(<StrategyRunDecisionTimelinePanel runId="paper-1" clientOrderId="mlt-paper-1-order1" />);

    expect(await screen.findByRole("heading", { name: "Decision behind order mlt-paper-1-order1" })).toBeInTheDocument();
    await screen.findByRole("list", { name: "Path from Enter SPY decision to posting" });
    expect(String(fetchMock.mock.calls[0]![0]))
      .toContain("/api/workstation/runs/paper-1/decision-timeline?clientOrderId=mlt-paper-1-order1&offset=0&limit=25");
  });

  it("requests the next page from the server instead of loading the whole run", async () => {
    const fetchMock = vi.fn()
      .mockResolvedValueOnce(json(timeline({ totalDecisions: 30, decisions: [item()] , limit: 25 })))
      .mockResolvedValueOnce(json(timeline({ totalDecisions: 30, offset: 25, decisions: [item({ signalId: "sig-26", subjectId: "QQQ" })] })));
    vi.stubGlobal("fetch", fetchMock);
    const user = userEvent.setup();

    render(<StrategyRunDecisionTimelinePanel runId="paper-1" />);
    await screen.findByText("Decisions 1–1 of 30");
    await user.click(screen.getByRole("button", { name: "Next" }));

    await screen.findByRole("list", { name: "Path from Enter QQQ decision to posting" });
    expect(String(fetchMock.mock.calls[1]![0])).toContain("offset=1&limit=25");
  });

  it("says when the run retained no trace", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(json(timeline({ traceRetained: false, totalDecisions: 0, decisions: [] }))));

    render(<StrategyRunDecisionTimelinePanel runId="paper-1" />);

    expect(await screen.findByText(/retained no decision trace/)).toBeInTheDocument();
    expect(screen.getByText("No decisions retained.")).toBeInTheDocument();
  });

  it("shows the truncation note above the decisions it still lists", async () => {
    const note = "The run reached its retention cap of 67108864 byte(s) of decision history. Decisions and decision changes recorded after this point are not retained.";
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(json(timeline({ truncated: true, truncationNote: note, unreadableLines: 1 }))));

    render(<StrategyRunDecisionTimelinePanel runId="paper-1" />);

    const panel = await screen.findByRole("region", { name: "Decision timeline" });
    const notice = await within(panel).findByText(note);
    expect(notice).toHaveAttribute("role", "status");
    expect(within(panel).getByText("1 retained trace line(s) could not be read and are not shown.")).toBeInTheDocument();
    expect(within(panel).getByRole("list", { name: "Path from Enter SPY decision to posting" })).toBeInTheDocument();
  });

  it("falls back to a generic truncation notice when the server gives no note", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(json(timeline({ truncated: true, truncationNote: null }))));

    render(<StrategyRunDecisionTimelinePanel runId="paper-1" />);

    expect(await screen.findByText(/reached its decision trace retention cap/)).toBeInTheDocument();
  });

  it("reports a failed read instead of an empty timeline", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(json({ title: "Not found" }, 404)));

    render(<StrategyRunDecisionTimelinePanel runId="missing" />);

    await waitFor(() => expect(screen.getByText(/decision timeline could not be loaded/)).toBeInTheDocument());
    expect(screen.queryByText("No decisions retained.")).not.toBeInTheDocument();
  });
});
