import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { StrategyRunMonitoring, StrategyRunObservation } from "@/types";
import { StrategyRunMonitoringPanel } from "./strategy-screen.run-monitoring";

function observation(overrides: Partial<StrategyRunObservation> = {}): StrategyRunObservation {
  return {
    observationId: "a1-2", runId: "paper-1", activationId: "a1", activationStartedAt: "2026-11-02T14:30:00Z", resumesRun: false, kind: "day-close",
    sequence: 2, sessionDate: "2026-11-02", observedAt: "2026-11-03T13:00:00Z", startingCapital: 100000, cash: 0, equity: 90000,
    describesWholeAccount: false, maxDrawdown: 10000, maxDrawdownFraction: 0.1, openPositions: 1, fillCount: 1, tradedNotional: 100000,
    fillPrincipal: 100000, commissions: 0, fillsWithReportedCommission: 1, eventsProcessed: 40, lastMarketEventAt: "2026-11-02T20:59:00Z",
    ordersPlaced: 3, ordersRefused: 2, ordersAwaitingApproval: 0, ordersWorking: 0, ...overrides
  };
}

function monitoring(overrides: Partial<StrategyRunMonitoring> = {}): StrategyRunMonitoring {
  return {
    runId: "paper-1", runMode: "Paper", strategyId: "s-1", strategyName: "Mean reversion", asOf: "2026-11-03T14:00:00Z",
    activity: { status: "active", detail: "The run is active. Its last market event was at 2026-11-03 13:59 UTC.", activationStartedAt: null, lastMarketEventAt: null, eventsProcessed: 41 },
    summary: "The run has fallen further than the loss tolerance it was approved under.",
    findings: [
      { code: "loss-tolerance-exceeded", severity: "act", summary: "The run has fallen further than the loss tolerance it was approved under.", detail: "Nothing was stopped: the tolerance is not an order limit.", since: "2026-11-03T13:00:00Z" },
      { code: "capital-differs", severity: "information", summary: "The run did not start with the planned capital.", detail: "A promotion does not apply the planned capital.", since: null }
    ],
    researchRunId: "bt-1", sameStrategyVersion: true,
    observed: { from: "2026-11-02", to: "2026-11-02", weekdays: 1, initialCapital: 100000, fillCount: 1, tradedNotional: 100000 },
    research: null,
    measures: [{ code: "max-drawdown", label: "Largest fall from a peak", unit: "fraction", research: 0.08, observed: 0.1, ratio: 1.25, lowerBound: null, upperBound: 0.08, reading: "above-range", detail: "Observed is 1.25x research." }],
    tolerance: { draftId: "dd-1", draftRevision: 1, lossTolerance: 8500, currency: "USD", plannedCapital: 250000, runCapital: 100000, maxDrawdown: 10000, exceeded: true },
    observations: [observation(), observation({ observationId: "a1-1", sequence: 1, kind: "opened", equity: 100000, maxDrawdown: 0, maxDrawdownFraction: 0, fillCount: 0 })],
    observationCount: 2, unreadableRecords: 0, method: "run-monitoring/2", authorityStatement: "This reading describes the run.", ...overrides
  };
}

function respondWith(body: unknown, status = 200) {
  const fetchMock = vi.fn(async (_url: RequestInfo | URL, _init?: RequestInit) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));
  vi.stubGlobal("fetch", fetchMock);
  return fetchMock;
}

afterEach(() => vi.unstubAllGlobals());

describe("StrategyRunMonitoringPanel", () => {
  it("marks the equity of an activation whose own book was not continued", async () => {
    respondWith(monitoring({ observations: [
      observation({ observationId: "a3-1", activationId: "a3", resumesRun: true, continuesRunBook: true }),
      observation({ observationId: "a2-1", activationId: "a2", resumesRun: true, runBookGap: "an order was still open." })
    ] }));
    render(<StrategyRunMonitoringPanel runId="paper-1" />);

    const table = await screen.findByRole("table", { name: "Observations, newest first" });
    const [, continued, restarted] = within(table).getAllByRole("row");
    expect(continued).not.toHaveTextContent("Without earlier holdings");
    expect(restarted).toHaveTextContent("Without earlier holdings");
  });

  it("shows a passed tolerance with its figures, when it arose, and the observations behind it", async () => {
    const fetchMock = respondWith(monitoring());
    render(<StrategyRunMonitoringPanel runId="paper-1" />);

    const finding = await screen.findByRole("listitem", { name: "Limit passed: The run has fallen further than the loss tolerance it was approved under." });
    expect(finding).toHaveTextContent("Nothing was stopped");
    expect(finding).toHaveTextContent(/Since .*2026/);
    expect(String(fetchMock.mock.calls[0][0])).toBe("/api/workstation/runs/paper-1/monitoring");
    // "Running" alone is the design system's word for a job in progress and takes its warning colour.
    expect(screen.getByText("Engine running it").closest("[data-severity]")).toHaveAttribute("data-severity", "ready");
    const tolerance = screen.getByText("Stated loss tolerance").closest("dl")!;
    expect(tolerance).toHaveTextContent("8,500.00");
    expect(tolerance).toHaveTextContent("10,000.00");
    expect(tolerance).toHaveTextContent("Passed");
    expect(tolerance).toHaveTextContent("Warn only");
    expect(screen.getByRole("list", { name: "Behaviour so far compared with the backtest" })).toHaveTextContent("Above range");
    const table = screen.getByRole("table", { name: "Observations, newest first" });
    expect(within(table).getByText("Day close")).toBeInTheDocument();
    expect(within(table).getByText("10,000.00 (10%)")).toBeInTheDocument();
    expect(within(table).getAllByText("2 of 3")).toHaveLength(2);
  });

  it("shows that the draft asks for a pause", async () => {
    respondWith(monitoring({ tolerance: { ...monitoring().tolerance, onExceeded: "pause" } }));
    render(<StrategyRunMonitoringPanel runId="paper-1" />);

    expect((await screen.findByText("When passed")).parentElement).toHaveTextContent("Pause the run");
  });

  it("names a fall that was not measured and does not show it as zero or as within the tolerance", async () => {
    respondWith(monitoring({ tolerance: { ...monitoring().tolerance, maxDrawdown: null, exceeded: null }, findings: [], measures: [] }));
    render(<StrategyRunMonitoringPanel runId="paper-1" />);

    const tolerance = (await screen.findByText("Stated loss tolerance")).closest("dl")!;
    expect(tolerance).toHaveTextContent(VALUE_STATE_LABELS.unavailable);
    expect(tolerance).toHaveTextContent("Cannot be read");
    expect(tolerance).not.toHaveTextContent("Not passed");
  });

  it("leaves an ended run's measures to the comparison made from its own result", async () => {
    respondWith(monitoring({ activity: { ...monitoring().activity, status: "ended", detail: "The run ended on 2026-11-20." } }));
    render(<StrategyRunMonitoringPanel runId="paper-1" />);

    expect(await screen.findByText("The run ended on 2026-11-20.")).toBeInTheDocument();
    expect(screen.queryByRole("list", { name: "Behaviour so far compared with the backtest" })).not.toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Observations, newest first" })).toBeInTheDocument();
  });

  it("says a failed or malformed reading is not a healthy run, and can be read again", async () => {
    respondWith({ error: "down" }, 500);
    render(<StrategyRunMonitoringPanel runId="paper-1" />);
    expect(await screen.findByText(/This does not mean the run is healthy/)).toBeInTheDocument();

    respondWith({ runId: "paper-1" });
    await userEvent.click(screen.getByRole("button", { name: "Read again" }));
    expect(await screen.findByText(/could not be read\. This does not mean the run is healthy/)).toBeInTheDocument();

    respondWith(monitoring());
    await userEvent.click(screen.getByRole("button", { name: "Read again" }));
    expect(await screen.findByText("Engine running it")).toBeInTheDocument();
  });
});

it("preserves the observation offset and ticks and rejects a different activation", async () => {
  const observedAt = "2026-11-03T13:00:00.1234567-07:00";
  respondWith(monitoring({ observations: [observation({ observedAt })] }));
  render(<StrategyRunMonitoringPanel runId="paper-1" />);
  await userEvent.selectOptions(await screen.findByRole("combobox", { name: /Investigate/ }), "o:a1-2");
  const get = respondWith({
    runId: "paper-1", strategyId: "s-1", runMode: "Paper", asOf: observedAt, observationId: "a1-2",
    activationId: "different", sequence: 2, orders: [], currentRunJournals: [], coverage: []
  });
  await userEvent.click(screen.getByRole("button", { name: "Read evidence" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("Evidence unavailable");
  expect(String(get.mock.calls[0][0])).toBe("/api/workstation/runs/paper-1/accounting-evidence?asOf=2026-11-03T13%3A00%3A00.1234567-07%3A00&observationId=a1-2");
  expect(screen.getByText("Engine running it")).toBeInTheDocument();
});

it("shows a retained failed commission independently of a zero-fill restart", async () => {
  respondWith(monitoring({ observations: [observation({ resumesRun: true, fillCount: 0 })] }));
  render(<StrategyRunMonitoringPanel runId="paper-1" />);
  const read = await screen.findByRole("button", { name: "Read evidence" });
  const get = respondWith({
    runId: "paper-1", strategyId: "s-1", runMode: "Paper", asOf: null, observationId: null,
    activationId: null, sequence: null, orders: [], currentRunJournals: [], statementAllocations: [], coverage: [],
    currentCommissions: [{ orderId: "O1", attemptId: "A1", fillId: "F2", tradeJournalId: "J2",
      tradeShares: "30", fullyBookedShares: "0", currency: "USD", expectedCommission: "1.50",
      postedCommission: "0", outstandingCommission: "1.50", handoff: "Failed", journalCash: "-330", expectedCash: "-331.50" }]
  });
  await userEvent.click(read);
  await userEvent.click(await screen.findByText(/Outstanding commission 1.50 USD/));
  expect(screen.getByText(/Expected cash -331.50/)).toHaveTextContent("Journal cash -330 USD");
  expect(screen.getByText(/Trade shares 30/)).toHaveTextContent("Fully booked shares 0");
  expect(get).toHaveBeenCalledTimes(1);
});

it("keeps the unposted 30 shares distinct from the working remainder", async () => {
  respondWith(monitoring());
  render(<StrategyRunMonitoringPanel runId="paper-1" />);
  const read = await screen.findByRole("button", { name: "Read evidence" });
  const binding = { orderId: "O1", attemptId: "A1", bookId: "book", periodId: "p", currency: "USD" };
  const recordedAt = "2026-11-03T13:00:00Z";
  respondWith({
    runId: "paper-1", strategyId: "s-1", runMode: "Paper", asOf: null, observationId: null,
    activationId: null, sequence: null, currentRunJournals: [], statementAllocations: [], coverage: [],
    orders: [{ ...binding, ordered: "100", executed: "70", potentiallyWorking: "30", obligations: [],
      recordedAt, symbol: "ABC", fills: [{ eventId: "e1", fillId: "F1", quantity: "40", recordedAt },
        { eventId: "e2", fillId: "F2", quantity: "30", recordedAt }] }],
    currentCommissions: [
      { ...binding, fillId: "F1", tradeJournalId: "J1", tradeShares: "40", fullyBookedShares: "40",
        outstandingCommission: "0", handoff: "Acknowledged", journalCash: "-402", expectedCash: "-402" },
      { ...binding, fillId: "F2", tradeJournalId: "J2", tradeShares: "30", fullyBookedShares: "0",
        outstandingCommission: "1.50", handoff: "Failed", journalCash: "-330", expectedCash: "-331.50" }]
  });
  await userEvent.click(read);
  await userEvent.click(await screen.findByText(/100 ABC/));
  expect(screen.getByText(/Effective trade shares 70/)).toHaveTextContent("Fully booked 40 · Posting incomplete 30");
  expect(screen.getByText(/Executed 70/)).toHaveTextContent("Potentially working 30");
  expect(screen.getByText(/Expected cash -733.50/)).toHaveTextContent("Journal cash -732 USD");
});

it("keeps a scoped pending commission separate from booking and historical evidence", async () => {
  respondWith(monitoring());
  render(<StrategyRunMonitoringPanel runId="paper-1" />);
  const read = await screen.findByRole("button", { name: "Read evidence" });
  respondWith({
    runId: "paper-1", strategyId: "s-1", runMode: "Paper", accountId: "account", asOf: null,
    observationId: null, activationId: null, sequence: null, currentRunJournals: [], statementAllocations: [], coverage: [],
    currentCommissions: [],
    orders: [{ orderId: "O1", attemptId: "attempt", environment: "local-paper", symbol: "ABC", side: "Buy",
      status: "PartiallyFilled", ordered: "100", executed: "70", potentiallyWorking: "30", cancelled: null,
      admissionEventId: "admission", recordedAt: "2026-11-03T13:00:00Z", obligations: [],
      fills: [{ fillId: "F2", eventId: "F2", recordedAt: "2026-11-03T13:00:00Z", quantity: "30",
        unit: "shares", price: "11", commission: "1.50", fees: null,
        currentHandoff: { status: "Pending", bookId: "book", periodId: "period", acceptedAt: "2026-11-03T13:00:00Z",
          acknowledgedAt: null, confirmedJournalIds: [], outstandingCommission: "1.50", currency: "USD" } }] }]
  });
  await userEvent.click(read);
  expect(await screen.findByText(/Observed outstanding commission: USD 1\.50/)).toBeInTheDocument();
  expect(screen.getByText(/Current handoff · Pending/)).toBeInTheDocument();
  expect(screen.getByText(/Booking and settlement remain unverified/)).toBeInTheDocument();
  expect(screen.queryByText(/Historically acknowledged/)).not.toBeInTheDocument();
});

it("binds trade differences to one statement selection and clears stale rows", async () => {
  respondWith(monitoring());
  render(<StrategyRunMonitoringPanel runId="paper-1" />);
  const input = await screen.findByRole("textbox", { name: /Statement run ID/ });
  await userEvent.type(input, "S1");
  const binding = { orderId: "O1", attemptId: "A1", fillId: "F2", bookId: "B", periodId: "P", currency: "USD" };
  const recordedAt = "2026-12-31T23:00:00Z";
  const get = respondWith({
    runId: "paper-1", strategyId: "s-1", runMode: "Paper", asOf: null, observationId: null,
    activationId: null, sequence: null, currentRunJournals: [], coverage: [],
    orders: [{ ...binding, recordedAt, obligations: [], fills: [{ fillId: "F2", recordedAt }] }],
    currentCommissions: [{ ...binding, tradeJournalId: "J2", handoff: "Failed", outstandingCommission: "1.50" }],
    statementAllocations: [{ ...binding, journalId: "J2", completedAt: recordedAt, statementRunId: "S1",
      rowReference: "S1:2", statementAmount: "-300", ledgerAmount: "-330", ledgerMinusStatement: "-30",
      breakId: "break2", caseId: "case:break2", tolerance: "0.01" }]
  });
  await userEvent.click(screen.getByRole("button", { name: "Read evidence" }));
  await userEvent.click(await screen.findByText(/Amount break · Difference -30 USD/));
  expect(String(get.mock.calls[0]?.[0])).toContain("statementRunId=S1");
  expect(screen.getByText(/Ledger -330 · Statement -300/)).toHaveTextContent("Tolerance 0.01 USD");
  expect(screen.getByText(/Original case case:break2/)).toBeInTheDocument();
  await userEvent.type(input, "2");
  expect(screen.queryByText(/Amount break/)).not.toBeInTheDocument();
  await userEvent.click(screen.getByRole("button", { name: "Read evidence" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("Evidence unavailable");
});

it("does not report an active engine from a different run ID", async () => {
  respondWith(monitoring({ runId: "paper-2" }));
  render(<StrategyRunMonitoringPanel runId="paper-1" />);
  expect(await screen.findByText(/could not be read/)).toBeInTheDocument();
  expect(screen.queryByText("Engine running it")).not.toBeInTheDocument();
});
