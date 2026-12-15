import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { Link, Route, Routes } from "react-router-dom";
import { routeForOperatorWorkItem } from "@/app-shell.workflow-routing";
import { StrategyScreen } from "@/screens/strategy-screen";
import { retainedPlot } from "@/test/strategy-plot-fixture";
import { ApiError } from "@/lib/api-errors";
import * as api from "@/lib/api";
import { afterEach, beforeEach } from "vitest";
import { renderWithRouter as renderRouter, TestMemoryRouter } from "@/test/render";
import type { EquityCurveSummary, PromotionEvaluationResult, PromotionRecord, StrategyRunReviewPacket, StrategyWorkspaceResponse, RunComparisonRow, RunDiff } from "@/types";

const twoRuns: StrategyWorkspaceResponse = {
  metrics: [
    { id: "runs", label: "Runs", value: "24", delta: "+8%", tone: "success" },
    { id: "queued", label: "Queued", value: "3", delta: "0%", tone: "default" },
    { id: "review", label: "Needs Review", value: "2", delta: "-1%", tone: "warning" },
    { id: "promotions", label: "Promotions", value: "5", delta: "+2%", tone: "default" }
  ],
  runs: [
    {
      id: "run-1",
      strategyName: "Mean Reversion FX",
      engine: "Meridian Native",
      mode: "paper",
      status: "Running",
      dataset: "FX Majors",
      window: "90d",
      pnl: "+4.2%",
      totalReturnValue: { exactValue: "0.05", basis: "TotalReturn", availability: "Complete" },
      netPnlValue: { exactValue: "10000", currency: "USD", basis: "NetPnl", availability: "Complete" },
      sharpeMethodology: "Daily excess returns",
      sharpe: "1.41",
      lastUpdated: "2m ago",
      notes: "Primary paper candidate."
    },
    {
      id: "run-2",
      strategyName: "Index Momentum",
      engine: "Lean",
      mode: "backtest",
      status: "Completed",
      dataset: "US Equities",
      window: "180d",
      pnl: "+1.9%",
      totalReturn: 0.019,
      sharpe: "0.91",
      lastUpdated: "5m ago",
      notes: "Completed backtest run."
    }
  ]
};

const twoRunsWithPlotTool: StrategyWorkspaceResponse = { ...twoRuns, plotTool: retainedPlot };

function equity(runId: string, values: number[]): EquityCurveSummary {
  return {
    runId, initialEquity: values[0]!, finalEquity: values.at(-1)!, maxDrawdown: 0, maxDrawdownPercent: 0, maxDrawdownRecoveryDays: 0, sharpeRatio: 0, sortinoRatio: 0,
    points: values.map((totalEquity, day) => ({ date: `2026-01-0${day + 1}T00:00:00Z`, totalEquity, cash: 0, dailyReturn: 0, drawdownFromPeak: 0, drawdownFromPeakPercent: 0 }))
  };
}

async function selectRunPair(user: ReturnType<typeof userEvent.setup>) {
  for (const checkbox of screen.getAllByRole("checkbox", { name: /^Select .+ for compare and diff$/ })) {
    await user.click(checkbox);
  }
}

function buildRunReviewPacket(operatorAcceptanceCriteria: string[] = []): StrategyRunReviewPacket {
  const hasEvidenceLoop = operatorAcceptanceCriteria.length > 0;
  return {
    runId: "run-1",
    generatedAt: "2026-08-03T12:00:00Z",
    run: {
      summary: {
        runId: "run-1",
        strategyId: "strategy-1",
        strategyName: "Mean Reversion FX",
        mode: "Paper",
        engine: "Internal",
        status: "Running",
        startedAt: "2026-08-03T11:00:00Z",
        completedAt: null,
        datasetReference: "FX Majors",
        feedReference: "provider-feed:fx",
        portfolioId: "portfolio-1",
        ledgerReference: "ledger-1",
        netPnl: 4200,
        totalReturn: 0.042,
        finalEquity: 104200,
        fillCount: 12,
        lastUpdatedAt: "2026-08-03T12:00:00Z",
        auditReference: "audit-1"
      },
      parameters: {},
      portfolio: null,
      ledger: null,
      evidenceLoop: hasEvidenceLoop
        ? {
            operatorAcceptanceCriteria,
            retainedEvidenceReferences: ["evidence://strategy-runs/run-1"],
            accountingRecordReferences: ["ledger://books/book-1/accounts/run-1"],
            approvalReferences: ["approval://strategy-runs/run-1"],
            paperValidationReferences: ["workflow://fund/fund-1"],
            governedReportReferences: ["reporting-run://run-1/manifest"]
          }
        : null
    },
    continuity: null,
    fills: null,
    attribution: null,
    brokerageSync: null,
    workItems: [],
    warnings: []
  };
}

function buildPromotionRunReviewPacket(): StrategyRunReviewPacket {
  const packet = buildRunReviewPacket(["Review the retained Backtest-to-Paper source."]);
  return {
    ...packet,
    runId: "run-2",
    run: {
      ...packet.run,
      summary: {
        ...packet.run.summary,
        runId: "run-2",
        strategyId: "strat-2",
        strategyName: "Index Momentum",
        mode: "Backtest",
        status: "Completed"
      },
      evidenceLoop: {
        ...packet.run.evidenceLoop!,
        retainedEvidenceReferences: ["evidence://evidence-vault/ev-0123456789abcdef01234567"]
      }
    }
  };
}

function renderWithRouter(
  ui: Parameters<typeof renderRouter>[0],
  options?: Parameters<typeof renderRouter>[1]
) {
  return renderRouter(ui, options ?? { initialEntries: ["/strategy/promotions"] });
}

describe("StrategyScreen", () => {
  beforeEach(() => {
    vi.spyOn(api, "getRunReviewPacket").mockResolvedValue(buildRunReviewPacket());
  });

  afterEach(() => {
    restoreApiSpy(api.compareRuns);
    restoreApiSpy(api.getRunEquityCurve);
    restoreApiSpy(api.diffRuns);
    restoreApiSpy(api.getPromotionHistory);
    restoreApiSpy(api.evaluatePromotion);
    restoreApiSpy(api.approvePromotion);
    restoreApiSpy(api.getRunReviewPacket);
  });

  it("renders the Strategy loading state with pending semantics", () => {
    renderWithRouter(<StrategyScreen data={null} />);

    const loading = screen.getByRole("status", { name: "Loading Strategy" });
    expect(loading).toHaveAttribute("aria-busy", "true");
    expect(loading).toHaveAccessibleDescription("Waiting for run history, PlotTool state, and promotion evidence.");
    expect(loading).toHaveClass("border-[var(--state-pending-bd)]", "bg-[var(--state-pending-bg)]");
    expect(screen.getByText("Loading")).toBeInTheDocument();
    expect(screen.getByLabelText("Route Strategy")).toBeInTheDocument();
  });

  it("refreshes an open run, rejects late evidence and closes when access to the run disappears", async () => {
    const user = userEvent.setup();
    const pending = createDeferred<StrategyRunReviewPacket>();
    vi.mocked(api.getRunReviewPacket).mockReturnValueOnce(pending.promise)
      .mockResolvedValueOnce(buildRunReviewPacket(["Check the refreshed evidence."]));
    const { rerender } = renderWithRouter(<StrategyScreen data={twoRuns} />);
    await user.click(screen.getAllByRole("button", { name: /open/i })[0]);
    const dialog = screen.getByRole("dialog", { name: "Mean Reversion FX" });
    expect(dialog).toHaveTextContent("$10,000.00");

    const refreshed = { ...twoRuns.runs[0]!, netPnlValue: { ...twoRuns.runs[0]!.netPnlValue!, exactValue: "-500" } };
    rerender(<TestMemoryRouter><StrategyScreen data={{ ...twoRuns, runs: [refreshed] }} /></TestMemoryRouter>);
    expect(dialog).toHaveTextContent("-$500.00");
    expect(dialog).not.toHaveTextContent("$10,000.00");
    await waitFor(() => expect(dialog).toHaveTextContent("Check the refreshed evidence."));
    await act(async () => { pending.resolve(buildRunReviewPacket(["Stale packet"])); await pending.promise; });
    expect(dialog).not.toHaveTextContent("Stale packet");

    rerender(<TestMemoryRouter><StrategyScreen data={{ ...twoRuns, runs: [] }} /></TestMemoryRouter>);
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    rerender(<TestMemoryRouter><StrategyScreen data={twoRuns} /></TestMemoryRouter>);
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("opens a detail dialog with run notes when the Open button is clicked", async () => {
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    expect(screen.getByLabelText("Strategy run history coverage")).toHaveTextContent("Common model");
    expect(screen.getByLabelText("Strategy run history coverage")).toHaveTextContent("Backtest 1; Paper 1; Live 0");
    expect(screen.getByLabelText("Strategy run history coverage")).toHaveTextContent("2 normalized engines: Lean, Meridian Native");

    await user.click(screen.getAllByRole("button", { name: /open/i })[0]);

    const dialog = screen.getByRole("dialog", { name: "Mean Reversion FX" });
    expect(dialog).toHaveAccessibleDescription("Mean Reversion FX is Running in PAPER mode.");
    expect(dialog).toHaveTextContent("Primary paper candidate.");
    expect(await within(dialog).findByText("This packet has no recorded source states.")).toBeInTheDocument();
    expect(screen.getByLabelText("Selected strategy run evidence")).toBeInTheDocument();
    expect(screen.getAllByText("run-1").length).toBeGreaterThan(0);
    expect(screen.getByRole("button", { name: "Close Mean Reversion FX run detail" })).toBeInTheDocument();
  });

  it("distinguishes observed, empty and unavailable packet sources for the selected run", async () => {
    vi.mocked(api.getRunReviewPacket).mockResolvedValue({
      ...buildRunReviewPacket(),
      evidenceSources: [
        { source: "run", state: "observed", targetRoute: "/api/workstation/runs/run-1/review-packet" },
        { source: "fills", state: "observed-empty", targetRoute: "/api/workstation/runs/run-1/fills" },
        { source: "attribution", state: "unavailable", targetRoute: "/api/workstation/runs/run-1/attribution" },
        { source: "continuity", state: "unavailable", targetRoute: "/api/workstation/runs/another-run/continuity" },
        { source: "brokerageSync", state: "unavailable", targetRoute: null }
      ]
    });
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);
    await user.click(screen.getAllByRole("button", { name: /open/i })[0]);
    const sources = within(await screen.findByRole("region", { name: "Review packet sources" }));
    expect(sources.getByRole("link", { name: "Inspect Run detail source" }).parentElement?.parentElement).toHaveTextContent("Observed");
    expect(sources.getByRole("link", { name: "Inspect Fills source" })).toHaveAttribute("href", "/api/workstation/runs/run-1/fills");
    expect(sources.getByText("Observed, no records")).toBeInTheDocument();
    expect(sources.getByRole("link", { name: "Inspect Attribution source" }).parentElement?.parentElement).toHaveTextContent("Not available");
    expect(sources.queryByRole("link", { name: /continuity|brokerage/i })).not.toBeInTheDocument();
  });

  it("follows an explicit brokerage evidence gap into the account-scoped run review", async () => {
    const account = "10000000-0000-0000-0000-000000000001";
    const sourceRoute = `/api/fund-accounts/${account}/brokerage-sync/status`;
    const recoveryRoute = routeForOperatorWorkItem({
      workItemId: "run-1:missing-brokerageSync", kind: "RunEvidenceGap", runId: "run-1", fundAccountId: account,
      targetRoute: sourceRoute, label: "Brokerage sync unavailable", detail: "", tone: "Warning", createdAt: "", auditReference: null
    });
    const packet = buildRunReviewPacket();
    vi.mocked(api.getRunReviewPacket).mockResolvedValue({ ...packet, run: { ...packet.run, summary: { ...packet.run.summary, fundAccountId: account } },
      evidenceSources: [{ source: "brokerageSync", state: "unavailable", targetRoute: sourceRoute }] });
    const user = userEvent.setup();
    renderWithRouter(
      <Routes>
        <Route path="/inbox" element={<Link to={recoveryRoute}>Investigate brokerage sync</Link>} />
        <Route path="/strategy/promotions" element={<StrategyScreen data={twoRuns} />} />
      </Routes>, { initialEntries: ["/inbox"] });
    await user.click(screen.getByRole("link", { name: "Investigate brokerage sync" }));
    expect(await screen.findByRole("link", { name: "Inspect Account brokerage sync source" })).toHaveAttribute("href", sourceRoute);
    expect(api.getRunReviewPacket).toHaveBeenCalledExactlyOnceWith("run-1", account);
  });

  it("keeps an ordinary run link run-only even in a scoped account workspace", async () => {
    const account = "10000000-0000-0000-0000-000000000001";
    renderWithRouter(<StrategyScreen data={twoRuns} fundAccountId={account} />, {
      initialEntries: [`/strategy/promotions?runId=run-1&fundAccountId=${account}&recordScope=1`]
    });
    await screen.findByRole("region", { name: "Review packet sources" });
    expect(api.getRunReviewPacket).toHaveBeenCalledExactlyOnceWith("run-1");
  });

  it("keeps fill detail unavailable when only an aggregate count was retained", async () => {
    const packet = buildRunReviewPacket();
    const accountId = "10000000-0000-0000-0000-000000000001";
    const accountStatusPath = `/api/fund-accounts/${accountId}/brokerage-sync/status`;
    vi.mocked(api.getRunReviewPacket).mockResolvedValue({
      ...packet, run: { ...packet.run, summary: { ...packet.run.summary, fundAccountId: accountId } },
      fills: { runId: "run-1", mode: "Paper", totalFills: 12, retainedFillCount: 12, fills: [], totalCommissions: 2, fillRowsRetained: false },
      brokerageSync: null,
      evidenceSources: [
        { source: "fills", state: "unavailable", targetRoute: "/api/workstation/runs/run-1/fills" },
        { source: "brokerageSync", state: "unavailable", targetRoute: accountStatusPath }
      ]
    });
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);
    await user.click(screen.getAllByRole("button", { name: /open/i })[0]);
    const sources = within(await screen.findByRole("region", { name: "Review packet sources" }));
    expect(sources.getByRole("link", { name: "Inspect Fills source" }).parentElement?.parentElement).toHaveTextContent("Not available");
    expect(sources.queryByText("Observed, no records")).not.toBeInTheDocument();
    expect(sources.getByRole("link", { name: "Inspect Account brokerage sync source" })).toHaveAttribute("href", accountStatusPath);
  });

  it("discards source observations returned for a different run", async () => {
    const packet = buildRunReviewPacket();
    vi.mocked(api.getRunReviewPacket).mockResolvedValue({ ...packet, runId: "another-run" });
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);
    await user.click(screen.getAllByRole("button", { name: /open/i })[0]);
    await waitFor(() => expect(api.getRunReviewPacket).toHaveBeenCalledWith("run-1"));
    expect(screen.queryByRole("region", { name: "Review packet sources" })).not.toBeInTheDocument();
  });

  it("shows required operator acceptance criteria without implying recorded approval", async () => {
    vi.mocked(api.getRunReviewPacket).mockResolvedValue(buildRunReviewPacket([
      "Operator reviewed the retained backtest evidence.",
      "Operator confirmed the paper-validation boundary."
    ]));
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    await user.click(screen.getAllByRole("button", { name: /open/i })[0]);

    const checklist = await screen.findByRole("list", { name: "Operator acceptance requirements" });
    expect(within(checklist).getAllByRole("listitem")).toHaveLength(2);
    expect(checklist).toHaveTextContent("Operator reviewed the retained backtest evidence.");
    expect(checklist).toHaveTextContent("Operator confirmed the paper-validation boundary.");
    expect(screen.getByText(/These are requirements, not recorded acceptance decisions/)).toBeInTheDocument();
    expect(api.getRunReviewPacket).toHaveBeenCalledWith("run-1");
  });

  it("shows retained source-quality warnings for paper runs", async () => {
    const packet = buildRunReviewPacket();
    vi.mocked(api.getRunReviewPacket).mockResolvedValue({ ...packet, run: {
      ...packet.run,
      replayProvenance: { sourceMix: [], revisions: [], completedInputHashSha256: null,
        dataQualityWarnings: [{ kind: "Unknown", message: "Fill source assessments were not retained.", affectedFillCount: 3, evidence: [] }] }
    } });
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    await user.click(screen.getAllByRole("button", { name: /open/i })[0]);

    const assessment = await screen.findByRole("region", { name: "Replay data-quality assessment" });
    expect(assessment).toHaveTextContent("Unknown source quality");
    expect(assessment).toHaveTextContent("Affected fills: 3");
  });

  it("shows replayed bar counts, verified revisions and the provider receipt together", async () => {
    const packet = buildRunReviewPacket();
    vi.mocked(api.getRunReviewPacket).mockResolvedValue({ ...packet, run: {
      ...packet.run,
      replayProvenance: {
        sourceMix: [{ symbol: "SPY", source: "ALPACA", bars: 120 }],
        completedInputHashSha256: "completed-input-fingerprint",
        revisions: [{ revisionId: "verified-2024", contentHash: "content-2024", servingProvider: "alpaca", instrument: "SPY", granularity: "daily" }]
      },
      providerProvenance: {
        schemaVersion: 1,
        receiptId: "research-run-receipt",
        capability: "ResearchReplay",
        routingDecision: "Local replay",
        providers: [],
        fallbackChain: [],
        fallbackOccurred: false,
        validationProfile: { version: "research-replay/v1" },
        request: { symbols: ["SPY"], withheldSymbolCount: 0, usesDiscoveredUniverse: false },
        startedUtc: "2026-08-03T11:00:00Z",
        completedUtc: "2026-08-03T12:00:00Z",
        dataSemantics: "Simulated research results"
      }
    } });
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={{ ...twoRuns, runs: twoRuns.runs.map((run) => ({ ...run, mode: "backtest" })) }} />);

    await user.click(screen.getAllByRole("button", { name: /open/i })[0]);

    const provenance = within(screen.getByRole("region", { name: "Replay data sources" }));
    const sources = await provenance.findByRole("table", { name: "Replayed bars by source" });
    expect(sources).toHaveTextContent("SPY");
    expect(sources).toHaveTextContent("ALPACA");
    expect(sources).toHaveTextContent("120");
    await user.click(provenance.getByText("Replay fingerprints and revisions"));
    expect(provenance.getByText("completed-input-fingerprint")).toBeVisible();
    expect(provenance.getByRole("table", { name: "Verified backfill revisions" })).toHaveTextContent("verified-2024");
    await user.click(provenance.getByText("Provider provenance", { exact: false }));
    expect(provenance.getByRole("button", { name: "Export JSON sidecar" })).toBeVisible();
  });

  it("closes the run detail dialog with Escape", async () => {
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    await user.click(screen.getAllByRole("button", { name: /open/i })[0]);

    const closeButton = screen.getByRole("button", { name: "Close Mean Reversion FX run detail" });
    closeButton.focus();
    await user.keyboard("{Escape}");

    expect(screen.queryByRole("dialog", { name: "Mean Reversion FX" })).not.toBeInTheDocument();
  });

  it("shows paper mode badge", () => {
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    expect(screen.getAllByText("PAPER").length).toBeGreaterThan(0);
  });

  it("keeps run history accessible from both PlotTool tabs without analytical observations", async () => {
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />, { initialEntries: ["/strategy/lab?runId=run-1"] });
    expect(screen.getByText("PlotTool workstation")).toBeInTheDocument();
    expect(screen.getByRole("status", { name: "PlotTool observations unavailable" })).toHaveTextContent(
      "Analytical observations are unavailable for this study. Run history and retained performance results remain available."
    );
    expect(screen.getByRole("link", { name: "View run history" })).toHaveAttribute("href", "/strategy/promotions?runId=run-1");
    expect(screen.queryByText("Strategy notebooks")).not.toBeInTheDocument();
    await user.click(screen.getByRole("tab", { name: "Statistics" }));
    expect(screen.getByRole("status", { name: "PlotTool observations unavailable" })).toBeInTheDocument();
    expect(screen.queryByText("Regression")).not.toBeInTheDocument();
    expect(screen.queryByText("Distribution profile")).not.toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "PlotTool observation sheet" })).not.toBeInTheDocument();
  });

  it("does not imply retained results exist when there are no runs", () => {
    renderWithRouter(<StrategyScreen data={{ ...twoRuns, runs: [] }} />, { initialEntries: ["/strategy/lab"] });
    expect(screen.getByRole("status", { name: "PlotTool observations unavailable" })).toHaveTextContent("No retained runs are available.");
  });

  it("shows source values and timestamps without exposing SVG positions as observations", () => {
    renderWithRouter(<StrategyScreen data={twoRunsWithPlotTool} />, { initialEntries: ["/strategy/lab"] });
    const table = screen.getByRole("table", { name: "PlotTool observation sheet" });
    expect(table).toHaveTextContent("2026-04-24T14:30:00Z");
    expect(table).toHaveTextContent("8.125 bps");
    expect(table).toHaveTextContent("17.25%");
    expect(screen.getByRole("tabpanel")).not.toHaveTextContent(/SVG units|561|279|X position|Y position/);
    expect(screen.queryByText("View observation table")).not.toBeInTheDocument();
  });

  it("labels observations shown in explicit fixture-only development mode", () => {
    try {
      vi.stubEnv("VITE_MERIDIAN_DEV_MODE", "fixture-only");
      const demo = { ...retainedPlot, analyticsEvidenceStatus: "Illustrative" as const };
      renderWithRouter(<StrategyScreen data={{ ...twoRuns, plotTool: demo }} />, { initialEntries: ["/strategy/lab"] });
      expect(screen.getByText("Development example · Simulated observations")).toBeInTheDocument();
      expect(screen.getByRole("table", { name: "PlotTool observation sheet" })).toBeInTheDocument();
    } finally {
      vi.unstubAllEnvs();
    }
  });

  it("links PlotTool notebook rows to the selected study detail panel", async () => {
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRunsWithPlotTool} />, { initialEntries: ["/strategy/lab"] });

    const firstStudy = screen.getByRole("row", { name: "Inspect Mean Reversion FX PlotTool study detail" });
    const secondStudy = screen.getByRole("row", { name: "Inspect Index Momentum PlotTool study detail" });
    expect(firstStudy).toHaveAttribute("aria-controls", "plottool-selected-study-detail");
    expect(firstStudy).toHaveAttribute("aria-expanded", "true");
    expect(secondStudy).toHaveAttribute("aria-expanded", "false");
    expect(screen.getByLabelText("Selected: Mean Reversion FX")).toBeInTheDocument();

    await user.click(secondStudy);

    expect(secondStudy).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Selected PlotTool study detail for Index Momentum" })).toBeInTheDocument();
    expect(screen.getByText("Completed study. Completed backtest run.")).toBeInTheDocument();
    expect(screen.getByLabelText("Selected: Index Momentum")).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "PlotTool observation sheet" })).not.toBeInTheDocument();
    expect(screen.getByRole("status", { name: "PlotTool observations unavailable" })).toBeInTheDocument();

    firstStudy.focus();
    await user.keyboard("{Enter}");

    expect(firstStudy).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("table", { name: "PlotTool observation sheet" })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Selected PlotTool study detail for Mean Reversion FX" })).toBeInTheDocument();
    expect(screen.getByLabelText("Selected: Mean Reversion FX")).toBeInTheDocument();
  });

  it("switches to the PlotTool statistics view", async () => {
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRunsWithPlotTool} />, { initialEntries: ["/strategy/lab"] });

    await user.click(screen.getByRole("tab", { name: "Statistics" }));

    expect(screen.getByText("Distribution profile")).toBeInTheDocument();
    expect(screen.getByRole("img", { name: "PlotTool distribution" })).toBeInTheDocument();
    const values = screen.getByRole("table", { name: "PlotTool distribution chart data" });
    expect(values).toHaveTextContent("Bucket 1");
    expect(values).toHaveTextContent("0");
    expect(values).not.toHaveTextContent(/%|Illustrative/);
    expect(screen.getByText("y = 2x + 1")).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "PlotTool moments table" })).toHaveTextContent("8.00 bps");
    expect(screen.getByText("PlotTool moments for the selected study.")).toBeInTheDocument();
    expect(screen.getByText("Observation sheet")).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "PlotTool observation sheet" })).toBeInTheDocument();
    expect(screen.getByText("Recent PlotTool observations with spread, implied volatility, z-score, and signal.")).toBeInTheDocument();
  });

  it("switches PlotTool tabs from keyboard navigation", async () => {
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRunsWithPlotTool} />, { initialEntries: ["/strategy/lab"] });

    screen.getByRole("tab", { name: "Workstation" }).focus();
    await user.keyboard("{ArrowRight}");

    const statisticsTab = screen.getByRole("tab", { name: "Statistics" });
    expect(statisticsTab).toHaveAttribute("aria-selected", "true");
    expect(statisticsTab).toHaveFocus();
    expect(screen.getByText("Distribution profile")).toBeInTheDocument();

    await user.keyboard("{Home}");

    const workstationTab = screen.getByRole("tab", { name: "Workstation" });
    expect(workstationTab).toHaveAttribute("aria-selected", "true");
    expect(workstationTab).toHaveFocus();
  });

  it("renders an empty run-library row when no strategy runs are available", () => {
    renderWithRouter(<StrategyScreen data={{ ...twoRuns, runs: [] }} />);

    expect(screen.getAllByText("No strategy runs available. Start a backtest or paper session, then refresh Strategy.").length)
      .toBeGreaterThanOrEqual(2);
    expect(screen.getByText("Strategy runs available for compare, diff, and detail review.")).toBeInTheDocument();
  });

  it("links strategy run rows to a visible detail panel for click and keyboard inspection", async () => {
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    const firstRow = screen.getByRole("row", { name: /^Inspect Mean Reversion FX run detail\..*P&L \$10,000\.00, Return \+5\.00%, Sharpe 1\.41/ });
    const secondRow = screen.getByRole("row", { name: /^Inspect Index Momentum run detail\..*P&L Not available, Return \+1\.90%, Sharpe Not available/ });
    expect(firstRow).toHaveAttribute("aria-controls", "strategy-run-library-selected-run-detail");
    expect(firstRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Selected strategy run detail for Mean Reversion FX" })).toBeInTheDocument();

    await user.click(secondRow);

    expect(secondRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Selected strategy run detail for Index Momentum" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open Index Momentum evidence packet" })).toHaveAttribute(
      "href",
      "/reporting/evidence?subjectKind=strategy-run&subjectId=run-2"
    );

    firstRow.focus();
    await user.keyboard("{Enter}");

    expect(firstRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Selected strategy run detail for Mean Reversion FX" })).toBeInTheDocument();
  });

  it("keeps compare and diff disabled until two runs are checked", async () => {
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    const disabledCompare = screen.getByRole("button", { name: /compare 2 runs unavailable/i });
    const disabledDiff = screen.getByRole("button", { name: /diff 2 runs unavailable/i });
    expect(disabledCompare).toBeDisabled();
    expect(disabledCompare).toHaveAttribute("title", "Select two to 4 runs before comparing. 0 selected.");
    expect(disabledDiff).toBeDisabled();
    expect(disabledDiff).toHaveAttribute("title", "Select exactly two runs before using this command. 0 selected.");
    expect(screen.getByText("No runs selected")).toBeInTheDocument();

    const checkboxes = screen.getAllByRole("checkbox", { name: /^(Select|Remove) .+ for compare and diff$/ });
    await user.click(checkboxes[0]);
    await user.click(checkboxes[1]);

    expect(screen.getByRole("button", { name: /compare 2 runs: mean reversion fx, index momentum/i })).toBeEnabled();
    expect(screen.getByRole("button", { name: /diff 2 runs: mean reversion fx and index momentum/i })).toBeEnabled();
    expect(screen.getByText("Mean Reversion FX vs Index Momentum")).toBeInTheDocument();
  });

  it("compares up to four runs with overlaid curves and refuses a fifth with a message", async () => {
    const fiveRuns: StrategyWorkspaceResponse = {
      ...twoRuns,
      runs: [1, 2, 3, 4, 5].map((index) => ({ ...twoRuns.runs[0]!, id: `run-${index}`, strategyName: `Strategy ${index}`, sharpe: `${index}` }))
    };
    vi.spyOn(api, "compareRuns").mockResolvedValue([]);
    vi.spyOn(api, "getRunEquityCurve").mockImplementation(async (runId: string) => {
      if (runId === "run-3") throw new Error("Curve not retained");
      return equity(runId, [100, 110, 105]);
    });

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={fiveRuns} />);
    const checkbox = (name: string) => screen.getByRole("checkbox", { name: new RegExp(`^(Select|Remove) ${name} for compare and diff$`) });
    for (const index of [1, 2, 3, 4]) await user.click(checkbox(`Strategy ${index}`));
    await user.click(checkbox("Strategy 5"));

    const tray = screen.getByRole("region", { name: "Runs selected for comparison" });
    expect(tray).toHaveTextContent("4 of 4 selected");
    expect(within(tray).getByRole("status")).toHaveTextContent("Compare holds 4 runs. Remove one from the selection to add Strategy 5.");
    expect(within(tray).queryByText("Strategy 5")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /diff 2 runs unavailable/i })).toBeDisabled();

    await user.click(screen.getByRole("button", { name: /^compare 4 runs: strategy 1, strategy 2, strategy 3, strategy 4$/i }));
    expect(api.compareRuns).toHaveBeenCalledWith(["run-1", "run-2", "run-3", "run-4"]);
    const curves = await screen.findByRole("region", { name: "Compared run curves" });
    expect(curves).toHaveAttribute("data-chart-table", "strategy-run-overlay");
    expect(curves).toHaveTextContent("Not drawn: Strategy 3: equity curve unavailable.");
    expect(within(curves).getByRole("img", { name: "Equity of the compared runs, rebased to 100" })).toBeInTheDocument();
    expect(within(curves).getByRole("img", { name: "Drawdown of the compared runs, percent from peak" })).toBeInTheDocument();

    await user.click(within(tray).getByRole("button", { name: "Remove Strategy 1 from the comparison" }));
    expect(tray).toHaveTextContent("3 of 4 selected");
    expect(screen.queryByRole("region", { name: "Compared run curves" })).not.toBeInTheDocument();
  });

  it("omits wrong and forbidden curves, then retries the same pair with distinct run identities", async () => {
    vi.spyOn(api, "compareRuns").mockResolvedValue([]);
    const reads = vi.spyOn(api, "getRunEquityCurve")
      .mockResolvedValueOnce(equity("unexpected-run", [100, 800]))
      .mockRejectedValueOnce(new ApiError({ path: "/curve", status: 403, detail: "private diagnostic" }))
      .mockImplementation(async (runId) => equity(runId, [100, 90]));
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={{ ...twoRuns, runs: twoRuns.runs.map((run) => ({ ...run, strategyName: "Carry" })) }} />);
    await user.click(screen.getByRole("checkbox", { name: "Select Carry (run-1) for compare and diff" }));
    await user.click(screen.getByRole("checkbox", { name: "Select Carry (run-2) for compare and diff" }));
    const compare = screen.getByRole("button", { name: /compare 2 runs/i });
    await user.click(compare);
    expect(await screen.findByText(/curve identity mismatch/)).toHaveTextContent("Carry (run-1)");
    expect(screen.getByText(/access denied/)).toHaveTextContent("Carry (run-2)");
    expect(screen.queryByText(/private diagnostic/)).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Compared run curves" })).not.toBeInTheDocument();
    await user.click(compare);
    const curves = await screen.findByRole("region", { name: "Compared run curves" });
    expect(curves).toHaveTextContent("Carry (run-1)");
    expect(curves).toHaveTextContent("Carry (run-2)");
    expect(screen.queryByText(/curve identity mismatch/)).not.toBeInTheDocument();
    expect(reads.mock.calls.map(([id]) => id)).toEqual(["run-1", "run-2", "run-1", "run-2"]);
  });

  it("releases commands on clear and ignores a late comparison summary", async () => {
    const pending = createDeferred<RunComparisonRow[]>();
    vi.spyOn(api, "compareRuns").mockReturnValueOnce(pending.promise);
    const reads = vi.spyOn(api, "getRunEquityCurve");
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);
    await selectRunPair(user);
    await user.click(screen.getByRole("button", { name: /compare 2 runs/i }));
    await user.click(screen.getByRole("button", { name: "Clear selection" }));
    await selectRunPair(user);
    expect(screen.getByRole("button", { name: /compare 2 runs/i })).toBeEnabled();
    await act(async () => { pending.resolve([]); await pending.promise; });
    expect(reads).not.toHaveBeenCalled();
    expect(screen.queryByRole("treegrid", { name: "Strategy run comparison evidence" })).not.toBeInTheDocument();
  });

  it("hides old curves during refresh and cancels the replacement if Diff supersedes it", async () => {
    const pending = createDeferred<EquityCurveSummary>();
    vi.spyOn(api, "compareRuns").mockResolvedValue([]);
    vi.spyOn(api, "diffRuns").mockRejectedValue(new Error("Diff service unavailable"));
    const reads = vi.spyOn(api, "getRunEquityCurve")
      .mockResolvedValueOnce(equity("run-1", [100, 110]))
      .mockResolvedValueOnce(equity("run-2", [200, 210]))
      .mockReturnValueOnce(pending.promise)
      .mockResolvedValueOnce(equity("run-2", [100, 80]));
    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);
    await selectRunPair(user);
    const compare = screen.getByRole("button", { name: /compare 2 runs/i });
    await user.click(compare);
    expect(await screen.findByRole("region", { name: "Compared run curves" })).toBeInTheDocument();
    await user.click(compare);
    expect(screen.queryByRole("region", { name: "Compared run curves" })).not.toBeInTheDocument();
    const signal = reads.mock.calls[2]?.[1];
    expect(signal?.aborted).toBe(false);
    await user.click(screen.getByRole("button", { name: /diff 2 runs/i }));
    expect(signal?.aborted).toBe(true);
    await act(async () => { pending.resolve(equity("run-1", [100, 10])); await pending.promise; });
    expect(screen.getByRole("alert")).toHaveTextContent("Diff service unavailable");
    expect(screen.queryByRole("region", { name: "Compared run curves" })).not.toBeInTheDocument();
    expect(compare).toBeEnabled();
  });

  it("cancels pending curves when the refreshed run library loses a selected run", async () => {
    vi.spyOn(api, "compareRuns").mockResolvedValue([]);
    const pending = createDeferred<EquityCurveSummary>();
    const reads = vi.spyOn(api, "getRunEquityCurve").mockReturnValue(pending.promise);
    const user = userEvent.setup();
    const { rerender } = renderWithRouter(<StrategyScreen data={twoRuns} />);
    await selectRunPair(user);
    await user.click(screen.getByRole("button", { name: /compare 2 runs/i }));
    expect(reads.mock.calls[0]?.[1]?.aborted).toBe(false);
    rerender(<TestMemoryRouter><StrategyScreen data={{ ...twoRuns, runs: twoRuns.runs.slice(1) }} /></TestMemoryRouter>);
    expect(reads.mock.calls[0]?.[1]?.aborted).toBe(true);
    expect(screen.getByText(/A selected run left the current library/)).toBeInTheDocument();
    expect(screen.queryByRole("treegrid", { name: "Strategy run comparison evidence" })).not.toBeInTheDocument();
    await act(async () => { pending.resolve(equity("run-1", [100, 50])); await pending.promise; });
    expect(screen.queryByRole("region", { name: "Compared run curves" })).not.toBeInTheDocument();
  });

  it("compares the runs named by a ?compare= link, including runs older than the recent library", async () => {
    const linkedRows: RunComparisonRow[] = [
      { runId: "designer-old-1", strategyName: "Designer equity filter", mode: "Backtest", engine: "MeridianNative",
        status: "Completed", netPnl: 19, totalReturn: 0.0125, finalEquity: 100019, maxDrawdown: 4, sharpeRatio: 0.8,
        fillCount: 1, lastUpdatedAt: "2024-01-15T14:01:00Z", promotionState: "None", hasLedger: true, hasAuditTrail: true },
      { runId: "run-1", strategyName: "Mean Reversion FX", mode: "paper", engine: "MeridianNative",
        status: "Running", netPnl: 3200, totalReturn: 0.042, finalEquity: null, maxDrawdown: 1500, sharpeRatio: 1.41,
        fillCount: 27, lastUpdatedAt: "2026-03-26T10:00:00Z", promotionState: "CandidateForPaper", hasLedger: false, hasAuditTrail: false }
    ];
    vi.spyOn(api, "compareRuns").mockResolvedValue(linkedRows);
    vi.spyOn(api, "getRunEquityCurve").mockImplementation(async (runId: string) => equity(runId, [100, 104]));

    renderWithRouter(<StrategyScreen data={twoRuns} />, {
      initialEntries: ["/strategy/promotions?compare=designer-old-1%2Crun-1"]
    });

    const comparison = await screen.findByRole("group", { name: "Run comparison" });
    expect(api.compareRuns).toHaveBeenCalledExactlyOnceWith(["designer-old-1", "run-1"]);
    expect(comparison).toBeInTheDocument();
    expect((await screen.findAllByText("Designer equity filter")).length).toBeGreaterThan(0);
    expect(screen.getByText("Comparing 2 runs from a link. 1 of them is not among the recent runs listed here.")).toBeInTheDocument();
    const curves = await screen.findByRole("region", { name: "Compared run curves" });
    expect(curves).toHaveTextContent("Designer equity filter (designer-old-1)");
    const tray = screen.getByRole("region", { name: "Runs selected for comparison" });
    const user = userEvent.setup();
    await user.click(within(tray).getByRole("button", { name: "Remove Designer equity filter (designer-old-1) from the comparison" }));
    expect(tray).toHaveTextContent("1 of 4 selected");
    await user.click(within(tray).getByRole("button", { name: "Clear selection" }));
    expect(tray).not.toBeInTheDocument();
  });

  it("calls compareRuns API and renders a comparison table cell", async () => {
    const comparisonRows: RunComparisonRow[] = [
      {
        runId: "run-1",
        strategyName: "Carry Alpha",
        mode: "paper",
        engine: "MeridianNative",
        status: "Running",
        netPnl: 3200,
        netPnlValue: { exactValue: "3200", basis: "NetPnl", availability: "Complete" },
        sharpeMethodology: "Daily excess returns",
        totalReturn: 0.042,
        finalEquity: null,
        maxDrawdown: 1500,
        sharpeRatio: 1.41,
        fillCount: 27,
        lastUpdatedAt: "2026-03-26T10:00:00Z",
        promotionState: "CandidateForPaper",
        hasLedger: false,
        hasAuditTrail: false
      },
      {
        runId: "run-2",
        sourceMixHash: "mix-b",
        financingCoverageStatus: "Partial",
        compatibilityWarnings: ["Different engines"],
        strategyName: "Index Momentum",
        mode: "backtest",
        engine: "Lean",
        status: "Completed",
        netPnl: 4400,
        totalReturn: 0.052,
        finalEquity: 104400,
        maxDrawdown: -0.02,
        sharpeRatio: 1.52,
        fillCount: 31,
        lastUpdatedAt: "2026-03-26T10:00:00Z",
        promotionState: "ResearchOnly",
        hasLedger: true,
        hasAuditTrail: true
      }
    ];
    vi.spyOn(api, "compareRuns").mockResolvedValueOnce([{ ...comparisonRows[0], runId: "unexpected" }])
      .mockResolvedValue(comparisonRows);
    const reads = vi.spyOn(api, "getRunEquityCurve").mockImplementation(async (runId) => equity(runId, [100, 110]));

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    const checkboxes = screen.getAllByRole("checkbox", { name: /^(Select|Remove) .+ for compare and diff$/ });
    // Reverse selection and response order so the source and coverage must follow run ID.
    await user.click(checkboxes[1]);
    await user.click(checkboxes[0]);
    await user.click(screen.getByRole("button", { name: /compare 2 runs/i }));
    expect(await screen.findByRole("alert")).toHaveTextContent("unexpected or duplicate run");
    expect(reads).not.toHaveBeenCalled();
    await user.click(screen.getByRole("button", { name: /compare 2 runs/i }));
    const curves = await screen.findByRole("region", { name: "Compared run curves" });
    const jump = screen.getByRole("button", { name: "Inspect comparison" });
    await user.click(jump);
    expect(screen.getByRole("group", { name: "Run comparison" })).toHaveFocus();
    await user.click(screen.getByRole("button", { name: "Back to selection" }));
    expect(jump).toHaveFocus();
    expect(curves).toHaveTextContent("Index Momentum · Different engines");
    await user.click(within(curves).getByText("Run sources and calculation basis"));
    const source = within(curves).getByText("mix-b").closest("li");
    expect(source).toHaveTextContent("run-2");
    expect(source).toHaveTextContent("Financing coverage Partial");

    // Comparison result appears in a table cell (distinct from the runs table header)
    await waitFor(() => {
      const cells = screen.getAllByText("Carry Alpha");
      expect(cells.some((el) => el.closest("td") !== null)).toBe(true);
    });
    expect(screen.getByRole("treegrid", { name: "Strategy run comparison evidence" })).toBeInTheDocument();
    const firstComparisonRow = screen.getByRole("row", { name: /^Inspect Carry Alpha comparison evidence\..*net P&L 3,200 · Currency unavailable.*return \+4\.20%.*Sharpe 1\.41/ });
    const secondComparisonRow = screen.getByRole("row", { name: /^Inspect Index Momentum comparison evidence\./ });
    expect(firstComparisonRow).toHaveAttribute("aria-controls", "strategy-run-comparison-selected-detail");
    expect(firstComparisonRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Selected comparison evidence for Carry Alpha" })).toBeInTheDocument();
    expect(screen.getAllByText("Ledger missing; Audit missing").length).toBeGreaterThanOrEqual(1);
    await user.click(secondComparisonRow);
    expect(secondComparisonRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Selected comparison evidence for Index Momentum" })).toBeInTheDocument();
    expect(screen.getByText("+4.20%")).toBeInTheDocument();
    expect(within(firstComparisonRow).getByText("1,500")).toBeInTheDocument();
    expect(firstComparisonRow).not.toHaveTextContent("150,000%");
    expect(firstComparisonRow).not.toHaveTextContent("$");
    expect(api.compareRuns).toHaveBeenCalledTimes(2);
  });

  it("clears pending compare evidence when the selected run pair changes before the response", async () => {
    const pending = createDeferred<RunComparisonRow[]>();
    vi.spyOn(api, "compareRuns").mockReturnValueOnce(pending.promise);

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    const checkboxes = screen.getAllByRole("checkbox", { name: /^(Select|Remove) .+ for compare and diff$/ });
    await user.click(checkboxes[0]);
    await user.click(checkboxes[1]);
    await user.click(screen.getByRole("button", { name: /compare 2 runs/i }));

    expect(screen.getByRole("button", { name: /comparing/i })).toBeDisabled();

    await user.click(checkboxes[1]);

    await act(async () => {
      pending.resolve([
        {
          runId: "run-stale",
          strategyName: "Stale Carry Pair",
          mode: "paper",
          engine: "MeridianNative",
          status: "Running",
          netPnl: 4200,
          totalReturn: 0.052,
          finalEquity: 104200,
          maxDrawdown: -0.02,
          sharpeRatio: 1.5,
          fillCount: 31,
          lastUpdatedAt: "2026-03-26T10:00:00Z",
          promotionState: "CandidateForPaper",
          hasLedger: true,
          hasAuditTrail: true
        }
      ]);
      await pending.promise;
    });

    expect(screen.queryByRole("treegrid", { name: "Strategy run comparison evidence" })).not.toBeInTheDocument();
    expect(screen.queryByText("Stale Carry Pair")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /compare 2 runs/i })).toBeDisabled();
  });

  it("renders empty comparison guidance when compare returns no rows", async () => {
    vi.spyOn(api, "compareRuns").mockResolvedValue([]);

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    const checkboxes = screen.getAllByRole("checkbox", { name: /^(Select|Remove) .+ for compare and diff$/ });
    await user.click(checkboxes[0]);
    await user.click(checkboxes[1]);
    await user.click(screen.getByRole("button", { name: /compare 2 runs/i }));

    await waitFor(() => {
      expect(screen.getAllByText("No comparison rows returned for the selected pair.").length).toBeGreaterThanOrEqual(2);
    });
  });

  it("renders unavailable placeholders for missing comparison values", async () => {
    const comparisonRows: RunComparisonRow[] = [
      {
        runId: "run-1",
        strategyName: "Carry Alpha",
        mode: "paper",
        engine: "MeridianNative",
        status: "Running",
        netPnl: 3200,
        totalReturn: 0.042,
        finalEquity: null,
        maxDrawdown: -0.018,
        sharpeRatio: null,
        fillCount: Number.NaN,
        lastUpdatedAt: "2026-03-26T10:00:00Z",
        promotionState: "CandidateForPaper",
        hasLedger: false,
        hasAuditTrail: false
      }
    ];
    vi.spyOn(api, "compareRuns").mockResolvedValue(comparisonRows);

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    const checkboxes = screen.getAllByRole("checkbox", { name: /^(Select|Remove) .+ for compare and diff$/ });
    await user.click(checkboxes[0]);
    await user.click(checkboxes[1]);
    await user.click(screen.getByRole("button", { name: /compare 2 runs/i }));

    await waitFor(() => {
      expect(screen.getAllByText("Not available").length).toBeGreaterThanOrEqual(2);
    });
  });

  it("shows an error banner when compare fails", async () => {
    vi.spyOn(api, "compareRuns").mockRejectedValue(new Error("Compare service unavailable"));

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    const checkboxes = screen.getAllByRole("checkbox", { name: /^(Select|Remove) .+ for compare and diff$/ });
    await user.click(checkboxes[0]);
    await user.click(checkboxes[1]);
    await user.click(screen.getByRole("button", { name: /compare 2 runs/i }));

    await waitFor(() => {
      expect(screen.getByRole("alert")).toHaveTextContent("Compare service unavailable");
    });
  });

  it("loads and displays run diff panel when Diff is clicked", async () => {
    const diff: RunDiff = {
      baseRunId: "run-1",
      targetRunId: "run-2",
      baseStrategyName: "Mean Reversion FX",
      targetStrategyName: "Index Momentum",
      addedPositions: [
        { symbol: "AAPL", baseQuantity: 0, targetQuantity: 100, basePnl: 0, targetPnl: 250, changeType: "Added" }
      ],
      removedPositions: [],
      modifiedPositions: [
        { symbol: "MSFT", baseQuantity: 25, targetQuantity: 25, basePnl: 40, targetPnl: 40, changeType: "Modified",
          baseObservation: { quantity: 25, averageCostBasis: 60, realizedPnl: 10, unrealizedPnl: 30 },
          targetObservation: { quantity: 25, averageCostBasis: 60, realizedPnl: 25, unrealizedPnl: 15 },
          changedFields: ["realizedPnl", "unrealizedPnl"] }
      ],
      parameterChanges: [
        { key: "lookback", baseValue: "20", targetValue: "30" },
        { key: "threshold", baseValue: "1.5", targetValue: "2.0" }
      ],
      metrics: {
        netPnlDelta: 1200,
        netPnlDeltaValue: { exactValue: "1200", basis: "NetPnlDelta", currency: "USD", availability: "Complete" },
        baseNetPnlValue: { exactValue: "3200", basis: "NetPnl", currency: "USD", availability: "Complete" },
        targetNetPnlValue: { exactValue: "4400", basis: "NetPnl", currency: "USD", availability: "Complete" },
        totalReturnDelta: 0.01,
        fillCountDelta: 5,
        baseNetPnl: 3200,
        targetNetPnl: 4400,
        baseTotalReturn: 0.042,
        targetTotalReturn: 0.052,
        finalEquityDelta: 2500,
        maxDrawdownDelta: -750,
        sharpeRatioDelta: 0.25,
        baseFinalEquity: 100000,
        targetFinalEquity: 102500,
        baseMaxDrawdown: 1800,
        targetMaxDrawdown: 1050,
        baseSharpeRatio: 1.41,
        targetSharpeRatio: 1.66
      },
      compatibilityWarnings: ["Fill-level evidence is incomplete for at least one run."],
      baseArtifactCompleteness: {
        hasPortfolio: true,
        hasLedger: true,
        hasCashFlow: true,
        hasFills: true,
        hasAuditTrail: true
      },
      targetArtifactCompleteness: {
        hasPortfolio: true,
        hasLedger: false,
        hasCashFlow: true,
        hasFills: false,
        hasAuditTrail: true
      },
      baseMode: "Backtest",
      targetMode: "Paper",
      baseEngine: "MeridianNative",
      targetEngine: "BrokerPaper",
      assumptionChanges: [{ key: "slippageBasisPoints", label: "Slippage", baseValue: "5 bps", targetValue: "0 bps" }]
    };
    vi.spyOn(api, "diffRuns").mockResolvedValue(diff);

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    const checkboxes = screen.getAllByRole("checkbox", { name: /^(Select|Remove) .+ for compare and diff$/ });
    await user.click(checkboxes[0]);
    await user.click(checkboxes[1]);
    await user.click(screen.getByRole("button", { name: /diff 2 runs/i }));

    await waitFor(() => {
      expect(screen.getByText("Position & parameter diff")).toBeInTheDocument();
    });
    expect(screen.getByRole("region", { name: "Strategy run diff for Mean Reversion FX and Index Momentum" }))
      .toBeInTheDocument();
    expect(screen.getByLabelText("Run diff metric summary")).toBeInTheDocument();
    expect(screen.getByRole("group", { name: /Net P&L delta \$1,200\.00. Base \$3,200\.00. Target \$4,400\.00/ })).toBeInTheDocument();
    expect(screen.getByRole("group", { name: /Final equity delta \+2,500/ })).toBeInTheDocument();
    expect(screen.getByLabelText("Run diff artifact completeness")).toHaveTextContent(
      "Target Paper / BrokerPaper: Ready 3/5"
    );
    expect(screen.getByLabelText("Run diff compatibility warnings")).toHaveTextContent(
      "Fill-level evidence is incomplete for at least one run."
    );
    expect(screen.getByRole("region", { name: "Run diff cost and fill assumptions" }))
      .toHaveTextContent("1 cost and fill setting differs between the runs.");
    expect(screen.getByTestId("run-diff-assumption-slippageBasisPoints")).toHaveTextContent("Slippage5 bps → changed to 0 bps");
    expect(screen.getByRole("treegrid", { name: "Position diff rows" })).toBeInTheDocument();
    expect(screen.getByRole("treegrid", { name: "Parameter diff rows" })).toBeInTheDocument();
    expect(screen.getByLabelText("2 position changes returned")).toBeInTheDocument();
    const aaplRow = screen.getByRole("row", { name: "Inspect AAPL added position diff" });
    const msftRow = screen.getByRole("row", { name: "Inspect MSFT modified position diff" });
    expect(aaplRow).toHaveAttribute("aria-controls", "strategy-run-diff-selected-position-detail");
    expect(aaplRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Selected position diff detail for AAPL" }))
      .toHaveTextContent("QuantityAbsent100");
    expect(aaplRow).toHaveTextContent("Absent → 100");

    aaplRow.focus();
    await user.keyboard("{ArrowDown}{Enter}");
    expect(msftRow).toHaveAttribute("aria-expanded", "true");
    const positionDetail = screen.getByRole("region", { name: "Selected position diff detail for MSFT" });
    await waitFor(() => expect(positionDetail).toHaveFocus());
    expect(positionDetail).toHaveTextContent("Changed fieldsRealized P&L, Unrealized P&L");
    expect(within(positionDetail).getByRole("row", { name: "Realized P&L 10 25" })).toBeVisible();
    expect(within(positionDetail).getByRole("row", { name: "Unrealized P&L 30 15" })).toBeVisible();
    await user.keyboard("{Escape}");
    expect(msftRow).toHaveFocus();

    const lookbackRow = screen.getByRole("row", { name: "Inspect lookback parameter diff" });
    const thresholdRow = screen.getByRole("row", { name: "Inspect threshold parameter diff" });
    expect(lookbackRow).toHaveAttribute("aria-controls", "strategy-run-diff-selected-parameter-detail");
    expect(lookbackRow).toHaveAttribute("aria-expanded", "true");
    await user.click(thresholdRow);
    expect(thresholdRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Selected parameter diff detail for threshold" }))
      .toHaveTextContent("1.5 → 2.0");
    expect(api.diffRuns).toHaveBeenCalledOnce();
  });

  it("renders empty diff and unavailable parameter states", async () => {
    const diff: RunDiff = {
      baseRunId: "run-1",
      targetRunId: "run-2",
      baseStrategyName: "Mean Reversion FX",
      targetStrategyName: "Index Momentum",
      addedPositions: [],
      removedPositions: [],
      modifiedPositions: [],
      parameterChanges: [{ key: "lookback", baseValue: null, targetValue: null }],
      metrics: {
        netPnlDelta: null,
        totalReturnDelta: 0,
        fillCountDelta: null,
        baseNetPnl: null,
        targetNetPnl: null,
        baseTotalReturn: 0,
        targetTotalReturn: 0
      }
    };
    vi.spyOn(api, "diffRuns").mockResolvedValue(diff);

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    const checkboxes = screen.getAllByRole("checkbox", { name: /^(Select|Remove) .+ for compare and diff$/ });
    await user.click(checkboxes[0]);
    await user.click(checkboxes[1]);
    await user.click(screen.getByRole("button", { name: /diff 2 runs/i }));

    await waitFor(() => {
      expect(screen.getByText("Position comparison unavailable. Both runs need a retained portfolio snapshot.")).toBeInTheDocument();
      expect(screen.queryByRole("table", { name: "Position diff rows" })).not.toBeInTheDocument();
    });
    expect(screen.getByRole("group", { name: /^Net P&L delta Not available/ })).toHaveTextContent("Not available");
    expect(screen.getByRole("group", { name: /^Return delta .*0.00%/ })).toHaveTextContent("0.00%");
    expect(screen.getByRole("group", { name: /^Fill count delta Not available/ })).toHaveTextContent("Not available");
    expect(screen.getByRole("row", { name: "Inspect lookback parameter diff" }))
      .toHaveTextContent(/lookback\s*Not available\s*Not available/);
  });

  it("loads and displays promotion history when history button is clicked", async () => {
    const history: PromotionRecord[] = [
      {
        promotionId: "promo-1",
        strategyId: "strat-1",
        strategyName: "Carry Pair FX",
        sourceRunType: "backtest",
        targetRunType: "paper",
        qualifyingSharpe: 1.82,
        qualifyingMaxDrawdownPercent: -0.032,
        qualifyingTotalReturn: 0.065,
        promotedAt: "2026-03-25T12:00:00Z"
      },
      {
        promotionId: "promo-2",
        strategyId: "strat-2",
        strategyName: "Index Momentum",
        sourceRunType: "paper",
        targetRunType: "live",
        sourceRunId: "run-paper-2",
        targetRunId: "run-live-2",
        decision: "Approved for live",
        approvedBy: "risk-ops",
        approvalReason: "Manual override evidence accepted.",
        auditReference: "audit-live-2",
        qualifyingSharpe: 1.31,
        qualifyingMaxDrawdownPercent: -0.044,
        qualifyingTotalReturn: 0.088,
        promotedAt: "2026-03-26T12:00:00Z"
      }
    ];
    vi.spyOn(api, "getPromotionHistory").mockResolvedValue(history);

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    await user.click(screen.getByRole("button", { name: /promotion history/i }));

    await waitFor(() => {
      expect(screen.getAllByText("Carry Pair FX").length).toBeGreaterThanOrEqual(1);
    });
    expect(screen.getAllByText("1.820").length).toBeGreaterThanOrEqual(1);
    const carryRow = screen.getByRole("row", { name: "Inspect Carry Pair FX promotion decision" });
    const momentumRow = screen.getByRole("row", { name: "Inspect Index Momentum promotion decision" });
    expect(carryRow).toHaveAttribute("aria-controls", "strategy-promotion-history-selected-detail");
    expect(carryRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Selected promotion decision detail for Carry Pair FX" }))
      .toHaveTextContent("Approved for paper promotion decision");

    await user.click(momentumRow);

    expect(momentumRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Selected promotion decision detail for Index Momentum" }))
      .toHaveTextContent("Manual override evidence accepted.");
    expect(screen.getByText("audit-live-2")).toBeInTheDocument();

    carryRow.focus();
    await user.keyboard("{Enter}");

    expect(carryRow).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "Selected promotion decision detail for Carry Pair FX" }))
      .toBeInTheDocument();
    expect(api.getPromotionHistory).toHaveBeenCalledOnce();
  });

  it("renders empty promotion-history guidance when history returns no rows", async () => {
    vi.spyOn(api, "getPromotionHistory").mockResolvedValue([]);

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    await user.click(screen.getByRole("button", { name: /promotion history/i }));

    await waitFor(() => {
      expect(screen.getAllByText("No promotion history records returned.").length).toBeGreaterThanOrEqual(2);
    });
  });

  it("submits the governed Paper approval with canonical checklist and exact retained evidence", async () => {
    vi.spyOn(api, "evaluatePromotion").mockResolvedValue({
      runId: "run-2",
      strategyId: "run-2",
      strategyName: "Index Momentum",
      sourceMode: "backtest",
      targetMode: "paper",
      isEligible: true,
      sharpeRatio: 1.25,
      maxDrawdownPercent: -0.04,
      totalReturn: 0.08,
      reason: "Promotion gates passed.",
      found: true,
      ready: true
    });
    vi.mocked(api.getRunReviewPacket).mockResolvedValue(buildPromotionRunReviewPacket());
    vi.spyOn(api, "approvePromotion").mockResolvedValue({
      success: true,
      promotionId: "promotion-1",
      newRunId: "paper-run-1",
      reason: "Strategy promoted from Backtest to Paper.",
      auditReference: "audit-1",
      approvedBy: "portfolio-manager"
    });

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    await user.click(screen.getByRole("checkbox", { name: "Select Index Momentum for compare and diff" }));
    await user.click(screen.getByRole("button", { name: /promote to paper/i }));

    const acknowledgement = await screen.findByRole("checkbox", {
      name: "I reviewed the four canonical promotion checks and the exact retained Evidence Vault source."
    });
    let approveButton = screen.getByRole("button", { name: /Approve Paper promotion unavailable:/i });
    expect(approveButton).toBeDisabled();
    expect(approveButton).toHaveAttribute(
      "title",
      "Acknowledge the canonical checklist and retained source evidence before approving Paper promotion."
    );

    await user.click(acknowledgement);
    approveButton = screen.getByRole("button", { name: "Approve Paper promotion from selected strategy run" });
    await user.click(approveButton);

    await waitFor(() => {
      expect(api.approvePromotion).toHaveBeenCalledWith(expect.objectContaining({
        runId: "run-2",
        approvalChecklist: [
          "DK1_TRUST_PACKET_REVIEWED",
          "RUN_LINEAGE_REVIEWED",
          "PORTFOLIO_LEDGER_CONTINUITY_REVIEWED",
          "RISK_CONTROLS_REVIEWED"
        ],
        evidenceReferences: [
          "DK1_TRUST_PACKET_REVIEWED:evidence://evidence-vault/ev-0123456789abcdef01234567",
          "RUN_LINEAGE_REVIEWED:evidence://evidence-vault/ev-0123456789abcdef01234567",
          "PORTFOLIO_LEDGER_CONTINUITY_REVIEWED:evidence://evidence-vault/ev-0123456789abcdef01234567",
          "RISK_CONTROLS_REVIEWED:evidence://evidence-vault/ev-0123456789abcdef01234567"
        ]
      }));
    });
    expect(screen.getByText("Paper promotion approved - target run paper-run-1")).toBeInTheDocument();
    expect(screen.getByRole("button", {
      name: "Open Trading promotion record for target run paper-run-1"
    })).toBeInTheDocument();
  });

  it("keeps governed promotion review visible and locked while approval is pending", async () => {
    vi.spyOn(api, "evaluatePromotion").mockResolvedValue({
      runId: "run-2",
      strategyId: "run-2",
      strategyName: "Index Momentum",
      sourceMode: "backtest",
      targetMode: "paper",
      isEligible: true,
      sharpeRatio: 1.25,
      maxDrawdownPercent: -0.04,
      totalReturn: 0.08,
      reason: "Promotion gates passed.",
      found: true,
      ready: true
    });
    vi.mocked(api.getRunReviewPacket).mockResolvedValue(buildPromotionRunReviewPacket());
    const pendingDecision = createDeferred<Awaited<ReturnType<typeof api.approvePromotion>>>();
    vi.spyOn(api, "approvePromotion").mockReturnValue(pendingDecision.promise);

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    await user.click(screen.getByRole("checkbox", { name: "Select Index Momentum for compare and diff" }));
    await user.click(screen.getByRole("button", { name: /promote to paper/i }));

    const acknowledgement = await screen.findByRole("checkbox", {
      name: "I reviewed the four canonical promotion checks and the exact retained Evidence Vault source."
    });
    await user.click(acknowledgement);
    await user.click(screen.getByRole("button", { name: "Approve Paper promotion from selected strategy run" }));

    await waitFor(() => {
      expect(api.approvePromotion).toHaveBeenCalledTimes(1);
    });
    expect(acknowledgement).toBeDisabled();
    expect(acknowledgement).toHaveAttribute(
      "title",
      "Promotion approval is already running; wait before changing acknowledgement."
    );
    expect(acknowledgement).toHaveAttribute(
      "aria-describedby",
      "promote-paper-approval-acknowledgement-disabled-reason"
    );
    expect(acknowledgement).toHaveAccessibleDescription(
      "Promotion approval is already running; wait before changing acknowledgement."
    );
    expect(screen.getByRole("button", { name: /Approve Paper promotion unavailable: Promotion approval is already running/i }))
      .toHaveTextContent("Approving Paper promotion...");
    expect(screen.getByRole("button", {
      name: "Promotion approval is already running; wait for the durable decision before closing review."
    })).toBeDisabled();

    await user.click(screen.getByRole("button", { name: "Clear selection" }));
    await user.click(screen.getByRole("button", { name: "Remove Index Momentum from the comparison" }));
    await user.click(screen.getByRole("checkbox", { name: "Select Mean Reversion FX for compare and diff" }));
    expect(screen.getByText("Wait for the Paper promotion decision before changing the selection.")).toBeInTheDocument();
    expect(screen.getByRole("checkbox", { name: "Remove Index Momentum for compare and diff" })).toBeChecked();
    expect(screen.getByRole("checkbox", { name: "Select Mean Reversion FX for compare and diff" })).not.toBeChecked();
    await act(async () => {
      pendingDecision.resolve({
        success: true,
        promotionId: "promotion-pending",
        newRunId: "paper-run-pending",
        reason: "Strategy promoted from Backtest to Paper.",
        auditReference: "audit-pending",
        approvedBy: "portfolio-manager"
      });
      await pendingDecision.promise;
    });
    expect(screen.getByText("Paper promotion approved - target run paper-run-pending")).toBeInTheDocument();
    expect(api.approvePromotion).toHaveBeenCalledTimes(1);
  });

  it("discards pending promotion evaluation when the selected run changes", async () => {
    const pending = createDeferred<PromotionEvaluationResult>();
    vi.spyOn(api, "evaluatePromotion").mockReturnValueOnce(pending.promise);

    const user = userEvent.setup();
    renderWithRouter(<StrategyScreen data={twoRuns} />);

    await user.click(screen.getByRole("checkbox", { name: "Select Index Momentum for compare and diff" }));
    await user.click(screen.getByRole("button", { name: /promote to paper/i }));

    expect(screen.getByRole("button", { name: /evaluating/i })).toBeDisabled();

    await user.click(screen.getByRole("checkbox", { name: "Remove Index Momentum for compare and diff" }));

    await act(async () => {
      pending.resolve({
        runId: "run-2",
        strategyId: "run-2",
        strategyName: "Index Momentum",
        sourceMode: "backtest",
        targetMode: "paper",
        isEligible: true,
        sharpeRatio: 1.25,
        maxDrawdownPercent: -0.04,
        totalReturn: 0.08,
        reason: "Promotion gates passed.",
        found: true,
        ready: true
      });
      await pending.promise;
    });

    expect(screen.queryByText("Eligible for paper trading")).not.toBeInTheDocument();
    expect(screen.queryByRole("checkbox", {
      name: "I reviewed the four canonical promotion checks and the exact retained Evidence Vault source."
    })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /promote to paper/i })).toBeDisabled();
  });
});

describe("StrategyScreen route views", () => {
  it("leads the overview with retained runs and retains focused task routes", async () => {
    renderWithRouter(<StrategyScreen data={twoRuns} />, { initialEntries: ["/strategy"] });

    // The sidebar is the only sub-route navigation; the route heading says where you are.
    expect(screen.queryByRole("tablist", { name: "Strategy routes" })).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Strategy overview" })).toBeInTheDocument();
    expect(screen.getByRole("treegrid", { name: "Retained strategy runs" })).toBeInTheDocument();
    await userEvent.setup().click(screen.getByText("Strategy authoring and analysis tools"));
    expect(screen.getAllByRole("link", { name: /^Open Designer:/ })[0]).toHaveAttribute("href", "/strategy/designer");
    expect(screen.getByRole("link", { name: /^Open Strategy Lab:/ })).toHaveAttribute("href", "/strategy/lab");
    expect(screen.getByRole("link", { name: /^Open Promotions:/ })).toHaveAttribute("href", "/strategy/promotions");
    expect(screen.getByText("PlotTool analytics")).toBeInTheDocument();

    expect(screen.getByRole("link", { name: "Inspect study availability" })).toHaveAttribute("href", "/strategy/lab");
    expect(screen.queryByText("PlotTool workstation")).not.toBeInTheDocument();
    expect(screen.queryByText("Strategy run library")).not.toBeInTheDocument();
  });

  it("scopes /strategy/promotions to the run library and keeps raw run IDs in technical details", () => {
    renderWithRouter(<StrategyScreen data={twoRuns} />, { initialEntries: ["/strategy/promotions"] });

    expect(screen.queryByRole("tablist", { name: "Strategy routes" })).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Promotion review" })).toBeInTheDocument();
    expect(screen.getByText("Strategy run library")).toBeInTheDocument();
    const runReferences = screen.getByText("Run references").closest("details");
    expect(runReferences).not.toBeNull();
    expect(runReferences).not.toHaveAttribute("open");
    expect(runReferences).toHaveTextContent("Run ID");
    expect(runReferences).toHaveTextContent("run-1");
    expect(screen.getByRole("region", { name: "Selected strategy run detail for Mean Reversion FX" }))
      .not.toHaveTextContent("Run ID");
    expect(screen.queryByText("PlotTool workstation")).not.toBeInTheDocument();
  });

  it("scopes /strategy/lab to the PlotTool workstation", () => {
    renderWithRouter(<StrategyScreen data={twoRuns} />, { initialEntries: ["/strategy/lab"] });

    expect(screen.queryByRole("tablist", { name: "Strategy routes" })).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Strategy Lab" })).toBeInTheDocument();
    expect(screen.getByText("PlotTool workstation")).toBeInTheDocument();
    expect(screen.queryByText("Strategy run library")).not.toBeInTheDocument();
  });
});

function restoreApiSpy(fn: unknown) {
  const spy = fn as { mockRestore?: () => void };
  spy.mockRestore?.();
}

function createDeferred<T>() {
  let resolve!: (value: T | PromiseLike<T>) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((promiseResolve, promiseReject) => {
    resolve = promiseResolve;
    reject = promiseReject;
  });

  return { promise, resolve, reject };
}
