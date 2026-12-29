import { BrowserRouter, Route, Routes } from "react-router-dom";
import { getExecutionJournalEntries, getLedgerBooks, getLedgerPeriodJournalEntries } from "@/lib/ledger-reports-api";
import type { LedgerBook } from "@/types";
import { JournalEntryDetailScreen } from "./journal-entry-detail-screen";
import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { getJournal, getJournalOrder, getJournalSummary, type JournalOrder } from "@/lib/api/execution-workflows.api";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import { ExecutionJournalPanel } from "./trading-screen.journal";

vi.mock("@/lib/ledger-reports-api", async load => ({
  ...await load<typeof import("@/lib/ledger-reports-api")>(),
  getExecutionJournalEntries: vi.fn(), getLedgerBooks: vi.fn(), getLedgerPeriodJournalEntries: vi.fn()
}));

vi.mock("@/lib/api/execution-workflows.api", () => ({
  getJournal: vi.fn(),
  getJournalOrder: vi.fn(),
  getJournalSummary: vi.fn(),
}));

const accountId = "8c6b0029-9422-4961-ad61-a0ab6cbb242d";
const recordedAt = "2026-11-10T15:00:00Z";
const fill: JournalOrder = {
  orderId: "reused", attemptId: "routed", accountId, scope: "paper", symbol: "SPY", side: "Buy", status: "Filled",
  quantity: 1, filledQuantity: 1, createdAt: recordedAt, updatedAt: recordedAt,
  events: [{ eventId: "fill", kind: "Fill", recordedAt, detail: "Filled SPY attempt" }],
};
const refusal: JournalOrder = {
  ...fill, attemptId: "refused", symbol: "AAPL", status: "Rejected", filledQuantity: 0,
  events: [{ eventId: "refusal", kind: "Rejected", recordedAt, detail: "Refused AAPL attempt" }],
};

describe("ExecutionJournalPanel", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(getLedgerBooks).mockResolvedValue([]);
    window.history.replaceState(null, "", "/");
    vi.mocked(getJournal).mockResolvedValue([fill, refusal]);
    vi.mocked(getJournalSummary).mockResolvedValue({ orders: 2, fills: 1, coverage: "incomplete", method: "FIFO" });
  });

  afterEach(() => vi.useRealTimers());

  it("filters interrupted paper attempts and keeps their original time, origin and filled quantity visible", async () => {
    const restart = "2026-11-11T09:30:00Z";
    const order: JournalOrder = {
      ...fill, status: "Interrupted", scope: "local-paper:paper", quantity: 5, filledQuantity: 2, updatedAt: restart,
      events: [{ eventId: "interruption", kind: "PaperOrderInterrupted", recordedAt: restart,
        state: { origin: "StrategyRun" }, detail: "No order was resubmitted." }],
    };
    vi.mocked(getJournal).mockResolvedValue([order]);
    render(<ExecutionJournalPanel accountId={accountId} />);
    fireEvent.change(screen.getByRole("combobox", { name: "Status" }), { target: { value: "Interrupted" } });
    const row = await screen.findByRole("row", { name: /reused SPY Buy Interrupted · Paper 2 \/ 5/ });
    expect(getJournal).toHaveBeenLastCalledWith(accountId, expect.objectContaining({ status: "Interrupted" }), expect.any(Object));
    fireEvent.click(within(row).getByRole("button", { name: "reused" }));
    const history = screen.getByRole("region", { name: "Order reused history" });
    expect(history).toHaveTextContent("Paper order interrupted · 2 of 5 filled");
    expect(history).toHaveTextContent("Origin: Strategy · Created");
    expect(history.querySelector("time")).toHaveAttribute("datetime", recordedAt);
    expect(history).toHaveTextContent("No order was resubmitted.");
  });

  it("does not infer the origin of a linked interruption or use its restart time as the creation time", async () => {
    window.history.replaceState(null, "", "/?orderId=reused&attemptId=prior");
    vi.mocked(getJournalOrder).mockResolvedValue({ ...fill, attemptId: "prior", status: "Interrupted", createdAt: "",
      events: [{ eventId: "interruption", kind: "PaperOrderInterrupted", recordedAt }] });
    render(<ExecutionJournalPanel accountId={accountId} />);
    const history = await screen.findByRole("region", { name: "Order reused history" });
    expect(history).toHaveTextContent("Origin: Not available · Created Not available");
    expect(history).not.toHaveTextContent(/Ticket|Invalid Date|Filled SPY attempt/);
  });

  it("collapses an unscoped journal to one row without issuing requests or exposing inactive controls", async () => {
    vi.useFakeTimers();
    render(<ExecutionJournalPanel />);
    await act(() => vi.advanceTimersByTimeAsync(250));
    const journal = screen.getByRole("region", { name: "Operational trade journal" });
    expect(journal).toHaveTextContent(/^Select an account to see its journal$/);
    expect(journal).toHaveAttribute("aria-busy", "false");
    expect(within(journal).queryByRole("heading")).not.toBeInTheDocument();
    expect(within(journal).queryByRole("button")).not.toBeInTheDocument();
    expect(within(journal).queryByRole("textbox")).not.toBeInTheDocument();
    expect(getJournal).not.toHaveBeenCalled();
    expect(getJournalSummary).not.toHaveBeenCalled();
    expect(getJournalOrder).not.toHaveBeenCalled();
  });

  it("expands the journal and loads the selected account's evidence", async () => {
    const { rerender } = render(<GlobalRefreshProvider sequence={0}><ExecutionJournalPanel /></GlobalRefreshProvider>);
    rerender(<GlobalRefreshProvider sequence={0}><ExecutionJournalPanel accountId={accountId} /></GlobalRefreshProvider>);
    expect(screen.getByRole("region", { name: "Operational trade journal" })).toHaveAttribute("aria-busy", "true");
    expect(screen.getByRole("heading", { name: "Trade journal" })).toBeVisible();
    expect(screen.getByRole("textbox", { name: "Symbol" })).toBeVisible();
    expect(await screen.findByRole("row", { name: /reused SPY/i })).toBeVisible();
    expect(getJournal).toHaveBeenCalledWith(accountId, expect.any(Object), expect.objectContaining({ signal: expect.any(AbortSignal) }));
    expect(screen.queryByRole("button", { name: /Refresh|Retry/ })).not.toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Operational trade journal" })).toHaveAttribute("aria-busy", "false");
    rerender(<GlobalRefreshProvider sequence={1}><ExecutionJournalPanel accountId={accountId} /></GlobalRefreshProvider>);
    await waitFor(() => expect(getJournal).toHaveBeenCalledTimes(2));
  });

  it("distinguishes fill cash, charges, and analytical price impact in a partial FIFO close", async () => {
    vi.mocked(getJournalSummary).mockResolvedValueOnce({ orders: 1, fills: 1, coverage: "complete", method: "FIFO",
      realizedPnl: 20, netRealizedPnl: 18, commissions: 0.4, fees: 0, explicitSlippageCost: 0.6, slippage: 2,
      netFillCashFlow: 419, cashReconciliation: { openingBasis: 1000, closingBasis: 600,
        openingDeferredCharges: 2.5, closingDeferredCharges: 1.5, residual: 0 } });
    render(<ExecutionJournalPanel accountId={accountId} />);
    const disclosure = await screen.findByText(/Reconcile fill cash flow to FIFO/);
    expect(disclosure).toHaveTextContent("residual $0.00");
    fireEvent.click(disclosure);
    expect(screen.getByText("$2.50 / $1.50")).toBeVisible();
    const journal = screen.getByRole("region", { name: "Operational trade journal" });
    expect(journal).toHaveTextContent("Gross / net realized P&L$20.00 / $18.00");
    expect(journal).toHaveTextContent("Net fill cash flow (USD)$419.00");
    expect(journal).toHaveTextContent("Explicit slippage charge$0.60");
    expect(journal).toHaveTextContent("Price shortfall against dispatch quotes$2.00");
    expect(journal).toHaveTextContent("cannot establish settlement");
  });

  it("aborts an in-flight journal when account scope clears and ignores its late evidence", async () => {
    let resolveOrders!: (orders: JournalOrder[]) => void;
    vi.mocked(getJournal).mockImplementationOnce(() => new Promise((resolve) => { resolveOrders = resolve; }));
    const { rerender } = render(<ExecutionJournalPanel accountId={accountId} />);
    await waitFor(() => expect(getJournal).toHaveBeenCalledTimes(1));
    const signal = vi.mocked(getJournal).mock.calls[0]![2]!.signal!;
    rerender(<ExecutionJournalPanel accountId={null} />);
    expect(signal.aborted).toBe(true);
    expect(screen.getByRole("region", { name: "Operational trade journal" })).toHaveAttribute("aria-busy", "false");
    await act(async () => { resolveOrders([fill]); });
    expect(screen.getByRole("region", { name: "Operational trade journal" })).toHaveTextContent(/^Select an account to see its journal$/);
    expect(screen.queryByRole("row", { name: /reused SPY/i })).not.toBeInTheDocument();
    expect(screen.queryByText("incomplete")).not.toBeInTheDocument();
  });

  it("keeps account-scoped request failures visible and allows another refresh", async () => {
    vi.mocked(getJournal).mockRejectedValueOnce(new Error("Retained journal unavailable"));
    render(<ExecutionJournalPanel accountId={accountId} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("Retained journal unavailable");
    expect(screen.getByRole("button", { name: "Retry loading the trade journal" })).toBeEnabled();
    expect(screen.queryByText("Select an account to see its journal")).not.toBeInTheDocument();
  });

  it("inspects each attempt independently when two rows share a client order ID", async () => {
    render(<ExecutionJournalPanel accountId={accountId} />);

    const refused = within(await screen.findByRole("row", { name: /reused AAPL/i })).getByRole("button", { name: "reused" });
    const routed = within(screen.getByRole("row", { name: /reused SPY/i })).getByRole("button", { name: "reused" });
    fireEvent.click(refused);
    expect(screen.getByText("Refused AAPL attempt")).toBeVisible();
    expect(routed).toHaveAttribute("aria-expanded", "false");

    fireEvent.click(routed);
    expect(screen.getByText("Filled SPY attempt")).toBeVisible();
    expect(screen.queryByText("Refused AAPL attempt")).not.toBeInTheDocument();
    expect(getJournalOrder).not.toHaveBeenCalled();
  });

  it("keeps order-only evidence unconfirmed on a refused attempt and restores the inspection context", async () => {
    window.history.replaceState(null, "", "/trading/orders");
    const fillId = "6f8b2c1e-0000-4000-8000-000000000001";
    const routed = { ...fill, events: [{ ...fill.events[0]!, activityFill: { fillId, quantity: 1, price: 50, filledAt: recordedAt } }] };
    vi.mocked(getJournal).mockResolvedValue([routed, refusal]);
    vi.mocked(getLedgerBooks).mockResolvedValue([{ ledgerBookId: "b1", baseCurrency: "USD", displayName: "Desk",
      fundStructureNodeKind: "Account", fundStructureNodeId: accountId } as LedgerBook]);
    const posting = { ledgerBookId: "b1", journalEntryId: "je1", periodId: "p1", timestamp: recordedAt,
      totalCredits: 50, totalDebits: 50, isBalanced: true, description: "Posting", lines: [] };
    vi.mocked(getExecutionJournalEntries).mockImplementation(async (_, source) => "orderId" in source
      ? [posting, { ...posting, journalEntryId: "je2", execution: { orderId: "reused", fillId, strategyRunId: null } }]
      : [posting]);
    vi.mocked(getLedgerPeriodJournalEntries).mockRejectedValue(new Error("Unavailable"));
    render(<BrowserRouter><Routes>
      <Route path="/trading/orders" element={<main style={{ overflowY: "auto" }}>
        <ExecutionJournalPanel accountId={accountId} />
      </main>} />
      <Route path="/accounting/journal-entries/detail" element={<JournalEntryDetailScreen />} />
    </Routes></BrowserRouter>);
    fireEvent.change(screen.getByLabelText("Tag"), { target: { value: "desk" } });
    fireEvent.click(within(await screen.findByRole("row", { name: /reused SPY/i })).getByRole("button"));
    expect(await screen.findByText("Matched by recorded fill ID")).toBeVisible();
    fireEvent.click(within(screen.getByRole("row", { name: /reused AAPL/i })).getByRole("button"));
    const only = await screen.findByRole("list", { name: "Associated by order ID only" });
    expect(screen.queryByText("Matched by recorded fill ID")).toBeNull();
    expect(screen.getByText(/cannot be attributed to the selected attempt/)).toBeVisible();
    expect(screen.getByRole("list", { name: "Cannot be attributed to this attempt" })).toHaveTextContent("je2");
    const link = within(only).getByRole("link", { name: "je1" });
    expect(link).toHaveAttribute("href", expect.stringContaining("ledgerBookId=b1&orderId=reused&attemptId=refused"));
    screen.getByRole("main").scrollTop = 315;
    fireEvent.click(link);
    fireEvent.click(await screen.findByRole("link", { name: "Return to trade journal" }));
    expect(await screen.findByText("Refused AAPL attempt")).toBeVisible();
    expect(screen.getByLabelText("Tag")).toHaveValue("desk");
    await waitFor(() => expect(screen.getByRole("link", { name: "je1" })).toHaveFocus());
    expect(screen.getByRole("main").scrollTop).toBe(315);
  });

  it("shows the strategy decision behind an order and says when there is none", async () => {
    vi.mocked(getJournal).mockResolvedValue([{
      ...fill,
      strategyDecision: {
        decisionId: "sd1-abc", runId: "run-1", activationId: "a", sequence: 3, trigger: "trade", triggeredAt: recordedAt, triggerSymbol: "QQQ",
        data: { source: "synthetic", sequence: 41, contentSha256: "d".repeat(64) },
      },
    }, refusal]);
    render(<ExecutionJournalPanel accountId={accountId} />);
    const spy = await screen.findByRole("row", { name: /reused SPY/i });
    fireEvent.click(within(spy).getByRole("button"));
    expect(screen.getByText(/Strategy decision: trade in QQQ .*data from synthetic, content dddddddddddd · sd1-abc/)).toBeVisible();
    fireEvent.click(within(screen.getByRole("row", { name: /reused AAPL/i })).getByRole("button"));
    expect(screen.getByText("Strategy decision: Unattributed")).toBeVisible();
  });

  it.each([
    [{ status: "disputed" as const, dispute: { field: "Price", sourceValue: "100", otherProvider: "POLYGON", otherValue: "102", differencePercent: 1.960784, tolerancePercent: 0.5 } },
      /price disputed: 100, but POLYGON reported 102, 1.960784% apart against a 0.5% tolerance/],
    [{ status: "within-tolerance" as const }, /within tolerance of the other providers compared/],
    [{ status: "not-compared" as const }, /not compared with another provider/],
  ])("says whether another provider disputed the decision's price: $status", async (agreement, expected) => {
    vi.mocked(getJournal).mockResolvedValue([{
      ...fill,
      strategyDecision: {
        decisionId: "sd1-abc", runId: "run-1", activationId: "a", sequence: 3, trigger: "trade", triggeredAt: recordedAt,
        data: { source: "ALPACA", contentSha256: "d".repeat(64), agreement },
      },
    }]);
    render(<ExecutionJournalPanel accountId={accountId} />);
    fireEvent.click(within(await screen.findByRole("row", { name: /reused SPY/i })).getByRole("button"));
    expect(screen.getByText(expected)).toBeVisible();
  });
});
