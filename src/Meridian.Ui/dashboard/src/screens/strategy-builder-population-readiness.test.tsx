import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  checkStrategyBuilderPopulationReadiness,
  getStrategyBuilderDiscoverySavedScreens,
  getStrategyBuilderPopulations,
  scanStrategyBuilderPopulation
} from "@/lib/api";
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderPopulationReadinessResponse,
  StrategyBuilderResearchPopulation
} from "@/types";
import { StrategyBuilderDiscoveryPanel } from "./strategy-builder-discovery";
import { useStrategyBuilderDiscovery, type DiscoverySeam } from "./strategy-builder-discovery.state";
import { planWarmupBars, summariseReadiness } from "./strategy-builder-population-readiness";

vi.mock("@/lib/api", () => ({
  checkStrategyBuilderDiscoverySourceStability: vi.fn(),
  checkStrategyBuilderPopulationReadiness: vi.fn(),
  compareStrategyBuilderDiscoveryCandidates: vi.fn(),
  getStrategyBuilderDiscoveryPortfolioContext: vi.fn(),
  createStrategyBuilderPopulation: vi.fn(),
  deleteStrategyBuilderDiscoverySavedScreen: vi.fn(),
  getStrategyBuilderDiscoverySavedScreens: vi.fn(),
  getStrategyBuilderPopulations: vi.fn(),
  runStrategyBuilderDiscoveryScreen: vi.fn(),
  runStrategyBuilderDiscoverySavedScreen: vi.fn(),
  saveStrategyBuilderDiscoveryScreen: vi.fn(),
  scanStrategyBuilderPopulation: vi.fn()
}));

const population: StrategyBuilderResearchPopulation = {
  populationId: "0123456789abcdef",
  name: "Uptrends",
  createdAt: "2026-12-07T00:00:00Z",
  createdBy: "research-analyst",
  screen: { asOf: "2016-03-01", symbols: ["FULL", "GAPPY", "STOPS"] },
  criteriaHash: "abc123",
  members: [
    { identityKey: "id-FULL", symbol: "FULL", status: "Qualifies", rankPosition: 1, metrics: [] },
    { identityKey: "id-GAPPY", symbol: "GAPPY", status: "Qualifies", rankPosition: 2, metrics: [] },
    { identityKey: "id-STOPS", symbol: "STOPS", status: "Qualifies", rankPosition: 3, metrics: [] }
  ],
  contentHash: "feedface00112233",
  limitations: []
};

const backtest = { from: "2016-03-02", to: "2016-06-17", barSources: ["synthetic-feed"] } as StrategyBuilderBacktestRequest;

const readiness: StrategyBuilderPopulationReadinessResponse = {
  populationId: population.populationId,
  contentHash: population.contentHash,
  request: { from: "2016-03-02", to: "2016-06-17", warmupBars: 30, priceBasis: "AsTraded", barSource: "synthetic-feed" },
  referenceSessions: 79,
  members: [
    { identityKey: "id-FULL", symbol: "FULL", verdict: "Ready", findings: [], firstBar: "2016-03-02", lastBar: "2016-06-17", barsInWindow: 79, warmupBarsAvailable: 41, sessionCoverage: 1, longestGapDays: 3, sources: ["synthetic-feed"], priceBases: ["Raw"] },
    {
      identityKey: "id-GAPPY", symbol: "GAPPY", verdict: "Limited",
      findings: [{ code: "LongGap", effect: "Limits", detail: "No bar is stored between 2016-03-25 and 2016-04-11 (17 days, more than the 10 allowed)." }],
      firstBar: "2016-03-02", lastBar: "2016-06-17", barsInWindow: 69, warmupBarsAvailable: 41, sessionCoverage: 69 / 79, longestGapDays: 17, sources: ["synthetic-feed"], priceBases: ["Raw"]
    },
    {
      identityKey: "id-STOPS", symbol: "STOPS", verdict: "NotReady",
      findings: [{ code: "EndsEarly", effect: "Blocks", detail: "The last bar in the window is 2016-05-06, 42 days before it ends (at most 7 allowed)." }],
      firstBar: "2016-03-02", lastBar: "2016-05-06", barsInWindow: 49, warmupBarsAvailable: 41, sessionCoverage: 49 / 79, longestGapDays: 3, sources: ["synthetic-feed"], priceBases: ["Raw"]
    }
  ],
  ready: 1,
  limited: 1,
  notReady: 1,
  complete: true,
  warnings: [],
  limitations: ["Readiness concerns stored history only. It does not say whether a strategy suits an instrument, and it is not an investment recommendation."]
};

function Harness({ seam }: { seam: DiscoverySeam }) {
  return <MemoryRouter><ReadinessPanel seam={seam} /></MemoryRouter>;
}

function ReadinessPanel({ seam }: { seam: DiscoverySeam }) {
  const discovery = useStrategyBuilderDiscovery(seam);
  return <StrategyBuilderDiscoveryPanel discovery={discovery} />;
}

describe("population research readiness", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(getStrategyBuilderDiscoverySavedScreens).mockResolvedValue([]);
    vi.mocked(getStrategyBuilderPopulations).mockResolvedValue([population]);
  });

  it("checks members against the backtest window, explains each verdict, and backtests only members not blocked", async () => {
    const user = userEvent.setup();
    vi.mocked(checkStrategyBuilderPopulationReadiness).mockResolvedValue(readiness);
    vi.mocked(scanStrategyBuilderPopulation).mockResolvedValue({
      populationId: population.populationId,
      contentHash: population.contentHash,
      scan: { objective: "RuleContribution", rows: [], warnings: ["Run although their history is limited: GAPPY (LongGap)."] },
      excluded: [{ identityKey: "id-STOPS", symbol: "STOPS", reason: "Not ready for 2016-03-02 to 2016-06-17: The last bar in the window is 2016-05-06." }]
    } as never);
    const seam = { checkedBacktestRequest: vi.fn(() => backtest), listInUniverseScan: vi.fn() };
    const { container } = render(<Harness seam={seam} />);

    await user.type(await screen.findByLabelText("Warm-up bars needed before the backtest window (readiness)"), "30");
    await user.click(screen.getByRole("button", { name: "Check readiness for the backtest window" }));

    expect(checkStrategyBuilderPopulationReadiness).toHaveBeenCalledWith(population.populationId, {
      from: "2016-03-02", to: "2016-06-17", warmupBars: 30, priceBasis: "AsTraded", barSource: "synthetic-feed"
    });
    const panel = await screen.findByTestId("discovery-population-readiness");
    expect(within(panel).getByRole("status")).toHaveTextContent("1 ready, 1 limited, 1 not ready of 3 members for 2016-03-02 to 2016-06-17.");
    const stops = within(panel).getByRole("row", { name: /STOPS/ });
    expect(stops).toHaveTextContent("Not ready");
    expect(stops).toHaveTextContent("EndsEarly: The last bar in the window is 2016-05-06, 42 days before it ends");
    expect(within(panel).getByRole("row", { name: /GAPPY/ })).toHaveTextContent("87.3%");
    expect(within(panel).getByText(/not an investment recommendation/)).toBeInTheDocument();

    await user.click(within(panel).getByRole("button", { name: "Backtest the 2 members that are not blocked" }));
    expect(scanStrategyBuilderPopulation).toHaveBeenCalledWith(population.populationId, { backtest, excludeNotReady: true, warmupBars: 30 });
    const scan = await screen.findByTestId("discovery-population-scan");
    expect(scan).toHaveTextContent("Left out STOPS: Not ready for 2016-03-02 to 2016-06-17");
    expect(scan).toHaveTextContent("Run although their history is limited: GAPPY (LongGap).");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("withdraws a readiness report when the warm-up or backtest window changes", async () => {
    const user = userEvent.setup();
    vi.mocked(checkStrategyBuilderPopulationReadiness).mockResolvedValue(readiness);
    const seam = { checkedBacktestRequest: vi.fn(() => backtest), listInUniverseScan: vi.fn() };
    const { rerender } = render(<Harness seam={seam} />);
    const warmup = await screen.findByLabelText("Warm-up bars needed before the backtest window (readiness)");
    await user.type(warmup, "30");
    await user.click(screen.getByRole("button", { name: "Check readiness for the backtest window" }));
    await screen.findByTestId("discovery-population-readiness");
    await user.clear(warmup);
    expect(screen.queryByTestId("discovery-population-readiness")).toBeNull();
    await user.type(warmup, "30");
    await user.click(screen.getByRole("button", { name: "Check readiness for the backtest window" }));
    await screen.findByTestId("discovery-population-readiness");
    rerender(<Harness seam={{ ...seam, checkedBacktestRequest: () => ({ ...backtest, from: "2016-04-01" }) }} />);
    expect(screen.queryByTestId("discovery-population-readiness")).toBeNull();
    expect(scanStrategyBuilderPopulation).not.toHaveBeenCalled();
  });

  it("keeps the ordinary backtest ungated, and refuses a warm-up that is not a whole number before calling the service", async () => {
    const user = userEvent.setup();
    vi.mocked(scanStrategyBuilderPopulation).mockResolvedValue({
      populationId: population.populationId, contentHash: population.contentHash, scan: { objective: "RuleContribution", rows: [] }, excluded: []
    } as never);
    const seam = { checkedBacktestRequest: vi.fn(() => backtest), listInUniverseScan: vi.fn() };
    render(<Harness seam={seam} />);

    await user.click(await screen.findByRole("button", { name: "Backtest members with this definition" }));
    expect(scanStrategyBuilderPopulation).toHaveBeenCalledWith(population.populationId, { backtest });

    await user.type(screen.getByLabelText("Warm-up bars needed before the backtest window (readiness)"), "2.5");
    expect(screen.getByRole("alert")).toHaveTextContent("Warm-up must be a whole number of bars.");
    await user.click(screen.getByRole("button", { name: "Check readiness for the backtest window" }));
    expect(checkStrategyBuilderPopulationReadiness).not.toHaveBeenCalled();
  });

  it("will not offer a backtest from an incomplete check", async () => {
    const user = userEvent.setup();
    vi.mocked(checkStrategyBuilderPopulationReadiness).mockResolvedValue({ ...readiness, complete: false });
    render(<Harness seam={{ checkedBacktestRequest: vi.fn(() => backtest), listInUniverseScan: vi.fn() }} />);

    await user.click(await screen.findByRole("button", { name: "Check readiness for the backtest window" }));

    const panel = await screen.findByTestId("discovery-population-readiness");
    expect(within(panel).getByRole("status")).toHaveTextContent("incomplete: some members could not be read");
    expect(within(panel).getByRole("button", { name: "Backtest the 2 members that are not blocked" })).toBeDisabled();
  });
});

describe("planWarmupBars and summariseReadiness", () => {
  it("reads blank as none, accepts whole bars up to 1,260 and refuses the rest", () => {
    expect(planWarmupBars("")).toEqual({ ok: true, bars: 0, error: null });
    expect(planWarmupBars(" 200 ")).toEqual({ ok: true, bars: 200, error: null });
    expect(planWarmupBars("-1").ok).toBe(false);
    expect(planWarmupBars("1261").ok).toBe(false);
  });

  it("states the counts and the window", () => {
    expect(summariseReadiness(readiness)).toBe("1 ready, 1 limited, 1 not ready of 3 members for 2016-03-02 to 2016-06-17.");
  });
});
