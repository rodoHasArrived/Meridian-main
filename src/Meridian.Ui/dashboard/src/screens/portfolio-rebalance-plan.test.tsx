import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { getExecutionAccountSnapshot, getExecutionBlotter } from "@/lib/api/execution-blotter.api";
import { getBrokerFinancingCapacity } from "@/lib/api/provider-ownership.api";
import { previewSleeveRebalance } from "@/lib/api/sleeve-rebalance.api";
import { PortfolioRebalancePlanPanel } from "@/screens/portfolio-rebalance-plan";
import type { SleeveRebalanceLine, SleeveRebalancePlan } from "@/types/sleeve-rebalance";

vi.mock("@/lib/api/sleeve-rebalance.api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/lib/api/sleeve-rebalance.api")>();
  return { ...actual, previewSleeveRebalance: vi.fn() };
});
vi.mock("@/lib/api/provider-ownership.api", () => ({ getBrokerFinancingCapacity: vi.fn() }));
vi.mock("@/lib/api/execution-blotter.api", () => ({ getExecutionAccountSnapshot: vi.fn(), getExecutionBlotter: vi.fn() }));

function line(overrides: Partial<SleeveRebalanceLine>): SleeveRebalanceLine {
  return {
    symbol: "AAPL", status: "Proposed", price: 200, heldQuantity: 300, workingBuyQuantity: 0, workingSellQuantity: 0,
    targetQuantity: 350, offsetQuantity: 0, side: "Buy", proposedQuantity: 50, proposedNotional: 10000, fundedQuantity: 25,
    estimatedCost: 10, targetWeightOfCapital: 0.466667, sleevesOppose: false,
    contributions: [
      { sleeveId: "momentum", weight: 0.5, desiredNotional: 50000, desiredQuantity: 250 },
      { sleeveId: "value", weight: 0.4, desiredNotional: 20000, desiredQuantity: 100 }
    ],
    explanation: "Sleeves want momentum 250 + value 100 = 350; held 300; buy 50 at 200 = 10000.", ...overrides
  };
}

function plan(overrides: Partial<SleeveRebalancePlan> = {}): SleeveRebalancePlan {
  return {
    parentScopeId: "paper-1", currency: "USD", policy: "net-targets-whole-units-settled-cash-v1", isComplete: true,
    totalCapital: 150000, tradedNotional: 30000, turnover: 0.2, offsetNotional: 0,
    lines: [
      line({}),
      line({ symbol: "MSFT", side: "Sell", proposedQuantity: 25, fundedQuantity: 25, heldQuantity: 100, targetQuantity: 75, contributions: [{ sleeveId: "momentum", weight: 0.3, desiredNotional: 30000, desiredQuantity: 75 }], explanation: "Sell 25." })
    ],
    sleeves: [],
    funding: {
      status: "Shortfall", settledCash: 10030, workingBuyReserve: 0, availableCash: 10030, buyNotional: 20000, sellNotional: 10000,
      estimatedCost: 30, cashRequired: 20030, shortfall: 10000, fundedBuyNotional: 10000, buyingPower: 200000
    },
    diagnostics: [{ code: "rebalance.cash-shortfall", message: "The plan needs 20030 USD and 10030 of settled cash is available.", symbol: null }],
    ...overrides
  };
}

function fill(label: RegExp, value: string) {
  fireEvent.change(screen.getByLabelText(label), { target: { value } });
}

function fillValidPlan() {
  fill(/Account or portfolio/, "paper-1");
  fill(/Settled cash/, "10030");
  fill(/Sleeves: one per line/, "momentum, 100000, AAPL 50%, MSFT 30%\nvalue, 50000, AAPL 40%");
  fill(/Holdings and prices/, "AAPL, 300, 200\nMSFT, 100, 400");
}

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getBrokerFinancingCapacity).mockResolvedValue({ accounts: [] } as never);
});

describe("PortfolioRebalancePlanPanel", () => {
  it("posts the parsed plan and shows the proposed trades with what cash covers", async () => {
    vi.mocked(previewSleeveRebalance).mockResolvedValue(plan());
    const { container } = render(<PortfolioRebalancePlanPanel />);

    fillValidPlan();
    fireEvent.click(screen.getByRole("button", { name: "Prepare plan" }));

    const result = await screen.findByRole("region", { name: "Rebalance plan" });
    expect(vi.mocked(previewSleeveRebalance).mock.calls[0][0]).toMatchObject({
      parentScopeId: "paper-1", settledCash: 10030, buyingPower: null,
      sleeves: [{ sleeveId: "momentum", capital: 100000 }, { sleeveId: "value", capital: 50000 }]
    });
    expect(within(result).getByText(/Short by 10,000.00 USD/)).toBeInTheDocument();
    expect(within(result).getByText(/Reported buying power 200,000.00 is not used/)).toBeInTheDocument();

    const row = within(result).getByRole("row", { name: /AAPL/ });
    expect(within(row).getByText("momentum 250, value 100")).toBeInTheDocument();
    expect(within(row).getByText("Buy 50")).toBeInTheDocument();
    expect(within(row).getByText("25")).toBeInTheDocument();
    expect(within(result).getByRole("list", { name: "Read before acting" })).toHaveTextContent("The plan needs 20030 USD");
    expect(screen.queryByRole("button", { name: /submit|send|place/i })).not.toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("says the cash check was not evaluated and shows no funded quantity", async () => {
    vi.mocked(previewSleeveRebalance).mockResolvedValue(plan({
      lines: [line({ fundedQuantity: null })],
      funding: { ...plan().funding, status: "NotEvaluated", settledCash: null, availableCash: null, shortfall: null, fundedBuyNotional: null, buyingPower: null },
      diagnostics: []
    }));
    render(<PortfolioRebalancePlanPanel />);

    fillValidPlan();
    fill(/Settled cash/, "");
    fireEvent.click(screen.getByRole("button", { name: "Prepare plan" }));

    const result = await screen.findByRole("region", { name: "Rebalance plan" });
    expect(vi.mocked(previewSleeveRebalance).mock.calls[0][0].settledCash).toBeNull();
    expect(within(result).getByText("Cash not evaluated")).toBeInTheDocument();
    expect(within(within(result).getByRole("row", { name: /AAPL/ })).getByText("Not evaluated")).toBeInTheDocument();
  });

  it("marks a symbol that could not be sized and warns that totals leave it out", async () => {
    vi.mocked(previewSleeveRebalance).mockResolvedValue(plan({
      isComplete: false,
      lines: [line({ symbol: "XOM", status: "Unpriced", price: null, targetQuantity: null, side: null, proposedQuantity: null, proposedNotional: null, fundedQuantity: null,
        contributions: [{ sleeveId: "value", weight: 0.2, desiredNotional: 10000, desiredQuantity: null }] })]
    }));
    render(<PortfolioRebalancePlanPanel />);

    fillValidPlan();
    fireEvent.click(screen.getByRole("button", { name: "Prepare plan" }));

    const row = within(await screen.findByRole("region", { name: "Rebalance plan" })).getByRole("row", { name: /XOM/ });
    expect(within(row).getByText("No price")).toBeInTheDocument();
    expect(within(row).getByText("value Not sized")).toBeInTheDocument();
    expect(screen.getByText(/Some symbols could not be sized/)).toBeInTheDocument();
  });

  it("lists what to fix and does not call the host when the text cannot be read", () => {
    render(<PortfolioRebalancePlanPanel />);

    fill(/Account or portfolio/, "paper-1");
    fill(/Sleeves: one per line/, "momentum, lots");
    fireEvent.click(screen.getByRole("button", { name: "Prepare plan" }));

    expect(screen.getByRole("alert", { name: "Fix before preparing the plan" })).toHaveTextContent("Sleeves line 1");
    expect(previewSleeveRebalance).not.toHaveBeenCalled();
  });

  it("shows the host's reason when it refuses the plan", async () => {
    vi.mocked(previewSleeveRebalance).mockRejectedValue(new ApiError({
      path: "/api/fund-structure/sleeves/rebalance/preview", status: 400, title: "Bad Request",
      responseBody: JSON.stringify({ error: "Sleeve 'momentum' targets 150% of its capital. Weights above 100% need financing terms this plan does not model." })
    }));
    render(<PortfolioRebalancePlanPanel />);

    fillValidPlan();
    fireEvent.click(screen.getByRole("button", { name: "Prepare plan" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Weights above 100% need financing terms");
    expect(screen.queryByRole("region", { name: "Rebalance plan" })).not.toBeInTheDocument();
  });

  it("clears a prepared plan when an input changes, so a stale plan is never read as current", async () => {
    vi.mocked(previewSleeveRebalance).mockResolvedValue(plan());
    render(<PortfolioRebalancePlanPanel />);

    fillValidPlan();
    fireEvent.click(screen.getByRole("button", { name: "Prepare plan" }));
    await screen.findByRole("region", { name: "Rebalance plan" });
    fill(/Settled cash/, "50000");

    expect(screen.queryByRole("region", { name: "Rebalance plan" })).not.toBeInTheDocument();
  });

  it("loads equity holdings and cash from the execution account and says what it left out", async () => {
    vi.mocked(getExecutionAccountSnapshot).mockResolvedValue({ cash: 25000, portfolioValue: 125000, unrealisedPnl: 0, realisedPnl: 0, positionCount: 2, asOf: "2026-12-14T15:00:00Z" });
    vi.mocked(getExecutionBlotter).mockResolvedValue({
      isBrokerBacked: false, isLive: false, source: "paper", statusMessage: "", asOf: "2026-12-14T15:00:00Z",
      positions: [
        { positionKey: "1", symbol: "AAPL", underlyingSymbol: "AAPL", productDescription: "", quantity: 300, averageCostBasis: 150, marketPrice: 200, marketValue: 60000, unrealisedPnl: 0, realisedPnl: 0, assetClass: "equity", side: "long" },
        { positionKey: "2", symbol: "AAPL261218C00200000", underlyingSymbol: "AAPL", productDescription: "", quantity: 2, averageCostBasis: 4, marketPrice: 5, marketValue: 1000, unrealisedPnl: 0, realisedPnl: 0, assetClass: "option", side: "long" }
      ]
    });
    render(<PortfolioRebalancePlanPanel />);

    fireEvent.click(screen.getByRole("button", { name: /Load holdings and cash/ }));

    await waitFor(() => expect(screen.getByLabelText(/Holdings and prices/)).toHaveValue("AAPL, 300, 200"));
    expect(screen.getByLabelText(/Settled cash/)).toHaveValue("");
    expect(screen.getByRole("status")).toHaveTextContent("1 position was left out");
    expect(screen.getByRole("status")).toHaveTextContent("simulated book");
    expect(screen.getByRole("status")).toHaveTextContent("Settled cash is left empty: the simulated book does not separate settled from unsettled cash.");
    expect(screen.getByRole("status")).toHaveTextContent("total cash is 25,000.00");
  });

  const fundAccountId = "11111111-1111-1111-1111-111111111111";
  const brokerReport = { fundAccountId, settledCash: 18000.5, currency: "USD", reportedAt: "2026-12-14T14:55:00Z", freshness: "Current" };
  const load = async (reports: unknown, holdsPositions = true) => {
    vi.mocked(getExecutionAccountSnapshot).mockResolvedValue({ cash: 25000, portfolioValue: 125000, unrealisedPnl: 0, realisedPnl: 0, positionCount: 1, asOf: "2026-12-14T15:00:00Z" });
    vi.mocked(getExecutionBlotter).mockResolvedValue({
      isBrokerBacked: true, isLive: false, source: "Broker", statusMessage: "", asOf: "2026-12-14T15:00:00Z",
      positions: !holdsPositions ? [] : [{ positionKey: `${fundAccountId.replace(/-/g, "")}/abc`, symbol: "AAPL", underlyingSymbol: "AAPL", productDescription: "", quantity: 300, averageCostBasis: 150, marketPrice: 200, marketValue: 60000, unrealisedPnl: 0, realisedPnl: 0, assetClass: "equity", side: "long" }]
    });
    if (reports instanceof Error) vi.mocked(getBrokerFinancingCapacity).mockRejectedValue(reports);
    else vi.mocked(getBrokerFinancingCapacity).mockResolvedValue({ accounts: reports } as never);
    render(<PortfolioRebalancePlanPanel />);
    fireEvent.click(screen.getByRole("button", { name: /Load holdings and cash/ }));
    await screen.findByText(/^Loaded /);
  };

  it("fills settled cash with the broker's own figure for the same account, not total cash", async () => {
    await load([{ ...brokerReport, fundAccountId: "22222222-2222-2222-2222-222222222222", settledCash: 999 }, brokerReport]);
    expect(screen.getByLabelText(/Settled cash/)).toHaveValue("18000.5");
    expect(screen.getByText(/^Settled cash is what the broker reported on Dec 14, 2026/)).toBeVisible();
    expect(screen.queryByText(/out of date/)).toBeNull();
  });

  it("leaves settled cash empty when the account holds nothing, even with one broker report", async () => {
    await load([brokerReport], false);
    expect(screen.getByLabelText(/Settled cash/)).toHaveValue("");
    expect(screen.getByRole("status")).toHaveTextContent("the account holds no positions, so the broker report that belongs to it cannot be confirmed");
  });

  it("keeps the report date and a warning beside an old settled figure after the plan is prepared", async () => {
    vi.mocked(previewSleeveRebalance).mockResolvedValue(plan());
    await load([{ ...brokerReport, reportedAt: "2026-11-02T14:55:00Z", freshness: "Stale" }]);
    fill(/Account or portfolio/, "paper-1");
    fill(/Sleeves: one per line/, "momentum, 100000, AAPL 50%");
    fireEvent.click(screen.getByRole("button", { name: "Prepare plan" }));
    await screen.findByRole("region", { name: "Rebalance plan" });
    expect(screen.getByText(/reported on Nov 2, 2026.*Warning: that report is out of date/)).toBeVisible();
    fill(/Settled cash/, "700");
    expect(screen.queryByText(/out of date/)).toBeNull();
  });

  it("clears the broker's settled cash when the plan currency changes, and keeps a typed figure", async () => {
    vi.mocked(previewSleeveRebalance).mockResolvedValue(plan());
    await load([brokerReport]);
    fill(/^Currency/, "usd");
    expect(screen.getByLabelText(/Settled cash/)).toHaveValue("18000.5");
    fill(/^Currency/, "EUR");
    expect(screen.getByLabelText(/Settled cash/)).toHaveValue("");
    expect(screen.getByRole("status")).toHaveTextContent("Settled cash was cleared: the broker's figure is in USD");

    fill(/Account or portfolio/, "paper-1");
    fill(/Sleeves: one per line/, "momentum, 100000, AAPL 50%");
    fireEvent.click(screen.getByRole("button", { name: "Prepare plan" }));
    await screen.findByRole("region", { name: "Rebalance plan" });
    expect(vi.mocked(previewSleeveRebalance).mock.calls[0][0]).toMatchObject({ currency: "EUR", settledCash: null });

    fill(/Settled cash/, "700");
    fill(/^Currency/, "GBP");
    expect(screen.getByLabelText(/Settled cash/)).toHaveValue("700");
  });

  it.each([
    ["the broker did not report it", [{ ...brokerReport, settledCash: null }]],
    ["reports in EUR and the plan is in USD", [{ ...brokerReport, currency: "EUR" }]],
    ["could not be identified", [{ ...brokerReport, fundAccountId: "22222222-2222-2222-2222-222222222222" }]],
    ["account report could not be read", new Error("403")]
  ])("leaves settled cash empty when %s", async (reason, reports) => {
    await load(reports);
    expect(screen.getByLabelText(/Settled cash/)).toHaveValue("");
    expect(screen.getByRole("status")).toHaveTextContent(reason);
  });

  it("keeps the typed inputs when the execution account cannot be read", async () => {
    vi.mocked(getExecutionAccountSnapshot).mockRejectedValue(new Error("503 execution service unavailable"));
    vi.mocked(getExecutionBlotter).mockResolvedValue({ positions: [], isBrokerBacked: false, isLive: false, source: "", statusMessage: "", asOf: "" });
    render(<PortfolioRebalancePlanPanel />);

    fill(/Holdings and prices/, "AAPL, 1, 1");
    fireEvent.click(screen.getByRole("button", { name: /Load holdings and cash/ }));

    expect(await screen.findByRole("alert")).toHaveTextContent("could not be read");
    expect(screen.getByLabelText(/Holdings and prices/)).toHaveValue("AAPL, 1, 1");
  });
});
