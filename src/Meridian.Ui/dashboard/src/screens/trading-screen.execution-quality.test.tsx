import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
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

describe("ExecutionJournalSection", () => {
  it("asks for nothing until an account is selected", () => {
    vi.clearAllMocks();
    render(<GlobalRefreshProvider sequence={0}><ExecutionJournalSection /></GlobalRefreshProvider>);
    expect(screen.getByTestId("journal")).toHaveTextContent("no account");
    expect(screen.queryByRole("region", { name: "Execution quality" })).not.toBeInTheDocument();
    expect(getJournalExecutionQuality).not.toHaveBeenCalled();
  });
});
