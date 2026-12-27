import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getJournalExecutionQuality, type JournalExecutionQuality, type JournalExecutionQualityOrder } from "@/lib/api/execution-workflows.api";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import { describeMeasured, ExecutionJournalSection, ExecutionQualityPanel, formatShortfall, formatShortfallBasisPoints } from "./trading-screen.execution-quality";

vi.mock("@/lib/api/execution-workflows.api", () => ({ getJournalExecutionQuality: vi.fn() }));
vi.mock("./trading-screen.journal", () => ({
  ExecutionJournalPanel: ({ accountId }: { accountId?: string | null }) => <div data-testid="journal">{accountId ?? "no account"}</div>
}));

const accountId = "8c6b0029-9422-4961-ad61-a0ab6cbb242d";
const order = (patch: Partial<JournalExecutionQualityOrder>): JournalExecutionQualityOrder => ({
  orderId: "buy", attemptId: "a1", symbol: "SPY", side: "Buy", status: "Filled", strategyId: "trend", quantity: 10, filledQuantity: 10,
  unfilledQuantity: 0, averageFillPrice: 100.8, referencePrice: 100, referenceAgeSeconds: 2, priceShortfall: 8, priceShortfallBasisPoints: 80,
  commissions: 1, fees: 0, secondsToFirstFill: 1, secondsToLastFill: 5, updatedAt: "2026-11-10T15:00:05Z", coverage: "measured", ...patch
});
const quality: JournalExecutionQuality = {
  method: "Each order's retained fills against the quote retained when it was dispatched.",
  orders: [
    order({}),
    order({ orderId: "sell", symbol: "QQQ", side: "Sell", averageFillPrice: 50.1, referencePrice: 50, priceShortfall: -1, priceShortfallBasisPoints: -20 }),
    order({ orderId: "blind", strategyId: null, referencePrice: null, priceShortfall: null, priceShortfallBasisPoints: null, coverage: "no-reference" })
  ],
  total: { key: null, filledOrders: 3, measuredOrders: 2, referenceValue: 1500, priceShortfall: 7, priceShortfallBasisPoints: 46.67, commissions: 2, fees: 0 },
  byStrategy: [
    { key: null, filledOrders: 1, measuredOrders: 0, referenceValue: 0, priceShortfall: null, priceShortfallBasisPoints: null, commissions: null, fees: null },
    { key: "trend", filledOrders: 2, measuredOrders: 2, referenceValue: 1500, priceShortfall: 7, priceShortfallBasisPoints: 46.67, commissions: 2, fees: 0 }
  ],
  bySymbol: []
};

const renderPanel = () => render(<GlobalRefreshProvider sequence={0}><ExecutionQualityPanel accountId={accountId} /></GlobalRefreshProvider>);

describe("execution quality formatting", () => {
  it("signs a shortfall as a cost and keeps a missing figure apart from zero", () => {
    expect(formatShortfall(8)).toBe("+$8.00");
    expect(formatShortfall(-1)).toBe("-$1.00");
    expect(formatShortfall(-0.001)).toBe("-$0.001");
    expect(formatShortfall(0.00001)).toBe("+$0.00001");
    expect(formatShortfall(null)).toBe("Not available");
    expect(formatShortfall(0)).not.toBe("Not available");
    expect(formatShortfallBasisPoints(46.67)).toBe("+46.67 bp");
    expect(formatShortfallBasisPoints(undefined)).toBe("Not available");
    expect(describeMeasured({ filledOrders: 3, measuredOrders: 2 })).toBe("2 of 3 filled orders");
    expect(describeMeasured({ filledOrders: 1, measuredOrders: 0 })).toBe("0 of 1 filled order");
    expect(describeMeasured({ filledOrders: 0, measuredOrders: 0 })).toBe("No filled orders");
  });
});

describe("ExecutionQualityPanel", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(getJournalExecutionQuality).mockResolvedValue(quality);
  });

  it("shows the totals with how many orders they cover, and each unmeasured order's reason", async () => {
    renderPanel();
    const panel = screen.getByRole("region", { name: "Execution quality" });
    expect(panel).toHaveAttribute("aria-busy", "true");
    expect(within(panel).getByText("Loading execution quality…")).toBeVisible();

    const totals = await screen.findByTestId("execution-quality-totals");
    expect(panel).toHaveAttribute("aria-busy", "false");
    expect(totals).toHaveTextContent("Orders measured2 of 3 filled orders");
    expect(totals).toHaveTextContent("Shortfall against dispatch quotes+$7.00");
    expect(totals).toHaveTextContent("+46.67 bp");
    expect(screen.getByTestId("execution-quality-unmeasured")).toHaveTextContent("1 filled order is not in these totals because it could not be measured.");

    const byStrategy = within(panel).getByRole("table", { name: "Execution quality by strategy" });
    expect(within(byStrategy).getByRole("row", { name: /trend 2 of 2 filled orders \+\$7\.00 \+46\.67 bp/ })).toBeVisible();
    expect(within(byStrategy).getByRole("row", { name: /Unattributed 0 of 1 filled order Not available Not available/ })).toBeVisible();

    const orders = within(panel).getByRole("table", { name: "Execution quality by order" });
    expect(within(orders).getByRole("row", { name: /sell Sell QQQ trend .* -\$1\.00 -20\.00 bp/ })).toBeVisible();
    const blind = within(orders).getByRole("row", { name: /blind/ });
    expect(blind).toHaveTextContent("No quote was retained at dispatch");
    expect(blind).toHaveTextContent("Not available");
    expect(getJournalExecutionQuality).toHaveBeenCalledWith(accountId, expect.objectContaining({ signal: expect.any(AbortSignal) }), { from: undefined, to: undefined });
  });

  it("compares only covered fills to the declared budget and opens the right attempt", async () => {
    const cost = { coveredOrders: 1, referenceValue: 400, priceShortfall: 2, commissions: 0.2, fees: 0, slippageCost: 0.2,
      totalCost: 2.4, totalCostBasisPoints: 60, budgetAmount: 2, excessCost: 0.4 };
    const sale = order({ orderId: "reused", side: "Sell", status: "Cancelled", runId: "r 1", averageFillPrice: 99.5, filledQuantity: 4,
      unfilledQuantity: 6, priceShortfall: 2, priceShortfallBasisPoints: 50, commissions: 0.2, slippageCost: 0.2,
      netFillCashFlow: 397.6, costCoverage: "measured", cost });
    const missing = order({ orderId: "reused", attemptId: "a2", runId: "r 1", slippageCost: null, costCoverage: "charges-incomplete" });
    const total = { key: null, measuredOrders: 2, filledOrders: 2, priceShortfall: 10, referenceValue: 1400, cost };
    vi.mocked(getJournalExecutionQuality).mockResolvedValueOnce({
      ...quality, accountId, runId: "r 1", budgetBasisPoints: 50, orders: [sale, missing], total, byStrategy: [{ ...total, key: "trend" }]
    });
    renderPanel();
    fireEvent.change(screen.getByLabelText("Exact run ID"), { target: { value: "r 1" } });
    fireEvent.change(screen.getByLabelText("Cost budget (bp)"), { target: { value: "50" } });
    const costs = await screen.findByRole("region", { name: "Total execution cost" });
    expect(getJournalExecutionQuality).toHaveBeenLastCalledWith(accountId, expect.any(Object), expect.objectContaining({ runId: "r 1", budgetBasisPoints: "50" }));
    expect(screen.getByTestId("execution-quality-totals")).toHaveTextContent("2 of 2 filled orders");
    expect(costs).toHaveTextContent("1 of 2 filled orders");
    expect(costs).toHaveTextContent("Price shortfall+$2.00");
    expect(costs).toHaveTextContent("Total cost (USD)+$2.40");
    expect(costs).toHaveTextContent("+60.00 bp");
    expect(costs).toHaveTextContent("Cost less budget+$0.40");
    expect(screen.getByRole("table", { name: "Execution quality by strategy" })).toHaveTextContent("1 of 2");
    fireEvent.click(screen.getByRole("button", { name: /reused · inspect attempt a1/ }));
    const drawer = screen.getByRole("dialog", { name: "Order cost evidence" });
    expect(drawer).toHaveTextContent("Filled / unfilled quantity4 / 6");
    expect(drawer).toHaveTextContent("Net fill cash flow (USD) · +$397.60");
    fireEvent.keyDown(window, { key: "Escape" });
    fireEvent.click(screen.getByRole("button", { name: /reused · inspect attempt a2/ }));
    expect(screen.getByRole("dialog")).toHaveTextContent("A commission, fee or explicit slippage charge is missing");
    expect(screen.getByRole("dialog")).toHaveTextContent("Explicit slippage chargeNot available");
    expect(screen.getByRole("dialog")).not.toHaveTextContent("Cost less budget");
  });

  it("preserves a zero allowance, ignores a late response, and hides figures for an invalid input", async () => {
    let finish!: (response: JournalExecutionQuality) => void;
    vi.mocked(getJournalExecutionQuality).mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }))
      .mockResolvedValueOnce({ ...quality, budgetBasisPoints: 0 });
    renderPanel();
    await waitFor(() => expect(getJournalExecutionQuality).toHaveBeenCalledTimes(1));
    const signal = vi.mocked(getJournalExecutionQuality).mock.calls[0]![1]!.signal!;
    const budget = screen.getByLabelText("Cost budget (bp)");
    fireEvent.change(budget, { target: { value: "0" } });
    await screen.findByTestId("execution-quality-totals");
    expect(signal.aborted).toBe(true);
    expect(getJournalExecutionQuality).toHaveBeenLastCalledWith(accountId, expect.any(Object), expect.objectContaining({ budgetBasisPoints: "0" }));
    await act(async () => { finish({ ...quality, method: "Stale response" }); });
    expect(screen.queryByText(/Stale response/)).not.toBeInTheDocument();
    for (const value of ["10000.001", "-1", "1e3", "1,000"]) {
      fireEvent.change(budget, { target: { value } });
      expect(screen.getByRole("alert")).toHaveTextContent("0 to 10,000 bp");
      expect(screen.queryByTestId("execution-quality-totals")).not.toBeInTheDocument();
    }
    expect(getJournalExecutionQuality).toHaveBeenCalledTimes(2);
  });

  it.each([
    { accountId: "wrong", runId: "same", budgetBasisPoints: 12, orders: [] },
    { accountId, runId: null, budgetBasisPoints: 12, orders: [] },
    { accountId, runId: "same", budgetBasisPoints: null, orders: [] },
    { accountId, runId: "same", budgetBasisPoints: 12, orders: [order({ runId: "other" })] }
  ])("rejects a response outside the selected account, run or scenario", async patch => {
    vi.mocked(getJournalExecutionQuality).mockResolvedValueOnce({ ...quality, ...patch });
    renderPanel();
    fireEvent.change(screen.getByLabelText("Exact run ID"), { target: { value: "same" } });
    fireEvent.change(screen.getByLabelText("Cost budget (bp)"), { target: { value: "12" } });
    expect(await screen.findByRole("alert")).toHaveTextContent("did not match");
    expect(screen.queryByTestId("execution-quality-totals")).not.toBeInTheDocument();
  });

  it("asks again for the chosen dates", async () => {
    renderPanel();
    await screen.findByTestId("execution-quality-totals");
    fireEvent.change(screen.getByLabelText("Dispatched from date (UTC)"), { target: { value: "2026-11-10" } });
    await waitFor(() => expect(getJournalExecutionQuality).toHaveBeenLastCalledWith(
      accountId, expect.any(Object), { from: "2026-11-10T00:00:00.000Z", to: undefined }));
  });

  it("says when nothing is retained without claiming complete history", async () => {
    vi.mocked(getJournalExecutionQuality).mockResolvedValue({
      ...quality, orders: [], byStrategy: [],
      total: { key: null, filledOrders: 0, measuredOrders: 0, referenceValue: 0, priceShortfall: null, priceShortfallBasisPoints: null, commissions: null, fees: null }
    });
    renderPanel();
    const totals = await screen.findByTestId("execution-quality-totals");
    expect(totals).toHaveTextContent("Orders measuredNo filled orders");
    expect(totals).toHaveTextContent("Shortfall against dispatch quotesNot available");
    expect(screen.getAllByText(/This does not establish complete historical coverage/).length).toBeGreaterThan(0);
    expect(screen.queryByTestId("execution-quality-unmeasured")).not.toBeInTheDocument();
  });

  it("shows a failed load with a retry, and no figures", async () => {
    vi.mocked(getJournalExecutionQuality).mockRejectedValueOnce(new Error("Forbidden"));
    renderPanel();
    expect(await screen.findByRole("alert")).toHaveTextContent("Forbidden");
    expect(screen.queryByTestId("execution-quality-totals")).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Retry loading execution quality" }));
    expect(await screen.findByTestId("execution-quality-totals")).toBeVisible();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it("treats a response without the expected shape as unavailable", async () => {
    vi.mocked(getJournalExecutionQuality).mockResolvedValue(undefined as unknown as JournalExecutionQuality);
    renderPanel();
    expect(await screen.findByRole("alert")).toHaveTextContent("Execution quality evidence is unavailable.");
  });
});

describe("ExecutionQualityPanel decision prices", () => {
  beforeEach(() => vi.clearAllMocks());

  it("splits a strategy order's cost at dispatch and says which orders the split leaves out", async () => {
    // Decided at 100.00, dispatch quote 100.20, filled at 100.50 on 10 shares: 2.00 + 3.00 = 5.00, 50 bp of 1,000.
    const decision = { measuredOrders: 1, decisionValue: 1000, decisionToDispatchCost: 2, dispatchToFillCost: 3, decisionShortfall: 5, decisionShortfallBasisPoints: 50 };
    vi.mocked(getJournalExecutionQuality).mockResolvedValue({
      ...quality,
      orders: [
        order({
          orderId: "decided", averageFillPrice: 100.5, referencePrice: 100.2, priceShortfall: 3, priceShortfallBasisPoints: 29.94, decisionCoverage: "measured",
          decision: { price: 100, observedAt: "2026-11-10T14:59:48Z", source: "strategy-event:bar-close", secondsToDispatch: 12, decisionValue: 1000,
            decisionToDispatchCost: 2, decisionToDispatchBasisPoints: 20, decisionShortfall: 5, decisionShortfallBasisPoints: 50 }
        }),
        order({ orderId: "ticket", strategyId: null, decisionCoverage: "no-decision-price" })
      ],
      total: { ...quality.total, filledOrders: 2, measuredOrders: 2, decision },
      byStrategy: [{ ...quality.byStrategy[1], filledOrders: 1, measuredOrders: 1, decision }]
    });
    renderPanel();

    const totals = await screen.findByTestId("execution-quality-decision");
    expect(totals).toHaveTextContent("Value at decision prices$1,000.00");
    expect(totals).toHaveTextContent("Decision to dispatch quote+$2.00");
    expect(totals).toHaveTextContent("Dispatch quote to fills+$3.00");
    expect(totals).toHaveTextContent("Fills against decision prices+$5.00 · +50.00 bp");
    const section = screen.getByRole("region", { name: "Cost from decision to fill" });
    expect(section).toHaveTextContent("1 of 2 measured orders retain the price the strategy run was acting on.");
    expect(section).toHaveTextContent("Quantity left unfilled is not priced.");

    const byStrategy = screen.getByRole("table", { name: "Execution quality by strategy" });
    expect(within(byStrategy).getByRole("row", { name: /trend .* 1 of 1 \+\$2\.00 \+50\.00 bp/ })).toBeVisible();

    fireEvent.click(screen.getByRole("button", { name: /decided · inspect attempt a1/ }));
    const evidence = within(screen.getByRole("dialog", { name: "Order cost evidence" })).getByTestId("order-decision-evidence");
    expect(evidence).toHaveTextContent("Decision price100.0000 · close of the bar the strategy was handling");
    expect(evidence).toHaveTextContent("12.0 s before dispatch");
    expect(evidence).toHaveTextContent("Decision to dispatch quote+$2.00 · +20.00 bp");
    expect(evidence).toHaveTextContent("Fills against the decision price+$5.00 · +50.00 bp");

    fireEvent.click(screen.getByRole("button", { name: /ticket · inspect attempt a1/ }));
    expect(within(screen.getByRole("dialog")).getByTestId("order-decision-evidence"))
      .toHaveTextContent("No decision price was retained. Operator tickets, and orders placed outside a market event in their own symbol, carry none.");
  });

  it("says so when no measured order retains a decision price, and shows no figure", async () => {
    vi.mocked(getJournalExecutionQuality).mockResolvedValue(quality);
    renderPanel();

    expect(await screen.findByTestId("execution-quality-no-decision")).toHaveTextContent("No measured order in this selection retains a decision price.");
    expect(screen.queryByTestId("execution-quality-decision")).not.toBeInTheDocument();
  });
});

describe("ExecutionJournalSection", () => {
  it("asks for nothing until an account is selected", () => {
    vi.clearAllMocks();
    render(<GlobalRefreshProvider sequence={0}><ExecutionJournalSection /></GlobalRefreshProvider>);
    expect(screen.getByTestId("journal")).toHaveTextContent("no account");
    expect(screen.queryByRole("region", { name: "Execution quality" })).not.toBeInTheDocument();
    expect(getJournalExecutionQuality).not.toHaveBeenCalled();
  });
});
