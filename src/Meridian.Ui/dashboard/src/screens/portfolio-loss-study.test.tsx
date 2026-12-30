import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { MemoryRouter, useLocation, useNavigate } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { studyHoldingsLosses } from "@/lib/api/holdings-loss-study.api";
import { PortfolioLossStudyPanel } from "@/screens/portfolio-loss-study";
import type { HoldingsLossHolding, HoldingsLossMeasure, HoldingsLossStudy } from "@/types/holdings-loss-study";

vi.mock("@/lib/api/holdings-loss-study.api", () => ({ studyHoldingsLosses: vi.fn() }));
const api = vi.mocked(studyHoldingsLosses);

const measure = (expectedShortfall: number, overrides: Partial<HoldingsLossMeasure> = {}): HoldingsLossMeasure => ({
  valueAtRisk: 600, expectedShortfall, expectedShortfallOfPortfolio: 0.007, worstLoss: 800, worstDate: "2026-11-27", annualVolatility: 3000, ...overrides
});
const holding = (symbol: string, overrides: Partial<HoldingsLossHolding> = {}): HoldingsLossHolding => ({
  symbol, quantity: 10, marketValue: 10000, valuedAt: "mark", valuedOn: null, source: "alpha", priceBasis: "FullyAdjusted", storedSources: ["alpha"], excluded: null,
  shortfallContribution: 750, volatilityContribution: 1, proposedMarketValue: null, proposedShortfallContribution: null, ...overrides
});
const study = (overrides: Partial<HoldingsLossStudy> = {}): HoldingsLossStudy => ({
  status: "studied", summary: "On the worst 5% of 250 past sessions, today's holdings would have lost 700.00 USD on average.", asOf: "2026-12-21T21:00:00Z",
  currency: "USD", portfolioValue: 100000, requestedSessions: 250, confidence: 0.95, priceBasis: "adjusted", coveredGrossShare: 1,
  from: "2025-12-20", to: "2026-12-18", sessions: 250, skippedSessions: 0, tailSessions: 12.5, reading: "measured",
  current: measure(700), proposed: null, proposalUnavailable: null,
  holdings: [holding("AAA"), holding("BBB", { quantity: -5, marketValue: -5000, shortfallContribution: -50 })],
  worstDays: [{ date: "2026-11-27", change: -800, proposedChange: null, moves: [{ symbol: "AAA", change: -1000, return: -0.1 }, { symbol: "BBB", change: 200, return: -0.04 }], otherChange: 0 }],
  series: [{ date: "2026-11-26", change: 5, proposedChange: null }, { date: "2026-11-27", change: -800, proposedChange: null }],
  sourceComparison: null, checks: [], limitations: ["Not a forecast."], inputDigest: "a".repeat(64), ...overrides
});

let address = "";
function Address() {
  const location = useLocation();
  const navigate = useNavigate();
  address = location.search;
  return <>
    <button type="button" onClick={() => navigate("/portfolio?fundAccountId=other")}>Other account</button>
    <button type="button" onClick={() => navigate("/portfolio?fundAccountId=abc&lossSessions=60")}>Another study</button>
  </>;
}
const open = (path = "/portfolio") => render(<MemoryRouter initialEntries={[path]}><Address /><PortfolioLossStudyPanel /></MemoryRouter>);
const run = () => fireEvent.click(screen.getByRole("button", { name: "Study holdings" }));

beforeEach(() => {
  vi.resetAllMocks();
  api.mockResolvedValue(study());
});

describe("PortfolioLossStudyPanel", () => {
  it("waits to be asked, then shows the loss, what drove it and the worst days, and keeps the inputs in the address", async () => {
    const { container } = open();
    expect(api).not.toHaveBeenCalled();
    fireEvent.change(screen.getByLabelText("Past days"), { target: { value: "500" } });
    run();

    const figures = await screen.findByRole("table", { name: "Loss figures" });
    expect(within(figures).getByText("700.00 USD")).toBeInTheDocument();
    expect(within(figures).getByText("0.7% of portfolio value")).toBeInTheDocument();
    expect(within(screen.getByRole("table", { name: "Holdings in the loss study" })).getByText("-50.00 USD")).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Worst past days for these holdings" })).toHaveTextContent("AAA -10% (-1,000.00 USD), BBB -4% (+200.00 USD)");
    expect(api.mock.calls[0][0]).toEqual({ sessions: 500, confidence: 0.95, priceBasis: "adjusted", barSource: null, trades: [] });
    expect(new URLSearchParams(address).get("lossSessions")).toBe("500");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("reopens the study an address names, for the account in it", async () => {
    api.mockResolvedValue(study({ proposed: measure(325, { valueAtRisk: 300 }) }));
    open("/portfolio?fundAccountId=abc&lossSessions=125&lossConfidence=0.99&lossTrades=AAA+-50");
    const figures = await screen.findByRole("table", { name: "Loss figures" });
    expect(api).toHaveBeenCalledTimes(1);
    expect(api.mock.calls[0][0]).toMatchObject({ sessions: 125, confidence: 0.99, trades: [{ symbol: "AAA", quantity: -50 }] });
    expect(api.mock.calls[0][1]).toBe("abc");
    expect(within(figures).getByText("325.00 USD")).toBeInTheDocument();
    expect(within(figures).getByText("-375.00 USD")).toBeInTheDocument();
  });

  it("clears one account's figures when the account changes", async () => {
    open("/portfolio?fundAccountId=abc&lossSessions=250");
    await screen.findByRole("table", { name: "Loss figures" });
    fireEvent.click(screen.getByRole("button", { name: "Other account" }));
    await waitFor(() => expect(screen.queryByRole("table", { name: "Loss figures" })).not.toBeInTheDocument());
    expect(api).toHaveBeenCalledTimes(1);
  });

  it("follows navigation to another study and does not run its own twice", async () => {
    open("/portfolio?fundAccountId=abc&lossSessions=250");
    await screen.findByRole("table", { name: "Loss figures" });
    run();
    await waitFor(() => expect(api).toHaveBeenCalledTimes(2));
    fireEvent.click(screen.getByRole("button", { name: "Another study" }));
    await waitFor(() => expect(api).toHaveBeenCalledTimes(3));
    expect(api.mock.calls[2][0].sessions).toBe(60);
    expect(screen.getByLabelText("Past days")).toHaveValue("60");
  });

  it("studies the account named by the page's other account key", async () => {
    open("/portfolio?accountId=abc&lossSessions=250");
    await screen.findByRole("table", { name: "Loss figures" });
    expect(api.mock.calls[0][1]).toBe("abc");
  });

  it("marks earlier figures as earlier while a new study runs", async () => {
    open();
    run();
    await screen.findByRole("table", { name: "Loss figures" });
    api.mockReturnValue(new Promise(() => undefined));
    fireEvent.change(screen.getByLabelText("Look at the worst"), { target: { value: "0.99" } });
    run();
    expect(screen.getByText("The figures below are from the previous inputs.")).toBeInTheDocument();
  });

  it("names the holdings left out and never shows them as riskless", async () => {
    api.mockResolvedValue(study({ status: "partial", coveredGrossShare: 0.5, reading: "small-sample",
      holdings: [holding("AAA"), holding("NEW", { source: null, shortfallContribution: null, excluded: "No daily bars are stored." })] }));
    open();
    run();
    expect(await screen.findByText("1 left out")).toBeInTheDocument();
    expect(screen.getByText("Few bad days to go on")).toBeInTheDocument();
    expect(screen.getByText(/cover 50% of gross holdings by value/)).toHaveTextContent("They say nothing about NEW");
    const row = within(screen.getByRole("table", { name: "Holdings in the loss study" })).getByRole("row", { name: /NEW/ });
    expect(row).toHaveTextContent("Not measured");
    expect(row).toHaveTextContent("No daily bars are stored.");
  });

  it("shows how providers differ and lets the operator read another one", async () => {
    const compared = study({
      holdings: [holding("DUAL", { storedSources: ["alpha", "beta"] })],
      sourceComparison: {
        sources: [{ source: "alpha", priceBases: ["FullyAdjusted"], measure: measure(750) }, { source: "beta", priceBases: ["SplitAdjusted"], measure: measure(900) }],
        symbols: ["DUAL"], leftOut: ["SOLO"], sessions: 248, widestDate: "2026-12-03", widestDifference: 300, widestSymbol: "DUAL", widestReturns: [-0.05, -0.08], unavailable: null
      }
    });
    api.mockResolvedValue(compared);
    open("/portfolio?lossSource=alpha");
    const table = await screen.findByRole("table", { name: "Loss figures by data provider" });
    expect(within(table).getByText("900.00 USD")).toBeInTheDocument();
    expect(screen.getByText(/They differ most on 2026-12-03, by 300.00 USD, mainly on DUAL: alpha -5%, beta -8%/)).toBeInTheDocument();
    expect(screen.getByText(/Not compared: SOLO/)).toBeInTheDocument();
    expect(screen.getByText(/adjust prices differently/)).toBeInTheDocument();
    fireEvent.click(within(table).getByRole("button", { name: "Study with beta prices" }));
    await waitFor(() => expect(api).toHaveBeenCalledTimes(2));
    expect(api.mock.calls[1][0].barSource).toBe("beta");
    expect(new URLSearchParams(address).get("lossSource")).toBe("beta");
  });

  it("gives reasons instead of figures when nothing could be measured", async () => {
    api.mockResolvedValue(study({ status: "unavailable", summary: "None of the holdings has the stored history this study needs.", current: null, series: [], worstDays: [],
      holdings: [holding("AAA", { excluded: "No daily bars are stored.", shortfallContribution: null })] }));
    open();
    run();
    expect(await screen.findByText("No figure")).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Loss figures" })).not.toBeInTheDocument();
    expect(screen.getByRole("list", { name: "Why holdings were left out" })).toHaveTextContent("AAA: No daily bars are stored.");
  });

  it("lists what to fix without calling the host, and says when figures belong to earlier inputs", async () => {
    open();
    run();
    await screen.findByRole("table", { name: "Loss figures" });
    fireEvent.change(screen.getByLabelText(/Trades to try/), { target: { value: "AAPL lots" } });
    expect(screen.getByText("The figures below are from the previous inputs.")).toBeInTheDocument();
    run();
    expect(screen.getByRole("alert", { name: "Fix before studying" })).toHaveTextContent("AAPL lots");
    expect(api).toHaveBeenCalledTimes(1);
  });

  it("reports a refused study and offers a retry", async () => {
    api.mockRejectedValueOnce(new Error("The portfolio is not available for this scope."));
    open();
    run();
    expect(await screen.findByText("The loss study could not run.")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));
    expect(await screen.findByRole("table", { name: "Loss figures" })).toBeInTheDocument();
  });
});

describe("daily loss distribution", () => {
  const value = (x: number) => ({ value: x, unavailable: null });
  const flat = { value: null, unavailable: "Zero variance" };
  const current = { meanLoss: value(0), standardDeviation: value(Math.sqrt(3)), skewness: value(2 / Math.sqrt(3)), excessKurtosis: value(-2 / 3) };
  const distribution = {
    method: "distribution/1", convention: "Equal sessions, population moments (N)", sessions: 250, from: "2025-12-20", to: "2026-12-18",
    currency: "USD", coveredGrossShare: 1, skippedSessions: 0, current,
    proposed: { ...current, standardDeviation: value(0), skewness: flat, excessKurtosis: flat },
    change: { ...current, meanLoss: value(-1e-14), standardDeviation: value(-Math.sqrt(3)), skewness: flat, excessKurtosis: flat }, comparisonUnavailable: null
  };

  it("hides a stale delta when the proposed statistic is unavailable", async () => {
    const change = { ...distribution.change, skewness: value(42) };
    api.mockResolvedValue(study({ distribution: { ...distribution, change }, proposed: measure(0) }));
    open();
    run();
    const table = await screen.findByRole("table", { name: "Daily loss distribution" });
    expect(within(table).getAllByText("Zero variance")).toHaveLength(4);
    expect(table).not.toHaveTextContent("42.000");
  });

  it("labels the loss sign, reads supplied deltas and distinguishes zero from unavailable", async () => {
    api.mockResolvedValue(study({ distribution, proposed: measure(0) }));
    const { container } = open();
    run();
    const table = await screen.findByRole("table", { name: "Daily loss distribution" });
    expect(table).toHaveTextContent("Proposed minus current");
    expect(screen.getByRole("region", { name: "Daily loss distribution scroll area" })).toHaveAttribute("tabindex", "0");
    expect(table).toHaveTextContent("0.00 USD");
    expect(table).not.toHaveTextContent("-0.00 USD");
    expect(table).toHaveTextContent("-1.73 USD");
    expect(table).toHaveTextContent("1.155");
    expect(table).toHaveTextContent("-0.667");
    expect(within(table).getAllByText("Zero variance")).toHaveLength(4);
    expect(screen.getByText(/Positive means loss/)).toHaveTextContent("250 stored sessions");
    expect((await axe(container)).violations).toEqual([]);
    api.mockRejectedValueOnce(new Error("Read failed"));
    run();
    await waitFor(() => expect(table).not.toBeInTheDocument());
  });

  it("discards a superseded response and keeps an absent proposal distinct from a sale to zero", async () => {
    let finish!: (result: HoldingsLossStudy) => void;
    const pending = new Promise<HoldingsLossStudy>(resolve => { finish = resolve; });
    api.mockReturnValueOnce(pending).mockResolvedValueOnce(study({
      sessions: 60, requestedSessions: 60,
      distribution: { ...distribution, sessions: 60, proposed: null, change: null, comparisonUnavailable: "No proposal" }
    }));
    open("/portfolio?fundAccountId=abc&lossSessions=250");
    await waitFor(() => expect(api).toHaveBeenCalledTimes(1));
    fireEvent.click(screen.getByRole("button", { name: "Another study" }));
    const table = await screen.findByRole("table", { name: "Daily loss distribution" });
    expect(table).not.toHaveTextContent("After the trades");
    await act(async () => {
      finish(study({ distribution, proposed: measure(0) }));
      await pending;
    });
    expect(screen.getByText(/Positive means loss/)).toHaveTextContent("60 stored sessions");
    expect(screen.getByRole("table", { name: "Daily loss distribution" })).not.toHaveTextContent("Proposed minus current");
  });

  it("shows why a delta is unavailable when the currency is unknown", async () => {
    api.mockResolvedValueOnce(study({
      currency: null, proposed: measure(0),
      distribution: { ...distribution, currency: null, change: null, comparisonUnavailable: "Currency unknown" }
    }));
    open();
    run();
    const table = await screen.findByRole("table", { name: "Daily loss distribution" });
    expect(table).not.toHaveTextContent("USD");
    expect(within(table).getAllByText("Currency unknown")).toHaveLength(4);
  });

  it.each([undefined, null, { ...distribution, convention: "sample" }, { ...distribution, sessions: 249 }, { ...distribution, currency: "EUR" }])(
    "withholds absent or mismatched diagnostics (%#)", async data => {
      api.mockResolvedValue(study({ distribution: data }));
      open();
      run();
      expect(await screen.findByText(/Daily loss distribution unavailable/)).toBeInTheDocument();
      expect(screen.queryByRole("table", { name: "Daily loss distribution" })).toBeNull();
    });
});
