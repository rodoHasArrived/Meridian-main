import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { Link, MemoryRouter } from "react-router-dom";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  checkStrategyBuilderDiscoverySourceStability,
  compareStrategyBuilderDiscoveryCandidates,
  createStrategyBuilderPopulation,
  getStrategyBuilderDiscoveryPortfolioContext,
  getStrategyBuilderDiscoverySavedScreens,
  getStrategyBuilderPopulations,
  reviewStrategyBuilderDiscoveryScreenRuns,
  runStrategyBuilderDiscoveryScreen,
  runStrategyBuilderDiscoverySavedScreen,
  scanStrategyBuilderPopulation,
  setStrategyBuilderDiscoveryMonitor
} from "@/lib/api";
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderDiscoveryResponse,
  StrategyBuilderDiscoveryRow,
  StrategyBuilderDiscoverySavedScreen,
  StrategyBuilderResearchPopulation
} from "@/types";
import { StrategyBuilderDiscoveryPanel } from "./strategy-builder-discovery";
import { useStrategyBuilderDiscovery, type DiscoverySeam } from "./strategy-builder-discovery.state";
import { ApiError } from "@/lib/api-errors";
import { buildGrowthChart, createDiscoveryForm, planDiscovery, planIssuerLimit, runsAwaitingReview } from "./strategy-builder-discovery.view-model";

vi.mock("@/lib/api", () => ({
  checkStrategyBuilderDiscoverySourceStability: vi.fn(),
  checkStrategyBuilderPopulationReadiness: vi.fn(),
  compareStrategyBuilderDiscoveryCandidates: vi.fn(),
  getStrategyBuilderDiscoveryPortfolioContext: vi.fn(),
  createStrategyBuilderPopulation: vi.fn(),
  deleteStrategyBuilderDiscoverySavedScreen: vi.fn(),
  getStrategyBuilderDiscoverySavedScreens: vi.fn(),
  getStrategyBuilderPopulations: vi.fn(),
  reviewStrategyBuilderDiscoveryScreenRuns: vi.fn(),
  runStrategyBuilderDiscoveryScreen: vi.fn(),
  runStrategyBuilderDiscoverySavedScreen: vi.fn(),
  saveStrategyBuilderDiscoveryScreen: vi.fn(),
  scanStrategyBuilderPopulation: vi.fn(),
  setStrategyBuilderDiscoveryMonitor: vi.fn()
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
  const view = render(<MemoryRouter><Harness seam={seam} /></MemoryRouter>);
  return { seam, ...view };
}

describe("StrategyBuilderDiscoveryPanel", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(getStrategyBuilderDiscoverySavedScreens).mockResolvedValue([]);
    vi.mocked(getStrategyBuilderPopulations).mockResolvedValue([]);
    vi.mocked(runStrategyBuilderDiscoveryScreen).mockResolvedValue(result);
  });

  it("refreshes a background run when a notification opens the mounted builder", async () => {
    const user = userEvent.setup();
    const seam = { checkedBacktestRequest: vi.fn(() => backtest), listInUniverseScan: vi.fn() };
    render(
      <MemoryRouter initialEntries={["/strategy/builder"]}>
        <Link to="#discovery-saved-screens">Review discovery screen</Link>
        <Harness seam={seam} />
      </MemoryRouter>
    );
    await screen.findByText("No saved screens yet.");
    await user.type(screen.getByLabelText("Symbols"), "RISE");
    vi.mocked(getStrategyBuilderDiscoverySavedScreens).mockResolvedValue([{
      screenId: "daily", name: "Daily", savedAt: "", savedBy: "", screen: {},
      history: [{ trigger: "Manual", ranAt: "2026-12-12T00:00:00Z", asOf: "2016-03-04", shortlisted: 0,
        complete: false, firstRun: false, entered: [], left: [], unresolved: [], error: "Nothing to screen." }]
    }]);

    await user.click(screen.getByRole("link", { name: "Review discovery screen" }));
    expect(await screen.findByText("1 run to review")).toBeInTheDocument();
    expect(screen.getByLabelText("Symbols")).toHaveValue("RISE");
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
    expect(createStrategyBuilderPopulation).toHaveBeenCalledWith("Uptrends", expect.objectContaining({ symbols: ["RISE", "FLAT"] }), { crossCheckSources: false });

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

describe("StrategyBuilderDiscoveryPanel monitoring and cross-checked populations", () => {
  const leftFlat = {
    ranAt: "2026-12-12T06:00:00Z",
    asOf: "2016-03-02",
    trigger: "Scheduled" as const,
    criteriaHash: "h2",
    shortlisted: 1,
    complete: true,
    firstRun: false,
    entered: [],
    left: [{ identityKey: "id-FLAT", symbol: "FLAT", explanation: ["Total return over 20 bars at least 0: met at 0 → not met at -0.04."] }],
    unresolved: []
  };
  const firstRun = { ...leftFlat, ranAt: "2026-12-11T06:00:00Z", asOf: "2016-03-01", shortlisted: 2, firstRun: true, left: [], entered: [{ identityKey: "id-RISE", symbol: "RISE", explanation: ["First run."] }] };
  const monitored: StrategyBuilderDiscoverySavedScreen = {
    screenId: "aa11",
    name: "Steady uptrends",
    savedAt: "2026-12-01T00:00:00Z",
    savedBy: "me",
    screen: { criteria: [] },
    lastRun: { ranAt: leftFlat.ranAt, asOf: leftFlat.asOf, criteriaHash: "h2" },
    monitor: { tenantId: "t", companyId: "c", enabledBy: "me", enabledAt: "2026-12-10T00:00:00Z" },
    history: [leftFlat, firstRun]
  };
  const unmonitored: StrategyBuilderDiscoverySavedScreen = { screenId: "bb22", name: "Liquid names", savedAt: "2026-12-01T00:00:00Z", savedBy: "me", screen: { criteria: [] } };

  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(getStrategyBuilderDiscoverySavedScreens).mockResolvedValue([monitored, unmonitored]);
    vi.mocked(getStrategyBuilderPopulations).mockResolvedValue([]);
    vi.mocked(runStrategyBuilderDiscoveryScreen).mockResolvedValue(result);
  });

  it("shows why a monitored screen's shortlist changed, marks exactly the runs seen as reviewed, and turns monitoring on", async () => {
    const user = userEvent.setup();
    vi.mocked(reviewStrategyBuilderDiscoveryScreenRuns).mockResolvedValue({ ...monitored, reviewedThrough: leftFlat.ranAt });
    vi.mocked(setStrategyBuilderDiscoveryMonitor).mockResolvedValue({ ...unmonitored, monitor: monitored.monitor });
    const { container } = renderPanel();

    const item = await screen.findByTestId("discovery-saved-screen-aa11");
    expect(within(item).getByText("Monitored daily")).toBeInTheDocument();
    expect(within(item).getByText("1 run to review")).toBeInTheDocument();
    const awaiting = within(item).getByTestId("discovery-awaiting-review");
    expect(awaiting).toHaveTextContent("Daily monitor as of 2016-03-02: 1 shortlisted, 0 joined, 1 left");
    expect(within(awaiting).getByText(/met at 0 → not met at -0.04/)).toBeInTheDocument();

    await user.click(within(item).getByRole("button", { name: "Mark reviewed" }));
    await waitFor(() => expect(reviewStrategyBuilderDiscoveryScreenRuns).toHaveBeenCalledWith("aa11", leftFlat.ranAt));

    const other = screen.getByTestId("discovery-saved-screen-bb22");
    await user.click(within(other).getByRole("button", { name: "Monitor daily" }));
    await waitFor(() => expect(setStrategyBuilderDiscoveryMonitor).toHaveBeenCalledWith("bb22", true));
    expect(await screen.findByText(/is rerun once a day as of the previous day.*nothing is ordered/)).toBeInTheDocument();

    expect((await axe(container)).violations).toEqual([]);
  });

  it("freezes with a source cross-check when asked and shows which members depend on the source", async () => {
    const user = userEvent.setup();
    const checked: StrategyBuilderResearchPopulation = {
      ...population,
      sourceCheck: {
        asOf: "2016-04-08",
        criteriaHash: "abc123",
        sources: ["feed-a", "feed-b"],
        members: [
          { identityKey: "id-RISE", symbol: "RISE", stability: "ShortlistedUnderNoSource", differences: [] },
          { identityKey: "id-FLAT", symbol: "FLAT", stability: "DependsOnSource", differences: ["Total return: feed-a 0 (met), feed-b -0.04 (not met)."] }
        ],
        warnings: []
      }
    };
    vi.mocked(createStrategyBuilderPopulation).mockResolvedValue(checked);
    vi.mocked(getStrategyBuilderPopulations).mockResolvedValueOnce([]).mockResolvedValue([checked]);
    renderPanel();

    await user.type(screen.getByLabelText("Symbols"), "RISE FLAT");
    await user.click(screen.getByRole("button", { name: "Run screen" }));
    await screen.findByTestId("discovery-result");
    await user.click(screen.getByLabelText("Cross-check each source when freezing"));
    await user.click(screen.getByRole("button", { name: "Freeze shortlist as a research population" }));

    await waitFor(() => expect(createStrategyBuilderPopulation).toHaveBeenCalledWith("", expect.objectContaining({ symbols: ["RISE", "FLAT"] }), { crossCheckSources: true }));
    expect(await screen.findByText(/Cross-checked against feed-a, feed-b: 1 member depends on the source/)).toBeInTheDocument();
    const summary = await screen.findByTestId("discovery-population-source-check");
    expect(summary).toHaveTextContent("0 of 2 members shortlisted under every source, 1 depends on the source, 1 shortlisted under no source");
    expect(within(summary).getByText("RISE").closest("li")).toHaveTextContent("Shortlisted under no source");
    expect(within(summary).getByText(/feed-b -0.04 \(not met\)/)).toBeInTheDocument();
  });
});

describe("runsAwaitingReview", () => {
  const base = { trigger: "Manual" as const, shortlisted: 1, complete: true, firstRun: false, entered: [], left: [], unresolved: [] };

  it("needs review for membership changes, unreadable candidates and failures after the last review, never for a first run", () => {
    const history = [
      { ...base, ranAt: "2026-12-12T00:00:00Z", asOf: "2016-03-04", error: "Nothing to screen." },
      { ...base, ranAt: "2026-12-11T00:00:00Z", asOf: "2016-03-03" },
      { ...base, ranAt: "2026-12-10T00:00:00Z", asOf: "2016-03-02", left: [{ identityKey: "a", symbol: "A", explanation: [] }] },
      { ...base, ranAt: "2026-12-09T00:00:00Z", asOf: "2016-03-01", firstRun: true, entered: [{ identityKey: "a", symbol: "A", explanation: [] }] }
    ];
    const saved: StrategyBuilderDiscoverySavedScreen = { screenId: "x", name: "x", savedAt: "", savedBy: "", screen: {}, history };

    expect(runsAwaitingReview(saved).map((entry) => entry.asOf)).toEqual(["2016-03-04", "2016-03-02"]);
    expect(runsAwaitingReview({ ...saved, reviewedThrough: "2026-12-10T00:00:00Z" }).map((entry) => entry.asOf)).toEqual(["2016-03-04"]);
  });
});

describe("StrategyBuilderDiscoveryPanel shortlist checks", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(getStrategyBuilderDiscoverySavedScreens).mockResolvedValue([]);
    vi.mocked(getStrategyBuilderPopulations).mockResolvedValue([]);
    vi.mocked(runStrategyBuilderDiscoveryScreen).mockResolvedValue(result);
  });

  async function screened() {
    const user = userEvent.setup();
    const view = renderPanel();
    await user.type(screen.getByLabelText("Symbols"), "rise flat short euro");
    await user.click(screen.getByRole("button", { name: "Run screen" }));
    await screen.findByTestId("discovery-result");
    return { user, ...view };
  }

  it("lets the operator choose two to four sources when the unsourced survey finds five", async () => {
    const sources = ["Alpha", "Bravo", "Charlie", "Delta", "Echo"];
    vi.mocked(checkStrategyBuilderDiscoverySourceStability)
      .mockResolvedValueOnce({ asOf: result.asOf, criteriaHash: "hash", sources, complete: false, error: "Choose between 2 and 4 sources." })
      .mockResolvedValueOnce({ asOf: result.asOf, criteriaHash: "hash", sources: ["Bravo", "Delta"], complete: true, rows: [] });
    const { user } = await screened();
    await user.click(screen.getByRole("button", { name: "Screen again with each stored source" }));
    const panel = await screen.findByRole("group", { name: "Select two to four sources" });
    const compare = screen.getByRole("button", { name: "Compare selected sources" });
    expect(compare).toBeDisabled();
    for (const source of ["Alpha", "Bravo", "Charlie", "Delta"]) {
      await user.click(within(panel).getByRole("checkbox", { name: source }));
    }
    expect(within(panel).getByRole("checkbox", { name: "Echo" })).toBeDisabled();
    for (const source of ["Alpha", "Charlie"]) await user.click(within(panel).getByRole("checkbox", { name: source }));
    await user.click(compare);
    expect(checkStrategyBuilderDiscoverySourceStability).toHaveBeenLastCalledWith({
      screen: expect.objectContaining({ symbols: ["RISE", "FLAT", "SHORT", "EURO"] }), sources: ["Bravo", "Delta"]
    });
    expect(await screen.findByText(/Compared Bravo, Delta/)).toBeInTheDocument();
  });

  it("screens again with each source and shows which candidates depend on it, without choosing one", async () => {
    vi.mocked(checkStrategyBuilderDiscoverySourceStability).mockResolvedValue({
      asOf: "2016-04-08",
      criteriaHash: "def456",
      sources: ["alpha-feed", "beta-feed"],
      complete: true,
      stableShortlist: ["id-FLAT"],
      warnings: ["1 candidates are shortlisted under some sources and not others. Meridian does not choose between them: check the differing values before relying on either source."],
      rows: [
        {
          symbol: "RISE", identityKey: "id-RISE", stability: "DependsOnSource",
          standings: [
            { source: "alpha-feed", covered: true, status: "Qualifies", shortlisted: true, rankPosition: 1 },
            { source: "beta-feed", covered: true, status: "Fails", shortlisted: false, rankPosition: null }
          ],
          differences: ["TotalReturn over 20 bars at least 0: alpha-feed met (0.080321); beta-feed not met (-0.079681)."]
        },
        {
          symbol: "FLAT", identityKey: "id-FLAT", stability: "ShortlistedUnderEverySource",
          standings: [
            { source: "alpha-feed", covered: true, status: "Qualifies", shortlisted: true, rankPosition: 2 },
            { source: "beta-feed", covered: true, status: "Qualifies", shortlisted: true, rankPosition: 1 }
          ],
          differences: []
        }
      ]
    });
    const { user, container } = await screened();

    await user.click(screen.getByRole("button", { name: "Screen again with each stored source" }));

    const panel = await screen.findByTestId("discovery-source-stability");
    expect(checkStrategyBuilderDiscoverySourceStability).toHaveBeenCalledWith({ screen: expect.objectContaining({ symbols: ["RISE", "FLAT", "SHORT", "EURO"] }) });
    await waitFor(() => expect(within(panel).getByRole("status")).toHaveTextContent("Compared alpha-feed, beta-feed as of 2016-04-08: 1 candidates are shortlisted under every source that stores them."));
    const rise = within(panel).getByRole("row", { name: "RISE" });
    expect(within(rise).getByText("Depends on the source")).toBeInTheDocument();
    expect(within(rise).getByText(/alpha-feed met \(0.080321\); beta-feed not met \(-0.079681\)/)).toBeInTheDocument();
    expect(within(panel).getByText(/does not choose between them/)).toBeInTheDocument();
    expect(within(screen.getByTestId("discovery-result")).getAllByText("Depends on the source")).toHaveLength(1);

    expect((await axe(container)).violations).toEqual([]);
  });

  it("relates candidates to current holdings with the issuer limit sent as a fraction, flagging without acting", async () => {
    vi.mocked(getStrategyBuilderDiscoveryPortfolioContext).mockResolvedValue({
      holdingsReadAt: "2026-12-08T09:00:00Z",
      grossExposure: 6000,
      exposureCurrency: "USD",
      holdingsRead: 3,
      limitations: ["Informational only: nothing is ordered, staged, reserved or changed in any portfolio."],
      rows: [
        {
          symbol: "RISE", identityKey: "id-RISE", issuer: "Shared Issuer", match: "SameSecurity",
          heldNetQuantity: 100, heldGrossExposure: 3000, heldShareOfGross: 0.5,
          issuerGrossExposure: 5000, issuerShareOfGross: 5000 / 6000, issuerHoldings: ["RISE", "SIB"],
          flags: ["Issuer Shared Issuer is already 83.33% of gross exposure, at or above the 50% limit."], notes: []
        },
        {
          symbol: "FLAT", identityKey: "id-FLAT", issuer: "Flat Co", match: "NotHeld",
          heldNetQuantity: 0, heldGrossExposure: 0, heldShareOfGross: null,
          issuerGrossExposure: 0, issuerShareOfGross: 0, issuerHoldings: [], flags: [], notes: []
        }
      ]
    });
    const { user } = await screened();

    const panel = screen.getByTestId("discovery-portfolio-context");
    await user.type(within(panel).getByLabelText("Flag issuers already at or above (% of gross)"), "50");
    await user.click(within(panel).getByRole("button", { name: "Relate to holdings" }));

    await waitFor(() => expect(getStrategyBuilderDiscoveryPortfolioContext).toHaveBeenCalledTimes(1));
    expect(getStrategyBuilderDiscoveryPortfolioContext).toHaveBeenCalledWith({
      symbols: ["RISE", "FLAT", "SHORT", "EURO"], asOf: "2016-04-08", maxIssuerShare: 0.5, flagHeldPositions: false
    });
    expect(await within(panel).findByText(/3 holdings read, 6,000\.00 USD gross at cost; 1 candidates already held, 1 flagged/)).toBeInTheDocument();
    const rise = within(panel).getByRole("row", { name: "RISE" });
    expect(within(rise).getByText("Held (same security)")).toBeInTheDocument();
    expect(within(rise).getByText(/83.3%/)).toBeInTheDocument();
    expect(within(panel).getByText(/nothing is ordered, staged, reserved or changed/)).toBeInTheDocument();
    expect(within(within(screen.getByTestId("discovery-result")).getByRole("row", { name: "RISE" })).getByText(/Flag: Issuer Shared Issuer is already 83.33%/)).toBeInTheDocument();
  });

  it("says holdings need trade permission when the service refuses", async () => {
    vi.mocked(getStrategyBuilderDiscoveryPortfolioContext).mockRejectedValue(new ApiError({ path: "/api/workstation/strategy/builder/discovery/portfolio-context", status: 403 }));
    const { user } = await screened();

    await user.click(screen.getByRole("button", { name: "Relate to holdings" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Holdings are trade data: your role needs permission to view trades");
  });
});

describe("planIssuerLimit", () => {
  it("reads a percentage as a share of gross, blank as no limit, and refuses the rest", () => {
    expect(planIssuerLimit("")).toEqual({ ok: true, share: null });
    expect(planIssuerLimit("12.5")).toEqual({ ok: true, share: 0.125 });
    expect(planIssuerLimit("0").ok).toBe(false);
    expect(planIssuerLimit("150").ok).toBe(false);
  });
});

describe("planDiscovery", () => {
  it("sends percent thresholds as fractions and refuses price levels on adjusted prices", () => {
    const form = { ...createDiscoveryForm("2016-04-08"), symbolsText: "a, b" };
    form.criteria = [{ metric: "AnnualizedVolatility", comparison: "Between", value: "5", upperValue: "30", window: "63", currency: "" , concept: "", unit: "", period: "Annual", denominatorConcept: "", denominatorIsBalance: false }];
    const plan = planDiscovery(form);
    expect(plan.ok && plan.request.criteria).toEqual([
      { metric: "AnnualizedVolatility", comparison: "Between", value: 0.05, upperValue: 0.3, window: 63, currency: null }
    ]);

    const adjusted = planDiscovery({ ...form, priceBasis: "Adjusted", criteria: [{ ...form.criteria[0], metric: "LastClose", comparison: "AtLeast", currency: "USD" }] });
    expect(adjusted).toEqual({ ok: false, error: "Criterion 1: Last close reads a price level; screen it on as-traded prices." });
  });

  it("needs a currency for currency-denominated thresholds, and a universe", () => {
    const form = { ...createDiscoveryForm("2016-04-08"), symbolsText: "a" };
    form.criteria = [{ metric: "MedianDollarVolume", comparison: "AtLeast", value: "1000000", upperValue: "", window: "20", currency: " " , concept: "", unit: "", period: "Annual", denominatorConcept: "", denominatorIsBalance: false }];
    expect(planDiscovery(form)).toEqual({ ok: false, error: "Criterion 1 needs the currency its threshold is in." });
    expect(planDiscovery({ ...form, symbolsText: "" })).toEqual({ ok: false, error: "List the symbols to screen, or screen every symbol with stored bars." });
  });

  it("puts every compared line on one shared axis", () => {
    const chart = buildGrowthChart([{ symbol: "A", growth: [100, 120] }, { symbol: "B", growth: [100, 80] }, { symbol: "C", growth: null }], 100, 40);
    expect(chart?.lines.map((line) => line.points)).toEqual(["0,20 100,0", "0,20 100,40"]);
  });
});

describe("StrategyBuilderDiscoveryPanel reported facts", () => {
  const evidence = "Reported by CIK 0000000101 in 10-K 0000000101-16-000001 filed 2016-02-25 for the period 2015-01-01 to 2015-12-31 (EDGAR dataset 0123456789ab)";
  const fact = { concept: "NetIncomeLoss", unit: "USD", period: "Annual" as const, taxonomy: "us-gaap", maxPeriodAgeDays: 456 };
  const reportedResult: StrategyBuilderDiscoveryResponse = {
    ...result,
    shortlist: ["id-ALFA"],
    warnings: [],
    limitations: ["Reported facts are admitted by filing date: a filing counts only from the day after it was filed."],
    rows: [
      row("ALFA", {
        metrics: [{
          metric: "ReportedFact", value: 120, unit: "USD", basis: evidence, fact,
          reported: { cik: "0000000101", datasetId: "0123456789abcdef", form: "10-K", accessionNumber: "0000000101-16-000001", filedDate: "2016-02-25", periodStart: "2015-01-01", periodEnd: "2015-12-31", fiscalYear: 2015, fiscalPeriod: "FY" }
        }],
        criteria: [{ criterion: 0, description: "Reported annual us-gaap:NetIncomeLoss (USD) at least 0", outcome: "Met", value: 120, evidence }],
        rank: { position: 1, score: null, contributions: [] }
      }),
      row("GAMA", {
        status: "Incomplete",
        shortlisted: false,
        metrics: [{ metric: "ReportedFact", value: null, unit: "USD", fact, unavailable: "No issuer is linked to the security as of 2016-04-08." }],
        criteria: [{ criterion: 0, description: "Reported annual us-gaap:NetIncomeLoss (USD) at least 0", outcome: "Unknown", reason: "No issuer is linked to the security as of 2016-04-08." }],
        rank: { position: null, score: null, contributions: [], unranked: "Not shortlisted." }
      })
    ]
  };

  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(getStrategyBuilderDiscoverySavedScreens).mockResolvedValue([]);
    vi.mocked(getStrategyBuilderPopulations).mockResolvedValue([]);
    vi.mocked(runStrategyBuilderDiscoveryScreen).mockResolvedValue(reportedResult);
  });

  it("sends a reported-fact criterion with its concept, unit and period, and shows the filing behind each value", async () => {
    const user = userEvent.setup();
    const { container } = renderPanel();

    await user.type(screen.getByLabelText("Symbols"), "alfa gama");
    const criteria = within(screen.getByTestId("discovery-criteria"));
    await user.selectOptions(criteria.getByLabelText("Metric"), "ReportedFact");
    expect(criteria.getByLabelText("Window (bars)")).toBeDisabled();
    expect(criteria.getByLabelText("Reported concept (us-gaap)")).toHaveValue("NetIncomeLoss");
    expect(criteria.getByLabelText("Reported unit")).toHaveValue("USD");
    await user.click(screen.getByRole("button", { name: "Run screen" }));

    await waitFor(() => expect(runStrategyBuilderDiscoveryScreen).toHaveBeenCalledTimes(1));
    expect(vi.mocked(runStrategyBuilderDiscoveryScreen).mock.calls[0][0].criteria).toEqual([
      { metric: "ReportedFact", comparison: "AtLeast", value: 0, upperValue: null, window: 1, currency: null,
        fact: { concept: "NetIncomeLoss", unit: "USD", period: "Annual", taxonomy: "us-gaap" } }
    ]);

    const alfa = within(await screen.findByRole("row", { name: "ALFA" }));
    expect(alfa.getByText(`Source: ${evidence}`)).toBeInTheDocument();
    const value = alfa.getByText((_, element) => element?.tagName === "LI" && (element.textContent ?? "").startsWith("Reported NetIncomeLoss FY 2015: "));
    expect(value.textContent).toMatch(/120/);
    expect(value).toHaveTextContent(evidence);
    const gama = within(screen.getByRole("row", { name: "GAMA" }));
    expect(gama.getByText(/Unknown: Reported annual us-gaap:NetIncomeLoss \(USD\) at least 0 — No issuer is linked/)).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("refuses a reported fact without a concept or with a malformed unit before anything is sent", () => {
    const form = createDiscoveryForm("2016-04-08");
    form.symbolsText = "ALFA";
    form.criteria = [{ ...form.criteria[0], metric: "ReportedFact", concept: "" }];
    expect(planDiscovery(form)).toEqual({ ok: false, error: "Criterion 1 needs an XBRL concept such as NetIncomeLoss." });
    form.criteria = [{ ...form.criteria[0], concept: "Revenues", unit: "USD per share" }];
    expect(planDiscovery(form)).toEqual({ ok: false, error: "Criterion 1 needs the reported unit, such as USD or USD/shares." });
    form.criteria = [{ ...form.criteria[0], unit: "USD/shares", period: "Quarterly" }];
    const plan = planDiscovery(form);
    expect(plan.ok && plan.request.criteria?.[0].fact).toEqual({ concept: "Revenues", unit: "USD/shares", period: "Quarterly", taxonomy: "us-gaap" });
    expect(plan.ok && plan.request.ranking?.[0].fact).toBeUndefined();
  });

  it("plans a ratio with its denominator and an earnings yield on annual EPS, and refuses either half-filled", () => {
    const form = createDiscoveryForm("2016-04-08");
    form.symbolsText = "ALFA";
    const base = form.criteria[0];
    form.criteria = [{ ...base, metric: "ReportedRatio", value: "12", denominatorConcept: "StockholdersEquity", denominatorIsBalance: true }];
    form.ranking = [{ ...form.ranking[0], metric: "EarningsYield", concept: "EarningsPerShareDiluted", unit: "USD/shares", period: "Quarterly" }];
    const plan = planDiscovery(form);
    expect(plan.ok && plan.request.criteria?.[0]).toMatchObject({
      metric: "ReportedRatio", value: 0.12,
      fact: { concept: "NetIncomeLoss", unit: "USD", period: "Annual", denominator: { concept: "StockholdersEquity", unit: "USD", period: "Instant" } }
    });
    expect(plan.ok && plan.request.ranking?.[0].fact).toMatchObject({ concept: "EarningsPerShareDiluted", period: "Annual" });

    form.criteria = [{ ...form.criteria[0], denominatorConcept: " " }];
    expect(planDiscovery(form)).toEqual({ ok: false, error: "Criterion 1 needs the XBRL concept to divide by, such as Revenues." });
    form.criteria = [{ ...base, metric: "EarningsYield", concept: "NetIncomeLoss", unit: "USD/shares" }];
    expect(planDiscovery(form)).toEqual({ ok: false, error: "Criterion 1: an earnings yield reads an earnings-per-share concept." });
    form.priceBasis = "Adjusted";
    expect(planDiscovery(form).ok).toBe(false);
  });

  it("screens on a margin and an earnings yield, then compares ticked candidates on the same fundamentals", async () => {
    const user = userEvent.setup();
    const margin = { concept: "NetIncomeLoss", unit: "USD", period: "Annual" as const, taxonomy: "us-gaap", denominator: { concept: "Revenues", unit: "USD", period: "Annual" as const, taxonomy: "us-gaap" } };
    const eps = { concept: "EarningsPerShareDiluted", unit: "USD/shares", period: "Annual" as const, taxonomy: "us-gaap" };
    const reported = { cik: "0000000101", datasetId: "0123456789abcdef", form: "10-K", accessionNumber: "0000000101-16-000001", filedDate: "2016-02-25", periodStart: "2015-01-01", periodEnd: "2015-12-31", fiscalYear: 2015, fiscalPeriod: "FY" };
    const marginValue = { metric: "ReportedRatio" as const, value: 0.12, unit: "fraction", basis: "Calculated: 120 over 1,000 USD.", fact: margin, reported };
    const yieldMissing = { metric: "EarningsYield" as const, value: null, unit: "fraction", fact: eps, reported, unavailable: "The issuer also lists ALFB, another common share." };
    vi.mocked(runStrategyBuilderDiscoveryScreen).mockResolvedValue({ ...reportedResult, rows: [row("ALFA", { metrics: [marginValue] }), row("BETA", { metrics: [marginValue] })] });
    vi.mocked(compareStrategyBuilderDiscoveryCandidates).mockResolvedValue({
      dates: [],
      series: [
        { symbol: "ALFA", identityKey: "id-ALFA", currency: "USD", growth: null, metrics: [], quality, fundamentals: [marginValue, { ...yieldMissing, value: 0.1, unavailable: null, basis: "Calculated: 2.69 USD/shares over the close." }] },
        { symbol: "BETA", identityKey: "id-BETA", currency: "USD", growth: null, metrics: [], quality, fundamentals: [{ ...marginValue, value: -0.075 }, yieldMissing] }
      ],
      warnings: []
    });
    const { container } = renderPanel();

    await user.type(screen.getByLabelText("Symbols"), "alfa beta");
    const criteria = within(screen.getByTestId("discovery-criteria"));
    await user.selectOptions(criteria.getByLabelText("Metric"), "ReportedRatio");
    expect(criteria.getByLabelText("Divided by (us-gaap)")).toHaveValue("Revenues");
    expect(criteria.getByLabelText("Threshold %")).toBeInTheDocument();
    const ranking = within(screen.getByTestId("discovery-ranking"));
    await user.selectOptions(ranking.getByLabelText("Metric"), "EarningsYield");
    expect(ranking.getByLabelText("Earnings per share")).toHaveValue("EarningsPerShareDiluted");
    expect(ranking.getByLabelText("Reported unit")).toHaveValue("USD/shares");
    await user.click(screen.getByRole("button", { name: "Run screen" }));

    const alfa = within(await screen.findByRole("row", { name: "ALFA" }));
    expect(alfa.getByText((_, element) => element?.tagName === "LI" && (element.textContent ?? "").startsWith("NetIncomeLoss / Revenues FY 2015: 12.00%"))).toBeInTheDocument();
    await user.click(screen.getByLabelText("Compare ALFA"));
    await user.click(screen.getByLabelText("Compare BETA"));
    await user.click(screen.getByRole("button", { name: "Compare ticked candidates" }));

    const table = within(await screen.findByRole("table", { name: "Compared fundamentals" }));
    expect(vi.mocked(compareStrategyBuilderDiscoveryCandidates).mock.calls[0][0].fundamentals).toEqual([
      { metric: "ReportedRatio", fact: margin }, { metric: "EarningsYield", fact: eps }
    ]);
    expect(table.getByText("-7.50%")).toBeInTheDocument();
    expect(table.getByText("10.00%")).toBeInTheDocument();
    expect(table.getByText("The issuer also lists ALFB, another common share.")).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });
});
