import { fireEvent, render, screen, within } from "@testing-library/react";
import { ApiError } from "@/lib/api-errors";
import { PaperSessionTcaPanel } from "./trading-screen.paper-session-tca";
import { buildPaperSessionTcaView, type SessionTcaReport } from "./trading-screen.paper-session-tca.view-model";

function coverage(reportedFills: number, reportedNotional: number, reportedCommission: number) {
  return {
    reportedFills,
    reportedNotional,
    reportedCommission,
    reportedRateBps: reportedNotional > 0 ? Math.round((reportedCommission / reportedNotional) * 1_000_000) / 100 : null
  };
}

/**
 * Synthetic session: ACME 100 x 50.00 bought with a 2.50 commission (5 bps), ACME 100 x 51.00 sold with
 * a 2.55 commission (5 bps), and BETA 10 x 100.00 bought with no commission amount reported. The server's
 * all-fill rate divides 5.05 by 11,100 of notional (4.55 bps); the covered rate is 5.05 / 10,100 (5 bps).
 */
function report(overrides: Partial<SessionTcaReport> = {}): SessionTcaReport {
  return {
    sessionId: "paper-1",
    strategyId: "mean-reversion",
    generatedAtUtc: "2026-12-16T08:00:00Z",
    costSummary: {
      totalCommissions: 5.05,
      totalBuyNotional: 6_000,
      totalSellNotional: 5_100,
      totalNotional: 11_100,
      commissionRateBps: 4.55,
      totalFills: 3,
      buyFills: 2,
      sellFills: 1,
      commissionCoverage: coverage(2, 10_100, 5.05)
    },
    symbolSummaries: [
      { symbol: "ACME", totalBuyNotional: 5_000, totalSellNotional: 5_100, avgBuyPrice: 50, avgSellPrice: 51, totalCommission: 5.05, commissionRateBps: 5, totalFills: 2, commissionCoverage: coverage(2, 10_100, 5.05) },
      { symbol: "BETA", totalBuyNotional: 1_000, totalSellNotional: 0, avgBuyPrice: 100, avgSellPrice: 0, totalCommission: 0, commissionRateBps: 0, totalFills: 1, commissionCoverage: coverage(0, 0, 0) }
    ],
    outliers: [],
    executionQuality: { ordersWithLimitPrice: 1, avgLimitPriceImprovementBps: 2.5, medianTimeToFillSeconds: 1.25, timedFillCount: 3, benchmarkedFillCount: 1 },
    ...overrides
  };
}

describe("buildPaperSessionTcaView", () => {
  it("leads with the rate over fills that reported a commission and states the uncovered fill", () => {
    const view = buildPaperSessionTcaView(report());

    expect(view.coverageTone).toBe("warning");
    expect(view.coverageTitle).toBe("Commission coverage is partial");
    expect(view.coverageDetail).toContain("1 fill of 3 carried no commission amount");
    expect(view.coverageDetail).toContain("4.55 bps");
    expect(view.costRows[0]).toEqual({ label: "Commission rate (reported fills)", value: "5.00 bps", detail: "Over 10,100.00 of notional" });
    expect(view.costRows.find((row) => row.label === "Total notional")?.detail).toBe("Buy 6,000.00 · Sell 5,100.00");
  });

  it("never renders a symbol without commission evidence as free, or a missing side as a zero price", () => {
    const beta = buildPaperSessionTcaView(report()).symbolRows.find((row) => row.symbol === "BETA");

    expect(beta?.commission).toBe("No commission reported");
    expect(beta?.rate).toBe("No commission reported");
    expect(beta?.avgSellPrice).toBe("No fills");
    expect(beta?.avgBuyPrice).toBe("100.00");
  });

  it("states execution-quality sample sizes and the absence of limit-priced fills", () => {
    const view = buildPaperSessionTcaView(report());
    expect(view.qualityRows[0].value).toBe("+2.50 bps");
    expect(view.qualityRows[0].detail).toContain("1 of 3 fills from 1 limit order");
    expect(view.qualityRows[1]).toMatchObject({ value: "1.25 s", detail: "From order creation, over 3 of 3 fills" });

    const marketOnly = buildPaperSessionTcaView(report({
      executionQuality: { ordersWithLimitPrice: 0, avgLimitPriceImprovementBps: 0, medianTimeToFillSeconds: 0, timedFillCount: 0, benchmarkedFillCount: 0 }
    }));
    expect(marketOnly.qualityRows.map((row) => row.value)).toEqual(["No limit-priced fills", "No order timing retained"]);
  });

  it("reports full coverage, no evidence and an empty tape distinctly", () => {
    const full = report();
    full.costSummary = { ...full.costSummary, commissionCoverage: coverage(3, 11_100, 5.05) };
    expect(buildPaperSessionTcaView(full)).toMatchObject({ coverageTone: "success", coverageTitle: "Every fill reported a commission" });

    const none = report();
    none.costSummary = { ...none.costSummary, totalCommissions: 0, commissionCoverage: coverage(0, 0, 0) };
    const noneView = buildPaperSessionTcaView(none);
    expect(noneView).toMatchObject({ coverageTone: "warning", coverageTitle: "No commission evidence" });
    expect(noneView.costRows[0].value).toBe("No commission reported");

    const empty = report({ symbolSummaries: [] });
    empty.costSummary = { ...empty.costSummary, totalFills: 0, buyFills: 0, sellFills: 0, commissionCoverage: coverage(0, 0, 0) };
    expect(buildPaperSessionTcaView(empty).isEmpty).toBe(true);
  });

  it("lists commission outliers worst first as the server ordered them", () => {
    const view = buildPaperSessionTcaView(report({
      outliers: [{ orderId: "ord-9", symbol: "ACME", notional: 1_000, commission: 5, commissionRateBps: 50, filledAt: "2026-12-15T15:30:00Z" }]
    }));
    expect(view.outlierText).toBe("1 fill charged more than three times the session's median commission rate.");
    expect(view.outlierRows[0]).toMatchObject({ orderId: "ord-9", rate: "50.00 bps", commission: "5.00", notional: "1,000.00" });
  });
});

describe("PaperSessionTcaPanel", () => {
  it("loads the server report on request and renders costs by symbol", async () => {
    const loadTca = vi.fn().mockResolvedValue(report());
    render(<PaperSessionTcaPanel sessionId="paper-1" loadTca={loadTca} />);

    expect(loadTca).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Review transaction costs" }));

    await screen.findByText("Commission coverage is partial");
    expect(loadTca).toHaveBeenCalledWith("paper-1", expect.any(AbortSignal));
    const table = screen.getByRole("table", { name: "Costs by symbol" });
    expect(within(table).getByRole("rowheader", { name: "BETA" })).toBeInTheDocument();
    expect(within(table).getAllByText("No commission reported")).toHaveLength(2);
    expect(screen.getByRole("button", { name: "Refresh transaction costs" })).toBeEnabled();
    expect(screen.getByText(/no arrival-price, VWAP or market-impact benchmark/)).toBeInTheDocument();
  });

  it("refuses a report for another session instead of showing it", async () => {
    render(<PaperSessionTcaPanel sessionId="paper-1" loadTca={vi.fn().mockResolvedValue(report({ sessionId: "paper-2" }))} />);
    fireEvent.click(screen.getByRole("button", { name: "Review transaction costs" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("belongs to another paper session");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("states a missing or hidden session and a refused read without rendering zero cost", async () => {
    const loadTca = vi.fn()
      .mockRejectedValueOnce(new ApiError({ path: "/api/execution/sessions/paper-1/tca", status: 404 }))
      .mockRejectedValueOnce(new ApiError({ path: "/api/execution/sessions/paper-1/tca", status: 403 }));
    render(<PaperSessionTcaPanel sessionId="paper-1" loadTca={loadTca} />);

    fireEvent.click(screen.getByRole("button", { name: "Review transaction costs" }));
    expect(await screen.findByRole("status")).toHaveTextContent("not available to you or no longer exists");

    fireEvent.click(screen.getByRole("button", { name: "Review transaction costs" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(/.+/);
    expect(screen.queryByText("Session costs")).not.toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("explains an empty fill tape", async () => {
    const empty = report({ symbolSummaries: [] });
    empty.costSummary = { ...empty.costSummary, totalFills: 0, buyFills: 0, sellFills: 0, commissionCoverage: coverage(0, 0, 0) };
    render(<PaperSessionTcaPanel sessionId="paper-1" loadTca={vi.fn().mockResolvedValue(empty)} />);
    fireEvent.click(screen.getByRole("button", { name: "Review transaction costs" }));

    expect(await screen.findByRole("status")).toHaveTextContent("no usable fills yet");
  });
});
