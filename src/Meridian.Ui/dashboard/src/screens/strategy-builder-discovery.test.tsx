import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  compareStrategyBuilderDiscoveryCandidates,
  createStrategyBuilderPopulation,
  getStrategyBuilderDiscoverySavedScreens,
  getStrategyBuilderPopulations,
  runStrategyBuilderDiscoveryScreen,
  runStrategyBuilderDiscoverySavedScreen,
  scanStrategyBuilderPopulation
} from "@/lib/api";
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderDiscoveryResponse,
  StrategyBuilderDiscoveryRow,
  StrategyBuilderResearchPopulation
} from "@/types";
import { StrategyBuilderDiscoveryPanel } from "./strategy-builder-discovery";
import { useStrategyBuilderDiscovery, type DiscoverySeam } from "./strategy-builder-discovery.state";
import { buildGrowthChart, createDiscoveryForm, planDiscovery } from "./strategy-builder-discovery.view-model";

vi.mock("@/lib/api", () => ({
  compareStrategyBuilderDiscoveryCandidates: vi.fn(),
  createStrategyBuilderPopulation: vi.fn(),
  deleteStrategyBuilderDiscoverySavedScreen: vi.fn(),
  getStrategyBuilderDiscoverySavedScreens: vi.fn(),
  getStrategyBuilderPopulations: vi.fn(),
  runStrategyBuilderDiscoveryScreen: vi.fn(),
  runStrategyBuilderDiscoverySavedScreen: vi.fn(),
  saveStrategyBuilderDiscoveryScreen: vi.fn(),
  scanStrategyBuilderPopulation: vi.fn()
}));

const quality = { bars: 70, lastBar: "2016-04-08", sources: ["synthetic-feed"], priceBases: ["Raw" as const], revisedSessions: 0, findings: [] };

function row(symbol: string, patch: Partial<StrategyBuilderDiscoveryRow>): StrategyBuilderDiscoveryRow {
  return {
    symbol,
    identityKey: `id-${symbol}`,
    identity: "Resolved",
    status: "Qualifies",
    shortlisted: true,
    metrics: [{ metric: "TotalReturn", window: 20, value: 0.08, unit: "fraction" }],
    criteria: [{ criterion: 0, description: "TotalReturn over 20 bars at least 0", outcome: "Met", value: 0.08 }],
    restrictions: [],
    rank: { position: 1, score: 1, contributions: [{ description: "TotalReturn over 20 bars, higher is better", value: 0.08, percentile: 1, weight: 1, points: 1 }] },
    quality,
    currency: "USD",
    ...patch
  };
}

const result: StrategyBuilderDiscoveryResponse = {
  asOf: "2016-04-08",
  priceBasis: "AsTraded",
  missingData: "Exclude",
  criteriaHash: "abc123",
  complete: true,
  shortlist: ["id-RISE", "id-FLAT"],
  warnings: ["The ranking orders the shortlist by the metrics and weights you chose. It is an analytical ordering of past market data, not an investment recommendation."],
  limitations: ["Stored bars carry no record of when they became known."],
  rows: [
    row("RISE", {}),
    row("FLAT", { rank: { position: 2, score: 0, contributions: [] } }),
    row("SHORT", {
      status: "Incomplete",
      shortlisted: false,
      metrics: [{ metric: "TotalReturn", window: 20, value: null, unit: "fraction", unavailable: "Needs 21 stored bars; 10 are stored up to the screen date." }],
      criteria: [{ criterion: 0, description: "TotalReturn over 20 bars at least 0", outcome: "Unknown", reason: "Needs 21 stored bars; 10 are stored up to the screen date." }],
      rank: { position: null, score: null, contributions: [], unranked: "Not shortlisted." }
    }),
    row("EURO", { shortlisted: false, restrictions: ["Trades in EUR; permitted currencies are USD."], rank: { position: null, score: null, contributions: [], unranked: "Not shortlisted." } })
  ]
};

const population: StrategyBuilderResearchPopulation = {
  populationId: "0123456789abcdef",
  name: "Uptrends",
  createdAt: "2026-12-07T00:00:00Z",
  createdBy: "research-analyst",
  screen: { asOf: "2016-04-08", symbols: ["FLAT", "RISE"] },
  criteriaHash: "abc123",
  members: [
    { identityKey: "id-RISE", symbol: "RISE", status: "Qualifies", rankPosition: 1, metrics: [] },
    { identityKey: "id-FLAT", symbol: "FLAT", status: "Qualifies", rankPosition: 2, metrics: [] }
  ],
  contentHash: "feedface00112233",
  limitations: []
};

const backtest = { from: "2016-01-04", to: "2016-04-08" } as StrategyBuilderBacktestRequest;

function Harness({ seam }: { seam: DiscoverySeam }) {
  const discovery = useStrategyBuilderDiscovery(seam);
  return <StrategyBuilderDiscoveryPanel discovery={discovery} />;
}

function renderPanel() {
  const seam = { checkedBacktestRequest: vi.fn(() => backtest), listInUniverseScan: vi.fn() };
  const view = render(<Harness seam={seam} />);
  return { seam, ...view };
}

describe("StrategyBuilderDiscoveryPanel", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(getStrategyBuilderDiscoverySavedScreens).mockResolvedValue([]);
    vi.mocked(getStrategyBuilderPopulations).mockResolvedValue([]);
    vi.mocked(runStrategyBuilderDiscoveryScreen).mockResolvedValue(result);
  });

  it("sends the typed criteria, shows each candidate's standing with its reason, and explains the ranking", async () => {
    const user = userEvent.setup();
    renderPanel();

    await user.type(screen.getByLabelText("Symbols"), "rise flat short euro");
    const asOf = screen.getByLabelText("Screen as of");
    await user.clear(asOf);
    await user.type(asOf, "2016-04-08");
    const window = within(screen.getByTestId("discovery-criteria")).getByLabelText("Window (bars)");
    await user.clear(window);
    await user.type(window, "20");
    await user.type(screen.getByLabelText("Permitted currencies"), "usd");
    await user.click(screen.getByRole("button", { name: "Run screen" }));

    await waitFor(() => expect(runStrategyBuilderDiscoveryScreen).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderDiscoveryScreen).mock.calls[0][0]).toMatchObject({
      symbols: ["RISE", "FLAT", "SHORT", "EURO"],
      asOf: "2016-04-08",
      priceBasis: "AsTraded",
      missingData: "Exclude",
      criteria: [{ metric: "TotalReturn", comparison: "AtLeast", value: 0, window: 20, currency: null }],
      restrictions: { permittedCurrencies: ["USD"] }
    });

    expect(await screen.findByTestId("discovery-result")).toHaveTextContent("2 of 4 candidates shortlisted as of 2016-04-08, on as-traded prices.");
    expect(within(screen.getByTestId("discovery-result")).getByText(/analytical ordering of past market data, not an investment recommendation/)).toBeInTheDocument();
    const shortRow = screen.getByRole("row", { name: "SHORT" });
    expect(within(shortRow).getByText(/Unknown: TotalReturn over 20 bars at least 0 — Needs 21 stored bars/)).toBeInTheDocument();
    expect(within(screen.getByRole("row", { name: "EURO" })).getByText("Restricted: Trades in EUR; permitted currencies are USD.")).toBeInTheDocument();
    expect(within(screen.getByRole("row", { name: "RISE" })).getByText(/percentile 1.00 × weight 1.00/)).toBeInTheDocument();
  });

  it("compares ticked candidates on one chart and freezes and backtests the shortlist", async () => {
    const user = userEvent.setup();
    vi.mocked(compareStrategyBuilderDiscoveryCandidates).mockResolvedValue({
      dates: ["2016-03-10", "2016-03-11", "2016-03-14"],
      series: [
        { symbol: "RISE", identityKey: "id-RISE", currency: "USD", growth: [100, 100.4, 100.8], metrics: [], quality },
        { symbol: "FLAT", identityKey: "id-FLAT", currency: "USD", growth: [100, 100, 100], metrics: [], quality }
      ],
      warnings: ["Growth uses as-traded closes: dividends are left out and a split shows as a fall."]
    });
    vi.mocked(createStrategyBuilderPopulation).mockResolvedValue(population);
    vi.mocked(getStrategyBuilderPopulations).mockResolvedValueOnce([]).mockResolvedValue([population]);
    vi.mocked(scanStrategyBuilderPopulation).mockResolvedValue({
      populationId: population.populationId,
      contentHash: population.contentHash,
      excluded: [{ identityKey: "id-XYZ", symbol: "XYZ", reason: "XYZ names a different security on 2016-04-08 than the one selected." }],
      scan: { validation: { isRunnable: true, diagnostics: [] }, objective: "ClosedTradePnl", rows: [{ label: "RISE", symbols: { X: "RISE" }, run: { parameters: {}, objective: 12.5 } }] }
    } as never);
    const { seam, container } = renderPanel();

    await user.type(screen.getByLabelText("Symbols"), "RISE FLAT");
    await user.click(screen.getByRole("button", { name: "Run screen" }));
    await screen.findByTestId("discovery-result");
    await user.click(screen.getByLabelText("Compare RISE"));
    await user.click(screen.getByLabelText("Compare FLAT"));
    await user.click(screen.getByRole("button", { name: "Compare ticked candidates" }));

    expect(await screen.findByRole("img", { name: /RISE ends at 100.8, FLAT ends at 100.0/ })).toBeInTheDocument();
    expect(compareStrategyBuilderDiscoveryCandidates).toHaveBeenCalledWith(expect.objectContaining({ symbols: ["RISE", "FLAT"], asOf: expect.any(String) }));

    await user.type(screen.getByLabelText("Name"), "Uptrends");
    await user.click(screen.getByRole("button", { name: "Freeze shortlist as a research population" }));
    expect(await screen.findByText(/Froze "Uptrends": 2 members as of 2016-04-08/)).toBeInTheDocument();
    expect(createStrategyBuilderPopulation).toHaveBeenCalledWith("Uptrends", expect.objectContaining({ symbols: ["RISE", "FLAT"] }));

    await user.click(await screen.findByRole("button", { name: "Backtest members with this definition" }));
    const scanned = await screen.findByTestId("discovery-population-scan");
    expect(scanStrategyBuilderPopulation).toHaveBeenCalledWith(population.populationId, { backtest });
    expect(within(scanned).getByText(/Left out XYZ: XYZ names a different security/)).toBeInTheDocument();
    expect(scanned).toHaveTextContent("RISE: 12.50");

    await user.click(screen.getByRole("button", { name: "Use in universe scan" }));
    expect(seam.listInUniverseScan).toHaveBeenCalledWith(["RISE", "FLAT"]);

    expect((await axe(container)).violations).toEqual([]);
  });

  it("explains why candidates joined or left a saved screen's shortlist", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyBuilderDiscoverySavedScreens).mockResolvedValue([
      { screenId: "aa11", name: "Momentum", savedAt: "2026-12-01T00:00:00Z", savedBy: "me", screen: { criteria: [] }, lastRun: { ranAt: "2026-12-01T00:00:00Z", asOf: "2016-04-07", criteriaHash: "x" } }
    ]);
    vi.mocked(runStrategyBuilderDiscoverySavedScreen).mockResolvedValue({
      saved: { screenId: "aa11", name: "Momentum", savedAt: "2026-12-01T00:00:00Z", savedBy: "me", screen: {} },
      result: { ...result, shortlist: ["id-FLAT"] },
      entered: [],
      left: [{ identityKey: "id-RISE", symbol: "RISE", explanation: ["TotalReturn over 20 bars at least 0.05: met at 0.080321 → not met at 0.004016."] }],
      unresolved: [],
      hadPreviousRun: true,
      previousAsOf: "2016-04-07"
    });
    renderPanel();

    await user.click(await screen.findByRole("button", { name: "Rerun" }));

    const run = await screen.findByTestId("discovery-saved-run");
    expect(within(run).getByText(/compared with the run as of 2016-04-07/)).toBeInTheDocument();
    expect(within(run).getByText(/met at 0.080321 → not met at 0.004016/)).toBeInTheDocument();
  });
});

describe("planDiscovery", () => {
  it("sends percent thresholds as fractions and refuses price levels on adjusted prices", () => {
    const form = { ...createDiscoveryForm("2016-04-08"), symbolsText: "a, b" };
    form.criteria = [{ metric: "AnnualizedVolatility", comparison: "Between", value: "5", upperValue: "30", window: "63", currency: "" }];
    const plan = planDiscovery(form);
    expect(plan.ok && plan.request.criteria).toEqual([
      { metric: "AnnualizedVolatility", comparison: "Between", value: 0.05, upperValue: 0.3, window: 63, currency: null }
    ]);

    const adjusted = planDiscovery({ ...form, priceBasis: "Adjusted", criteria: [{ ...form.criteria[0], metric: "LastClose", comparison: "AtLeast", currency: "USD" }] });
    expect(adjusted).toEqual({ ok: false, error: "Criterion 1: Last close reads a price level; screen it on as-traded prices." });
  });

  it("needs a currency for currency-denominated thresholds, and a universe", () => {
    const form = { ...createDiscoveryForm("2016-04-08"), symbolsText: "a" };
    form.criteria = [{ metric: "MedianDollarVolume", comparison: "AtLeast", value: "1000000", upperValue: "", window: "20", currency: " " }];
    expect(planDiscovery(form)).toEqual({ ok: false, error: "Criterion 1 needs the currency its threshold is in." });
    expect(planDiscovery({ ...form, symbolsText: "" })).toEqual({ ok: false, error: "List the symbols to screen, or screen every symbol with stored bars." });
  });

  it("puts every compared line on one shared axis", () => {
    const chart = buildGrowthChart([{ symbol: "A", growth: [100, 120] }, { symbol: "B", growth: [100, 80] }, { symbol: "C", growth: null }], 100, 40);
    expect(chart?.lines.map((line) => line.points)).toEqual(["0,20 100,0", "0,20 100,40"]);
  });
});
