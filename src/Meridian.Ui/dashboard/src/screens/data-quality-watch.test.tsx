import userEvent from "@testing-library/user-event";
import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as qualityApi from "@/lib/api/data-quality-watch.api";
import { getDeclarativeConnectorHealth } from "@/lib/api/declarative-connectors.api";
import { DataQualityWatch } from "@/screens/data-quality-watch";
import { GlobalRefreshProvider } from "@/lib/global-refresh";

vi.mock("@/lib/api/data-quality-watch.api", async (importOriginal) => ({
  ...await importOriginal<typeof qualityApi>(),
  getQualityHealth: vi.fn(),
  getUnhealthyQualitySymbols: vi.fn(),
  getQualityLatencyStatistics: vi.fn(),
  getHighLatencyQualitySymbols: vi.fn(),
  getTopErrorQualitySymbols: vi.fn(),
  getQualityCompletenessSummary: vi.fn(),
  getLowCompletenessQualitySymbols: vi.fn(),
  getUnacknowledgedQualityAnomalies: vi.fn(),
  getStaleQualitySymbols: vi.fn()
}));

vi.mock("@/lib/api/declarative-connectors.api", () => ({
  getDeclarativeConnectorHealth: vi.fn()
}));

const api = vi.mocked(qualityApi);

afterEach(() => {
  vi.resetAllMocks();
  vi.unstubAllGlobals();
});

function primeReads(overrides: { stale?: string[] } = {}) {
  vi.mocked(getDeclarativeConnectorHealth).mockResolvedValue({ evidenceRetained: true, instances: [] });
  api.getQualityHealth.mockResolvedValue({
    status: "degraded",
    score: 0.812,
    activeSymbols: 42,
    symbolsWithIssues: 5,
    gapsLast5Min: 2,
    errorsLast5Min: 7,
    anomaliesLast5Min: 1,
    timestamp: "2026-08-26T16:00:00Z"
  });
  api.getUnhealthyQualitySymbols.mockResolvedValue([
    {
      symbol: "AAPL",
      state: 2,
      score: 0.41,
      lastEvent: "2026-08-26T15:52:00Z",
      timeSinceLastEvent: "00:08:00",
      activeIssues: ["Sequence gaps"]
    }
  ]);
  api.getQualityLatencyStatistics.mockResolvedValue({
    symbolsTracked: 42,
    totalSamples: 128_400,
    globalMeanMs: 18.4,
    globalP50Ms: 12,
    globalP90Ms: 44.5,
    globalP99Ms: 1240,
    fastestSymbol: "MSFT",
    slowestSymbol: "TSLA",
    distributionsBySymbol: {},
    calculatedAt: "2026-08-26T16:00:00Z"
  });
  api.getHighLatencyQualitySymbols.mockResolvedValue([{ symbol: "TSLA", p99Ms: 1240 }]);
  api.getTopErrorQualitySymbols.mockResolvedValue([{ symbol: "NVDA", errorCount: 1200 }]);
  api.getQualityCompletenessSummary.mockResolvedValue({
    totalSymbolDates: 210,
    averageScore: 0.94,
    minScore: 0.32,
    maxScore: 1,
    symbolsTracked: 42,
    datesTracked: 5,
    totalEvents: 900_000,
    totalExpectedEvents: 950_000,
    overallCoverage: 0.947,
    gradeDistribution: { A: 180, F: 8 },
    calculatedAt: "2026-08-26T16:00:00Z"
  });
  api.getLowCompletenessQualitySymbols.mockResolvedValue([
    {
      symbol: "TSLA",
      date: "2026-08-26",
      score: 0.42,
      expectedEvents: 20_000,
      actualEvents: 8_400,
      isAutoCalibrated: true,
      missingEvents: 11_600,
      tradingDuration: "06:30:00",
      coveredDuration: "02:44:00",
      coveragePercent: 42,
      calculatedAt: "2026-08-26T16:00:00Z",
      grade: "F"
    }
  ]);
  api.getUnacknowledgedQualityAnomalies.mockResolvedValue([
    {
      id: "anomaly-1",
      timestamp: "2026-08-26T15:40:00Z",
      symbol: "TSLA",
      type: 0,
      severity: 3,
      description: "Price moved 12 standard deviations in one tick.",
      expectedValue: 250,
      actualValue: 310,
      deviationPercent: 24,
      zScore: 12.4,
      provider: "polygon",
      isAcknowledged: false,
      detectedAt: "2026-08-26T15:40:01Z"
    }
  ]);
  api.getStaleQualitySymbols.mockResolvedValue(overrides.stale ?? []);
}

describe("DataQualityWatch", () => {
  it("shows which symbols are unhealthy, slow, noisy, incomplete, and anomalous", async () => {
    primeReads();
    render(<DataQualityWatch />);

    expect(await screen.findByText("Unhealthy")).toBeInTheDocument();
    expect(screen.getByText("Sequence gaps")).toBeInTheDocument();
    expect(screen.getByText("1,200 errors")).toBeInTheDocument();
    expect(screen.getByText("Price spike")).toBeInTheDocument();
    expect(screen.getByText("Critical")).toBeInTheDocument();
    expect(screen.getByText("11,600 below 20,000 expected")).toBeInTheDocument();
  });

  it("asks for the latency threshold and anomaly count it labels the sections with", async () => {
    primeReads();
    render(<DataQualityWatch />);

    await waitFor(() => expect(api.getHighLatencyQualitySymbols).toHaveBeenCalledWith(100, expect.objectContaining({ allowDevelopmentFallback: false })));
    expect(api.getUnacknowledgedQualityAnomalies).toHaveBeenCalledWith(25, expect.any(Object));
    expect(api.getTopErrorQualitySymbols).toHaveBeenCalledWith(10, expect.any(Object));
    expect(await screen.findByText(/p99 over 100ms/)).toBeInTheDocument();
  });

  it("raises the stale-symbol notice only when symbols have gone silent", async () => {
    primeReads();
    const { unmount } = render(<DataQualityWatch />);
    await screen.findByText("Unhealthy");
    expect(screen.queryByText(/stopped reporting/)).not.toBeInTheDocument();
    unmount();

    vi.resetAllMocks();
    primeReads({ stale: ["AAPL", "TSLA"] });
    render(<DataQualityWatch />);

    expect(await screen.findByText("2 symbols have stopped reporting: AAPL, TSLA."))
      .toBeInTheDocument();
  });

  it("names the rollups that failed and calls it a gap while the headline survives", async () => {
    primeReads();
    api.getTopErrorQualitySymbols.mockRejectedValue(new Error("sequence tracker offline"));
    render(<DataQualityWatch />);

    expect(await screen.findByText("Quality watch loaded with gaps")).toBeInTheDocument();
    expect(screen.getByText(/Top error symbols: sequence tracker offline/)).toBeInTheDocument();
    expect(screen.queryByText(/^Health:/)).not.toBeInTheDocument();
  });

  it("keeps available evidence when the headline itself did not load", async () => {
    primeReads();
    api.getQualityHealth.mockRejectedValue(new Error("quality service offline"));
    render(<DataQualityWatch />);

    expect(await screen.findByText("Quality watch loaded with gaps")).toBeInTheDocument();
    expect(screen.getByText(/Health: quality service offline/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Retry loading the quality watch" })).toBeEnabled();
  });

  it("distinguishes a failed read from an empty result and recovers on retry", async () => {
    primeReads();
    api.getLowCompletenessQualitySymbols.mockRejectedValueOnce(new Error("read unavailable")).mockResolvedValue([]);
    api.getUnhealthyQualitySymbols.mockResolvedValue([]);
    render(<DataQualityWatch />);

    expect(await screen.findByText("Evidence unavailable.")).toBeInTheDocument();
    expect(screen.getByText("No unhealthy symbols returned.")).toBeInTheDocument();
    expect(within(screen.getByText("Lowest completeness").parentElement!).queryByText("0")).toBeNull();
    expect(screen.queryByText("No symbol-dates returned below the completeness threshold.")).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "Retry loading the quality watch" }));
    expect(await screen.findByText("No symbol-dates returned below the completeness threshold.")).toBeInTheDocument();
    expect(within(screen.getByText("Lowest completeness").parentElement!).getByText("0")).toBeInTheDocument();
    expect(screen.queryByText("Evidence unavailable.")).toBeNull();
  });

  it("says an outage once instead of repeating it under every table", async () => {
    for (const read of [
      api.getQualityHealth, api.getUnhealthyQualitySymbols, api.getQualityLatencyStatistics,
      api.getHighLatencyQualitySymbols, api.getTopErrorQualitySymbols, api.getQualityCompletenessSummary,
      api.getLowCompletenessQualitySymbols, api.getUnacknowledgedQualityAnomalies, api.getStaleQualitySymbols
    ]) {
      read.mockRejectedValue(new Error("quality service offline"));
    }
    render(<DataQualityWatch />);

    expect(await screen.findByText("Quality watch unavailable")).toBeInTheDocument();
    // The banner names each failed read; the five tables with nothing to show are left out.
    expect(screen.getByText(/Unhealthy symbols: quality service offline/)).toBeInTheDocument();
    expect(screen.queryByText("Evidence unavailable.")).toBeNull();
    expect(screen.queryByRole("table", { name: "Unhealthy symbols" })).toBeNull();
    expect(screen.queryByRole("table", { name: "Unacknowledged quality anomalies" })).toBeNull();
    expect(screen.getByRole("button", { name: "Retry loading the quality watch" })).toBeEnabled();
  });

  it("discards superseded results and aborts the active read on unmount", async () => {
    primeReads();
    let finishFirst!: (symbols: string[]) => void;
    api.getStaleQualitySymbols.mockImplementationOnce(() => new Promise(resolve => { finishFirst = resolve; }));
    const view = render(<GlobalRefreshProvider sequence={0}><DataQualityWatch /></GlobalRefreshProvider>);
    const first = api.getStaleQualitySymbols.mock.calls[0]?.[0]?.signal;
    expect(screen.getAllByText("Loading evidence…").length).toBeGreaterThan(0);
    expect(within(screen.getByText("Lowest completeness").parentElement!).queryByText("0")).toBeNull();

    view.rerender(<GlobalRefreshProvider sequence={1}><DataQualityWatch /></GlobalRefreshProvider>);
    expect(await screen.findByText("Unhealthy")).toBeInTheDocument();
    expect(first?.aborted).toBe(true);
    await act(async () => { finishFirst(["OBSOLETE"]); });
    expect(screen.queryByText(/OBSOLETE/)).toBeNull();
    view.unmount();
    expect(api.getStaleQualitySymbols.mock.calls[1]?.[0]?.signal?.aborted).toBe(true);
  });

  it("refetches every rollup on refresh", async () => {
    primeReads();
    const { rerender } = render(<GlobalRefreshProvider sequence={0}><DataQualityWatch /></GlobalRefreshProvider>);
    await screen.findByText("Unhealthy");
    expect(screen.queryByRole("button", { name: /Refresh|Retry/ })).not.toBeInTheDocument();

    rerender(<GlobalRefreshProvider sequence={1}><DataQualityWatch /></GlobalRefreshProvider>);

    await waitFor(() => expect(api.getQualityHealth).toHaveBeenCalledTimes(2));
    expect(api.getStaleQualitySymbols).toHaveBeenCalledTimes(2);
  });
});

const gap = {
  symbol: "TSLA", eventType: "Trade", gapStart: "2026-08-26T15:30:00Z",
  gapEnd: "2026-08-26T15:35:00Z", duration: "00:05:00", estimatedMissedEvents: 17,
  provider: "Feed A", possibleCause: "Possible feed interruption"
};
const analysis = {
  symbol: "TSLA", date: "2026-08-26", totalGaps: 1, analyzedAt: "2026-08-26T16:12:00Z", gaps: [gap]
};

describe("gap evidence from a completeness observation", () => {
  it("reads the selected UTC date on demand, pages detector estimates and returns keyboard focus", async () => {
    primeReads();
    const rows = Array.from({ length: 21 }, (_, index) => ({ ...gap, provider: index === 20 ? null : `Feed ${index + 1}` }));
    const fetch = vi.fn().mockResolvedValue(Response.json({ ...analysis, gaps: rows, totalGaps: 21 }));
    vi.stubGlobal("fetch", fetch);
    const user = userEvent.setup();
    render(<DataQualityWatch />);
    const trigger = await screen.findByRole("button", { name: "Inspect gaps for TSLA on 2026-08-26" });
    expect(fetch).not.toHaveBeenCalled();
    trigger.focus();
    await user.keyboard("{Enter}");
    const drawer = within(await screen.findByRole("dialog", { name: /Gap evidence · TSLA · 2026-08-26 UTC/ }));
    expect(await drawer.findByText("Showing 1–20 of 21 detected intervals")).toBeVisible();
    expect(drawer.getByText(/8,400 events recorded · 20,000 expected/)).toBeVisible();
    expect(drawer.getByText(/auto-calibrated from observed activity/)).toBeVisible();
    expect(fetch).toHaveBeenCalledOnce();
    expect(fetch).toHaveBeenCalledWith("/api/quality/gap-analysis?symbol=TSLA&date=2026-08-26",
      expect.objectContaining({ signal: expect.any(AbortSignal) }));
    expect(drawer.getAllByRole("listitem")).toHaveLength(20);
    await user.click(drawer.getByRole("button", { name: "Next intervals" }));
    expect(drawer.getByText("Trade · Provider unreported")).toBeVisible();
    expect(drawer.getByText("Duration 00:05:00 · Estimated missed events 17")).toBeVisible();
    expect(drawer.getByText(/Possible cause \(detector inference\)/)).toBeVisible();
    await user.keyboard("{Escape}");
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(trigger).toHaveFocus();
    expect(fetch).toHaveBeenCalledOnce();
  });

  it.each([
    ["wrong symbol", { ...analysis, symbol: "OTHER" }],
    ["wrong date", { ...analysis, date: "2026-08-27" }],
    ["wrong interval", { ...analysis, gaps: [{ ...gap, symbol: "OTHER" }] }],
    ["partial payload", { ...analysis, totalGaps: 4 }]
  ])("rejects %s and distinguishes a successful empty retry from the shortfall", async (_, invalid) => {
    primeReads();
    const fetch = vi.fn().mockResolvedValueOnce(Response.json(invalid))
      .mockResolvedValueOnce(Response.json({ ...analysis, totalGaps: 0, gaps: [] }));
    vi.stubGlobal("fetch", fetch);
    const user = userEvent.setup();
    render(<DataQualityWatch />);
    await user.click(await screen.findByRole("button", { name: /Inspect gaps for TSLA/ }));
    expect(await screen.findByText("Gap evidence unavailable")).toBeVisible();
    expect(screen.queryByText(/No retained detector intervals start/)).toBeNull();
    await user.click(screen.getByRole("button", { name: "Retry loading gap evidence" }));
    expect(await screen.findByText(/No retained detector intervals start on this date/)).toBeVisible();
    expect(screen.getByRole("heading", { name: "Detected intervals" })).toHaveFocus();
    expect(screen.getByText("11,600 below 20,000 expected")).toBeInTheDocument();
  });

  it("keeps the selected observation during refresh and returns to the watch if its row disappears", async () => {
    primeReads();
    vi.stubGlobal("fetch", vi.fn().mockImplementation(() => Promise.resolve(Response.json(analysis))));
    const user = userEvent.setup();
    const { rerender } = render(<GlobalRefreshProvider sequence={0}><DataQualityWatch /></GlobalRefreshProvider>);
    await user.click(await screen.findByRole("button", { name: /Inspect gaps for TSLA/ }));
    expect(await screen.findByText("Trade · Feed A")).toBeVisible();
    api.getLowCompletenessQualitySymbols.mockResolvedValue([]);
    rerender(<GlobalRefreshProvider sequence={1}><DataQualityWatch /></GlobalRefreshProvider>);
    await waitFor(() => expect(screen.queryByRole("button", { name: /Inspect gaps for TSLA/ })).toBeNull());
    expect(screen.getByText(/8,400 events recorded · 20,000 expected/)).toBeVisible();
    await user.keyboard("{Escape}");
    expect(screen.getByRole("heading", { name: "Quality watch" })).toHaveFocus();
  });

  it("aborts an unfinished read on dismissal", async () => {
    primeReads();
    const fetch = vi.fn().mockImplementation(() => new Promise<Response>(() => {}));
    vi.stubGlobal("fetch", fetch);
    const user = userEvent.setup();
    render(<DataQualityWatch />);
    await user.click(await screen.findByRole("button", { name: /Inspect gaps for TSLA/ }));
    expect(await screen.findByText("Loading detector evidence…")).toBeVisible();
    const signal = fetch.mock.calls[0]![1].signal as AbortSignal;
    await user.keyboard("{Escape}");
    expect(signal.aborted).toBe(true);
  });
});
