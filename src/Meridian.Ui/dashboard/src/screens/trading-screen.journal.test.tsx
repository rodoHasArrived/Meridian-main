import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { getJournal, getJournalOrder, getJournalSummary, type JournalOrder } from "@/lib/api/execution-workflows.api";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import { ExecutionJournalPanel } from "./trading-screen.journal";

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
    window.history.replaceState(null, "", "/");
    vi.mocked(getJournal).mockResolvedValue([fill, refusal]);
    vi.mocked(getJournalSummary).mockResolvedValue({ orders: 2, fills: 1, coverage: "incomplete", method: "FIFO" });
  });

  afterEach(() => vi.useRealTimers());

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

  it("flags an order dispatched during a provider disagreement on its row and in its evidence", async () => {
    vi.mocked(getJournal).mockResolvedValue([{
      ...fill,
      providerDispute: {
        symbol: "SPY", field: "Price", provider1: "alpaca", provider2: "polygon", magnitudeBasisPoints: 125.5, tolerancePercent: 0.5,
        assetClass: "Equity", observedAt: "2026-11-10T14:59:57Z", asOf: recordedAt, windowSeconds: 60, disagreementCount: 1,
      },
    }, refusal]);
    render(<ExecutionJournalPanel accountId={accountId} />);

    const spy = await screen.findByRole("row", { name: /reused SPY/i });
    expect(within(spy).getByText("Disputed · 125.5 bps")).toBeVisible();
    // No source consulted (or a journal that predates the flag): an absent dispute is not evidence of calm data.
    expect(within(screen.getByRole("row", { name: /reused AAPL/i })).getByText("Not monitored")).toBeVisible();

    fireEvent.click(within(spy).getByRole("button", { name: "reused" }));
    const note = screen.getByRole("note", { name: "Provider disagreement at dispatch" });
    expect(note).toHaveTextContent("alpaca and polygon disagreed on the trade price by 125.5 bps (Equity tolerance 0.5%)");
    expect(note).toHaveTextContent("the order was not held");

    fireEvent.click(within(screen.getByRole("row", { name: /reused AAPL/i })).getByRole("button", { name: "reused" }));
    expect(screen.queryByRole("note", { name: "Provider disagreement at dispatch" })).not.toBeInTheDocument();
  });

  it("says no dispute was retained only when a source was consulted at dispatch, and shows replacement disputes in the evidence", async () => {
    const dispute = {
      symbol: "SPY", field: "BidPrice", provider1: "alpaca", provider2: "polygon", magnitudeBasisPoints: 80, tolerancePercent: 0.5,
      assetClass: null, observedAt: "2026-11-10T15:00:01Z", asOf: recordedAt, windowSeconds: 60, disagreementCount: 1,
    };
    vi.mocked(getJournal).mockResolvedValue([{
      ...fill,
      providerDisputeMonitored: true,
      events: [...fill.events, { eventId: "replace-1", kind: "ReplaceIntent", recordedAt, providerDispute: dispute, providerDisputeMonitored: true }],
    }, { ...refusal, providerDisputeMonitored: false }]);
    render(<ExecutionJournalPanel accountId={accountId} />);

    const spy = await screen.findByRole("row", { name: /reused SPY/i });
    const calm = within(spy).getByText("No dispute retained");
    expect(calm).toBeVisible();
    expect(calm).toHaveAttribute("title", expect.stringMatching(/not proof of agreement/));
    expect(within(screen.getByRole("row", { name: /reused AAPL/i })).getByText("Not monitored")).toBeVisible();

    fireEvent.click(within(spy).getByRole("button", { name: "reused" }));
    expect(screen.queryByRole("note", { name: "Provider disagreement at dispatch" })).not.toBeInTheDocument();
    expect(screen.getByText(/Provider disagreement at this replacement: alpaca and polygon disagreed on the bid by 80 bps/)).toBeVisible();
  });

  it("shows a dispute the strategy decision already recorded once, and the dispatch dispute only where it adds information", async () => {
    const dispute = {
      symbol: "SPY", field: "Price", provider1: "alpaca", provider2: "polygon", magnitudeBasisPoints: 125.5, tolerancePercent: 0.5,
      assetClass: "Equity", observedAt: "2026-11-10T14:59:57Z", asOf: recordedAt, windowSeconds: 60, disagreementCount: 1,
    };
    const decision = (status: "disputed" | "within-tolerance") => ({
      decisionId: `sd-${status}`, runId: "run-1", activationId: "a", sequence: 1, trigger: "trade", triggeredAt: recordedAt,
      data: { source: "ALPACA", contentSha256: "d".repeat(64), agreement: status === "disputed"
        ? { status, dispute: { field: "Price", sourceValue: "100", otherProvider: "POLYGON", otherValue: "102", differencePercent: 1.960784, tolerancePercent: 0.5 } }
        : { status } },
    });
    vi.mocked(getJournal).mockResolvedValue([
      { ...fill, providerDispute: dispute, providerDisputeMonitored: true, strategyDecision: decision("disputed") },
      { ...refusal, symbol: "QQQ", providerDispute: dispute, providerDisputeMonitored: true, strategyDecision: decision("within-tolerance") },
    ]);
    render(<ExecutionJournalPanel accountId={accountId} />);

    expect(await screen.findByText(/checked for every order, manual ones included/)).toBeVisible();
    const repeated = await screen.findByRole("row", { name: /reused SPY/i });
    expect(within(repeated).getByText("Disputed at decision")).toBeVisible();
    expect(within(repeated).queryByText("Disputed · 125.5 bps")).not.toBeInTheDocument();
    fireEvent.click(within(repeated).getByRole("button", { name: "reused" }));
    expect(screen.getByText(/price disputed: 100, but POLYGON reported 102/)).toBeVisible();
    expect(screen.getByText("Still disputed at dispatch.")).toBeVisible();
    expect(screen.queryByRole("note", { name: "Provider disagreement at dispatch" })).not.toBeInTheDocument();

    const later = screen.getByRole("row", { name: /reused QQQ/i });
    expect(within(later).getByText("Disputed · 125.5 bps")).toBeVisible();
    fireEvent.click(within(later).getByRole("button", { name: "reused" }));
    expect(screen.getByRole("note", { name: "Provider disagreement at dispatch" }))
      .toHaveTextContent("Provider disagreement at dispatch, which the strategy decision did not record: alpaca and polygon disagreed");
  });

  it("shows a dispatch dispute on another field or provider pair on its own, even when the decision was disputed", async () => {
    const dispute = {
      symbol: "SPY", field: "BidPrice", provider1: "alpaca", provider2: "iex", magnitudeBasisPoints: 300, tolerancePercent: 0.5,
      assetClass: "Equity", observedAt: "2026-11-10T14:59:57Z", asOf: recordedAt, windowSeconds: 60, disagreementCount: 1,
    };
    vi.mocked(getJournal).mockResolvedValue([{
      ...fill, providerDispute: dispute, providerDisputeMonitored: true,
      strategyDecision: {
        decisionId: "sd-disputed", runId: "run-1", activationId: "a", sequence: 1, trigger: "trade", triggeredAt: recordedAt,
        data: { source: "ALPACA", contentSha256: "d".repeat(64), agreement: { status: "disputed" as const,
          dispute: { field: "Price", sourceValue: "100", otherProvider: "POLYGON", otherValue: "102", differencePercent: 1.960784, tolerancePercent: 0.5 } } },
      },
    }]);
    render(<ExecutionJournalPanel accountId={accountId} />);

    const row = await screen.findByRole("row", { name: /reused SPY/i });
    expect(within(row).getByText("Disputed · 300 bps")).toBeVisible();
    expect(within(row).queryByText("Disputed at decision")).not.toBeInTheDocument();
    fireEvent.click(within(row).getByRole("button", { name: "reused" }));
    expect(screen.queryByText("Still disputed at dispatch.")).not.toBeInTheDocument();
    expect(screen.getByRole("note", { name: "Provider disagreement at dispatch" }))
      .toHaveTextContent("Provider disagreement at dispatch, other than the one the strategy decision recorded: alpaca and iex disagreed on the bid by 300 bps");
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
