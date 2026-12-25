import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { MemoryRouter, useLocation, useNavigate } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { evaluateHoldingsScenario, listHoldingsScenarioRecords } from "@/lib/api/holdings-scenario.api";
import { PortfolioScenarioPanel } from "@/screens/portfolio-scenario";
import { OrderLossStudyLink } from "@/screens/trading-screen.loss-study-link";
import type { HoldingsScenario, HoldingsScenarioHolding, HoldingsScenarioMeasure } from "@/types/holdings-scenario";

vi.mock("@/lib/api/holdings-scenario.api", () => ({ evaluateHoldingsScenario: vi.fn(), listHoldingsScenarioRecords: vi.fn(), keepHoldingsScenario: vi.fn(), readHoldingsScenarioRecord: vi.fn(), compareHoldingsScenarioSince: vi.fn(), deleteHoldingsScenarioRecord: vi.fn() }));
const api = vi.mocked(evaluateHoldingsScenario);

const PUT = "SPX270618P05000000";
const measure = (change: number, overrides: Partial<HoldingsScenarioMeasure> = {}): HoldingsScenarioMeasure => ({
  change, ofPortfolio: change / 500000, priceEffect: change, volatilityEffect: 0, rateEffect: 0, timeEffect: 0, interaction: 0, straightLineChange: change, ...overrides
});
const share = (overrides: Partial<HoldingsScenarioHolding> = {}): HoldingsScenarioHolding => ({
  symbol: "SPX", quantity: 100, marketValue: 500000, kind: "share", underlying: "SPX", underlyingPrice: 5000, priceChangePercent: -20, impliedVolatility: null, scenarioVolatility: null,
  expires: null, change: -100000, proposedQuantity: null, proposedChange: null, excluded: null, ...overrides
});
const scenario = (overrides: Partial<HoldingsScenario> = {}): HoldingsScenario => ({
  status: "evaluated", summary: "If prices fell 20%, today's holdings would lose 100,000.00 USD.", modelVersion: "holdings-scenario/1", asOf: "2026-12-22T21:00:00Z", currency: "USD",
  portfolioValue: 500000, assumptions: { priceChangePercent: -20, symbolMoves: [], volatilityChangePoints: 0, rateChangeBasisPoints: 0, daysLater: 0, optionRatePercent: 4, optionDividendYieldPercent: 0, lossLimitPercent: null, trades: [] },
  pricesFrom: "2026-12-22T20:59:00Z", pricesTo: "2026-12-22T21:00:01Z", coveredGrossShare: 1, current: measure(-100000), proposed: null, proposalUnavailable: null, holdings: [share()],
  grid: { priceChangePercents: [-20, 0], volatilityChangePoints: [0], cells: [[{ change: -100000, proposedChange: null }], [{ change: 0, proposedChange: null }]] },
  lossLimit: null, lossLimitUnavailable: null, checks: [], methodology: ["Shares change in proportion."], limitations: ["Not a forecast."], inputDigest: "b".repeat(64), ...overrides
});
const hedged = () => scenario({
  current: measure(-100000),
  proposed: measure(-24691.51, { priceEffect: -31021.3, volatilityEffect: 20726.6, timeEffect: -4377.01, interaction: -10019.8, straightLineChange: -58399.8 }),
  holdings: [share({ proposedQuantity: 100, proposedChange: -100000 }), share({ symbol: PUT, quantity: 0, marketValue: 0, kind: "option", impliedVolatility: 0.2, scenarioVolatility: 0.35, expires: "2027-06-18", change: 0, proposedQuantity: 1, proposedChange: 75308.49 })],
  grid: { priceChangePercents: [-20, 0], volatilityChangePoints: [0, 10], cells: [[{ change: -100000, proposedChange: -31021 }, { change: -100000, proposedChange: -28000 }], [{ change: 0, proposedChange: 0 }, { change: 0, proposedChange: 13800 }]] },
  lossLimit: { lossPercent: 10, lossAmount: 50000, searchedFromPercent: -95, searchedToPercent: 100, falling: { status: "reached", priceChangePercent: -10 }, rising: { status: "not-reached", priceChangePercent: null },
    proposedFalling: { status: "not-reached", priceChangePercent: null }, proposedRising: { status: "already-reached", priceChangePercent: 0 } }
});

let address = "";
function Address() {
  const location = useLocation();
  const navigate = useNavigate();
  address = location.search;
  return <button type="button" onClick={() => navigate("/portfolio?fundAccountId=other")}>Other account</button>;
}
const open = (path = "/portfolio") => render(<MemoryRouter initialEntries={[path]}><Address /><PortfolioScenarioPanel /></MemoryRouter>);
const run = () => fireEvent.click(screen.getByRole("button", { name: "Reprice holdings" }));

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(listHoldingsScenarioRecords).mockResolvedValue({ records: [], unreadable: 0, notShown: 0 });
  api.mockResolvedValue(scenario());
});

describe("PortfolioScenarioPanel", () => {
  it("waits to be asked, then labels the result hypothetical and shows only the causes that apply", async () => {
    const { container } = open();
    expect(api).not.toHaveBeenCalled();
    fireEvent.change(screen.getByLabelText("Price change (%)"), { target: { value: "-20" } });
    run();

    const causes = await screen.findByRole("table", { name: "Change in value by cause" });
    expect(screen.getByText("Hypothetical")).toBeInTheDocument();
    expect(within(causes).getAllByRole("row")).toHaveLength(3);
    expect(causes).toHaveTextContent("-20% of portfolio value");
    expect(screen.queryByText(/Options bend the result/)).not.toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Change in value of holdings now" })).toHaveTextContent("-100,000");
    expect(screen.queryByRole("table", { name: "Price move that reaches the loss" })).not.toBeInTheDocument();
    expect(new URLSearchParams(address).get("scenarioPrice")).toBe("-20");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("compares a hedge with the holdings, says what a straight line would miss, and where the loss is reached", async () => {
    api.mockResolvedValue(hedged());
    const { container } = open(`/portfolio?fundAccountId=abc&scenarioVolatility=15&scenarioLoss=10&scenarioTrades=${PUT}+1`);
    const causes = await screen.findByRole("table", { name: "Change in value by cause" });
    expect(api.mock.calls[0][0]).toMatchObject({ volatilityChangePoints: 15, lossLimitPercent: 10, trades: [{ symbol: PUT, quantity: 1 }] });
    expect(api.mock.calls[0][1]).toBe("abc");
    expect(within(causes).getByRole("row", { name: /Change in value/ })).toHaveTextContent("+75,308.49 USD");
    expect(within(causes).getByRole("row", { name: /Only when they change together/ })).toHaveTextContent("-10,019.80 USD");
    expect(within(causes).queryByRole("row", { name: /interest rates/ })).not.toBeInTheDocument();
    expect(screen.getByText(/Options bend the result/)).toHaveTextContent("-58,399.80 USD after the trades");
    const reach = screen.getByRole("table", { name: "Price move that reaches the loss" });
    expect(within(reach).getByRole("row", { name: /If prices fall/ })).toHaveTextContent("-10%Not reached by -95%");
    expect(within(reach).getByRole("row", { name: /If prices rise/ })).toHaveTextContent("Not reached by +100%Reached before prices move");
    expect(screen.getByRole("table", { name: "Change in value after the trades" })).toHaveTextContent("+13,800");
    expect(within(screen.getByRole("table", { name: "Holdings in the scenario" })).getByRole("row", { name: new RegExp(PUT) })).toHaveTextContent("Volatility 20% now, 35% in the scenario");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("names what was left out and never shows it as no change", async () => {
    api.mockResolvedValue(scenario({ status: "partial", coveredGrossShare: 0.5, pricesFrom: null, pricesTo: null, checks: ["Check the marks."],
      lossLimit: { ...hedged().lossLimit!, proposedFalling: null, proposedRising: null },
      holdings: [share(), share({ symbol: "NOTE", kind: null, change: null, excluded: "It is a bond." })] }));
    open();
    run();
    expect(await screen.findByText("1 left out")).toBeInTheDocument();
    expect(screen.getByText(/cover 50% of gross holdings by value/)).toHaveTextContent("They say nothing about NOTE");
    expect(screen.getByText(/does not say when every price was observed/)).toBeInTheDocument();
    expect(screen.getByText(/the real answer may be nearer/)).toBeInTheDocument();
    const row = within(screen.getByRole("table", { name: "Holdings in the scenario" })).getByRole("row", { name: /NOTE/ });
    expect(row).toHaveTextContent("Not measured");
    expect(row).toHaveTextContent("It is a bond.");
  });

  it("gives reasons instead of figures when nothing could be repriced", async () => {
    api.mockResolvedValue(scenario({ status: "unavailable", summary: "None of the holdings could be repriced.", current: null, grid: null, methodology: [], limitations: [], inputDigest: null,
      holdings: [share({ kind: null, change: null, excluded: "It has no current price." }), share({ symbol: "LATE", kind: null, change: null })] }));
    open();
    run();
    expect(await screen.findByText("No figure")).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Change in value by cause" })).not.toBeInTheDocument();
    const table = screen.getByRole("table", { name: "Holdings in the scenario" });
    expect(table).toHaveTextContent("It has no current price.");
    expect(within(table).getByRole("row", { name: /LATE/ })).toHaveTextContent("Not measuredNot repriced.");
  });

  it("lists what to fix without asking the host, and clears figures when the account changes", async () => {
    open("/portfolio?fundAccountId=abc&scenarioPrice=-20");
    await screen.findByRole("table", { name: "Change in value by cause" });
    fireEvent.click(screen.getByRole("button", { name: "Other account" }));
    await waitFor(() => expect(screen.queryByRole("table", { name: "Change in value by cause" })).not.toBeInTheDocument());
    fireEvent.change(screen.getByLabelText("Days that pass"), { target: { value: "soon" } });
    run();
    expect(screen.getByRole("alert", { name: "Fix before repricing" })).toHaveTextContent("Enter a number for the days that pass.");
    expect(api).toHaveBeenCalledTimes(1);
  });

  it("reports a refused scenario and offers a retry", async () => {
    api.mockRejectedValueOnce(new Error("The portfolio is not available for this scope."));
    open();
    run();
    expect(await screen.findByText("The scenario could not run.")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));
    expect(await screen.findByRole("table", { name: "Change in value by cause" })).toBeInTheDocument();
  });

  it("opens from an option order, which the loss study cannot replay", () => {
    render(<MemoryRouter><OrderLossStudyLink symbol={PUT} side="Buy" quantity="1" /></MemoryRouter>);
    expect(screen.getAllByRole("link")).toHaveLength(1);
    expect(screen.getByRole("link", { name: /change a market fall/ })).toHaveAttribute("href", expect.stringContaining(`scenarioTrades=${PUT}+1`));
  });
});
