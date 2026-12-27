import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { MemoryRouter, useLocation, useNavigate } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { evaluateHoldingsScenario, listHoldingsScenarioRecords } from "@/lib/api/holdings-scenario.api";
import { studyHoldingsLosses } from "@/lib/api/holdings-loss-study.api";
import { listHoldingsReplayRecords, replayHoldingsPeriod } from "@/lib/api/holdings-period-replay.api";
import { PortfolioPeriodReplayPanel } from "@/screens/portfolio-period-replay";
import { PortfolioRiskStudies } from "@/screens/portfolio-risk-studies";
import type { HoldingsPeriodReplay, HoldingsReplayHolding, HoldingsReplayMeasure } from "@/types/holdings-period-replay";

vi.mock("@/lib/api/holdings-period-replay.api", () => ({ replayHoldingsPeriod: vi.fn(), listHoldingsReplayRecords: vi.fn(), keepHoldingsReplay: vi.fn(), readHoldingsReplayRecord: vi.fn(), compareHoldingsReplaySince: vi.fn(), deleteHoldingsReplayRecord: vi.fn() }));
vi.mock("@/lib/api/holdings-scenario.api", () => ({ evaluateHoldingsScenario: vi.fn(), listHoldingsScenarioRecords: vi.fn(), keepHoldingsScenario: vi.fn(), readHoldingsScenarioRecord: vi.fn(), compareHoldingsScenarioSince: vi.fn(), deleteHoldingsScenarioRecord: vi.fn(), compareHoldingsChoices: vi.fn() }));
vi.mock("@/lib/api/holdings-loss-study.api", () => ({ studyHoldingsLosses: vi.fn() }));
const api = vi.mocked(replayHoldingsPeriod);
const scenarioApi = vi.mocked(evaluateHoldingsScenario);
const lossApi = vi.mocked(studyHoldingsLosses);

const measure = (overrides: Partial<HoldingsReplayMeasure> = {}): HoldingsReplayMeasure => ({
  endChange: -2000, endOfPortfolio: -0.02, worstChange: -8500, worstOfPortfolio: -0.085, worstDate: "2020-03-18",
  largestFall: 9000, fallFrom: "2020-02-20", fallTo: "2020-03-18", recoveredOn: null, ...overrides
});
const holding = (symbol: string, overrides: Partial<HoldingsReplayHolding> = {}): HoldingsReplayHolding => ({
  symbol, quantity: 100, marketValue: 20000, kind: "share", underlying: symbol, standIn: null, source: "alpha", priceBasis: "FullyAdjusted", storedSources: ["alpha"],
  periodReturn: -0.1, returnAtWorst: -0.425, change: -2000, changeAtWorst: -8500, expiresOn: null, proposedQuantity: null, proposedChange: null, sourceMoves: [], excluded: null, leftOut: null, ...overrides
});
const replay = (overrides: Partial<HoldingsPeriodReplay> = {}): HoldingsPeriodReplay => ({
  status: "replayed", summary: "If 2020-02-19 to 2020-03-23 happened again, today's holdings would lose 2,000.00 USD by the end.", modelVersion: "holdings-period-replay/1", asOf: "2026-12-22T21:00:00Z",
  currency: "USD", portfolioValue: 100000,
  assumptions: { from: "2020-02-19", to: "2020-03-23", stretchSessions: null, searchSessions: 1000, priceBasis: "adjusted", barSource: null, volatilityChangePoints: 0, optionRatePercent: 4, optionDividendYieldPercent: 0, standIns: [], trades: [] },
  from: "2020-02-19", to: "2020-03-23", sessions: 23, skippedSessions: 0, coveredGrossShare: 1, current: measure(), proposed: null, proposalUnavailable: null,
  path: [{ date: "2020-02-19", change: 0, proposedChange: null }, { date: "2020-03-18", change: -8500, proposedChange: null }, { date: "2020-03-23", change: -2000, proposedChange: null }],
  holdings: [holding("AAA")], search: null, checks: [], methodology: ["Always from the first close."], limitations: ["Not a forecast."], inputDigest: "c".repeat(64), ...overrides
});
const stretch = (from: string, to: string, change: number, proposedChange: number | null = null) => ({ from, to, change, ofPortfolio: change / 100000, proposedChange, mainSymbol: "AAA", mainChange: change });

let address = { search: "", hash: "" };
function Address() {
  const { search, hash } = useLocation();
  const navigate = useNavigate();
  address = { search, hash };
  return <button type="button" onClick={() => navigate(-1)}>Back</button>;
}
const open = (path = "/portfolio") => render(<MemoryRouter initialEntries={[path]}><Address /><PortfolioPeriodReplayPanel /></MemoryRouter>);
const openAll = (path = "/portfolio") => render(<MemoryRouter initialEntries={[path]}><Address /><PortfolioRiskStudies /></MemoryRouter>);
const run = () => fireEvent.click(screen.getByRole("button", { name: "Replay holdings" }));

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(listHoldingsScenarioRecords).mockResolvedValue({ records: [], unreadable: 0, notShown: 0 });
  vi.mocked(listHoldingsReplayRecords).mockResolvedValue({ records: [], unreadable: 0, notShown: 0 });
  api.mockResolvedValue(replay());
  scenarioApi.mockReturnValue(new Promise(() => undefined));
  lossApi.mockReturnValue(new Promise(() => undefined));
});

describe("PortfolioPeriodReplayPanel", () => {
  it("replays a known period and shows the low the end hides", async () => {
    const { container } = open();
    expect(api).not.toHaveBeenCalled();
    fireEvent.change(screen.getByLabelText("Period"), { target: { value: "covid" } });
    expect(screen.getByLabelText("First date")).toHaveValue("2020-02-19");
    run();

    const figures = await screen.findByRole("table", { name: "Replay figures" });
    expect(screen.getByText("Hypothetical")).toBeInTheDocument();
    expect(figures).toHaveTextContent("-2,000.00 USD-2% of portfolio value");
    expect(figures).toHaveTextContent("-8,500.00 USD-8.5% of portfolio value, on 2020-03-18");
    expect(figures).toHaveTextContent("9,000.00 USD2020-02-20 to 2020-03-18");
    expect(figures).toHaveTextContent("Not within the period");
    expect(within(screen.getByRole("table", { name: "Holdings in the replay" })).getByText("-8,500.00 USD")).toBeInTheDocument();
    expect(api.mock.calls[0][0]).toMatchObject({ from: "2020-02-19", to: "2020-03-23", stretchSessions: null });
    expect(new URLSearchParams(address.search).get("replayFrom")).toBe("2020-02-19");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("lists the costliest stretches, says when trades move them, and replays another with one press", async () => {
    api.mockResolvedValueOnce(replay({
      proposed: measure({ endChange: -500 }),
      search: { stretchSessions: 21, from: "2016-01-04", to: "2026-12-18", compared: 980,
        worst: [stretch("2020-02-19", "2020-03-23", -8000, -500), stretch("2022-05-02", "2022-06-01", -3000, -2500)], worstAfterTrades: stretch("2024-01-02", "2024-02-01", 100, -4000) }
    }));
    open();
    fireEvent.change(screen.getByLabelText(/Trades to try/), { target: { value: "AAA -50" } });
    run();

    const table = await screen.findByRole("table", { name: "Costliest stretches for these holdings" });
    expect(within(table).getAllByRole("row")).toHaveLength(4);
    expect(table).toHaveTextContent("2024-01-02 to 2024-02-01Costliest after the trades");
    expect(screen.getByText(/The trades move the costliest stretch to a different period/)).toBeInTheDocument();
    expect(within(table).getByText("Shown below")).toBeInTheDocument();
    fireEvent.click(within(table).getByRole("button", { name: "Replay 2022-05-02 to 2022-06-01" }));
    await waitFor(() => expect(api).toHaveBeenCalledTimes(2));
    expect(api.mock.calls[1][0]).toMatchObject({ from: "2022-05-02", to: "2022-06-01", stretchSessions: null, trades: [{ symbol: "AAA", quantity: -50 }] });
  });

  it("names holdings without history, says how to include them, and offers no scenario that would read them as unchanged", async () => {
    api.mockResolvedValue(replay({ status: "partial", coveredGrossShare: 0.8,
      holdings: [holding("AAA"), holding("NEW", { periodReturn: null, returnAtWorst: null, change: null, changeAtWorst: null, excluded: "Its stored closes start on 2024-01-02, after the period does.", leftOut: "history" })] }));
    open("/portfolio?replayMode=dates&replayFrom=2020-02-19&replayTo=2020-03-23");
    expect(await screen.findByText(/The figures cover 80% of gross holdings/)).toHaveTextContent("They say nothing about NEW");
    expect(screen.getByText(/To include NEW, backfill the period or enter a stand-in/)).toBeInTheDocument();
    expect(within(screen.getByRole("table", { name: "Holdings in the replay" })).getAllByText("Not measured")).toHaveLength(2);
    expect(screen.queryByRole("link", { name: "the moves by the end" })).not.toBeInTheDocument();
  });

  it("marks stand-ins, expiries and other providers beside the holding", async () => {
    api.mockResolvedValue(replay({ holdings: [
      holding("AAA", { standIn: "QQQ", storedSources: ["alpha", "beta"], sourceMoves: [{ source: "alpha", priceBasis: "FullyAdjusted", return: -0.1 }, { source: "beta", priceBasis: "Raw", return: -0.2 }] }),
      holding("SPX270618P05000000", { kind: "option", underlying: "SPX", expiresOn: "2027-06-18" })] }));
    open("/portfolio?replayMode=worst");
    const table = await screen.findByRole("table", { name: "Holdings in the replay" });
    expect(table).toHaveTextContent("Moved like QQQalpha, split- and dividend-adjusted. Other providers: beta -20%.");
    expect(table).toHaveTextContent("Option on SPX. alpha, split- and dividend-adjusted. Expires during the period and keeps its exercise value.");
    expect(screen.getByLabelText("Provider, where several are stored")).toBeInTheDocument();
    // The scenario would value the expired option at the period's last price instead.
    expect(screen.queryByRole("link", { name: "the moves by the end" })).not.toBeInTheDocument();
  });

  it("shows no figures, only the reason, when nothing lost money or nothing could be replayed", async () => {
    api.mockResolvedValue(replay({ status: "unavailable", summary: "None of the holdings could be repriced. Each one's reason is listed.", current: null, from: null, to: null, path: [], holdings: [] }));
    open("/portfolio?replayMode=worst");
    expect(await screen.findByText("No figure")).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Replay figures" })).not.toBeInTheDocument();
  });

  it("reports a failed request and does not send unreadable input", async () => {
    api.mockRejectedValue(new Error("offline"));
    open();
    fireEvent.change(screen.getByLabelText("Period"), { target: { value: "dates" } });
    run();
    expect(screen.getByRole("alert", { name: "Fix before replaying" })).toHaveTextContent("Enter the period's first date.");
    expect(api).not.toHaveBeenCalled();
    fireEvent.change(screen.getByLabelText("Period"), { target: { value: "worst" } });
    run();
    expect(await screen.findByText("The replay could not run.")).toBeInTheDocument();
  });
});

describe("PortfolioRiskStudies", () => {
  const tab = (name: string) => screen.getByRole("tab", { name });

  it("shows one study at a time and keeps what was typed when switching", () => {
    openAll();
    expect(tab("Worst single days")).toHaveAttribute("aria-selected", "true");
    expect(screen.queryByRole("button", { name: "Replay holdings" })).not.toBeInTheDocument();
    fireEvent.click(tab("A past period"));
    fireEvent.change(screen.getByLabelText(/Stand-ins/), { target: { value: "ABNB QQQ" } });
    fireEvent.click(tab("Moves I choose"));
    expect(screen.getByRole("button", { name: "Reprice holdings" })).toBeInTheDocument();
    fireEvent.click(tab("A past period"));
    expect(screen.getByLabelText(/Stand-ins/)).toHaveValue("ABNB QQQ");
  });

  it("opens the study a link names, or the one whose inputs the address holds", () => {
    const linked = openAll("/portfolio?lossSessions=60&scenarioPrice=-30#portfolio-scenario");
    expect(tab("Moves I choose")).toHaveAttribute("aria-selected", "true");
    expect(scenarioApi).toHaveBeenCalledTimes(1);
    expect(lossApi).not.toHaveBeenCalled();
    fireEvent.click(tab("Worst single days"));
    expect(lossApi).toHaveBeenCalledTimes(1);
    linked.unmount();
    openAll("/portfolio?replayMode=worst");
    expect(tab("A past period")).toHaveAttribute("aria-selected", "true");
  });

  it("stays on the study that was run after its address is rewritten", async () => {
    openAll("/portfolio#portfolio-period-replay");
    run();
    await screen.findByRole("table", { name: "Replay figures" });
    expect(address.hash).toBe("");
    expect(new URLSearchParams(address.search).get("riskStudy")).toBe("portfolio-period-replay");
    expect(tab("A past period")).toHaveAttribute("aria-selected", "true");
  });

  it("carries the replay's moves into the scenario, each symbol by its own amount", async () => {
    openAll("/portfolio?fundAccountId=abc&replayMode=dates&replayFrom=2020-02-19&replayTo=2020-03-23&replayVolatility=15&replayTrades=AAA -50");
    fireEvent.click(await screen.findByRole("link", { name: "the moves at the lowest point" }));
    expect(tab("Moves I choose")).toHaveAttribute("aria-selected", "true");
    await waitFor(() => expect(scenarioApi).toHaveBeenCalledTimes(1));
    expect(scenarioApi.mock.calls[0][0]).toMatchObject({ priceChangePercent: 0, volatilityChangePoints: 15, daysLater: 28, symbolMoves: [{ symbol: "AAA", priceChangePercent: -42.5 }], trades: [{ symbol: "AAA", quantity: -50 }] });
    expect(scenarioApi.mock.calls[0][1]).toBe("abc");
    fireEvent.click(screen.getByRole("button", { name: "Back" }));
    expect(tab("A past period")).toHaveAttribute("aria-selected", "true");
    expect(screen.getByLabelText("First date")).toHaveValue("2020-02-19");
  });
});
