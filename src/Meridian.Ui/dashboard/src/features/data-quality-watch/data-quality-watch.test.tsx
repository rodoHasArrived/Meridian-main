import userEvent from "@testing-library/user-event";
import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { getDeclarativeConnectorHealth } from "@/lib/api/declarative-connectors.api";
import * as qualityApi from "./quality-read.api";
import { qualityWatchScenario } from "./quality-watch.scenario";
import { DataQualityWatch } from "./data-quality-watch";
import { PageTrustProvider, usePageTrustRegistry } from "@/lib/page-trust-context";
import { ApiError } from "@/lib/api-errors";
import { GlobalRefreshProvider } from "@/lib/global-refresh";

vi.mock("./quality-read.api", async (importOriginal) => ({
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
  api.getQualityHealth.mockResolvedValue(qualityWatchScenario.health);
  api.getUnhealthyQualitySymbols.mockResolvedValue(qualityWatchScenario.unhealthy);
  api.getQualityLatencyStatistics.mockResolvedValue(qualityWatchScenario.latency);
  api.getHighLatencyQualitySymbols.mockResolvedValue(qualityWatchScenario.slow);
  api.getTopErrorQualitySymbols.mockResolvedValue(qualityWatchScenario.noisy);
  api.getQualityCompletenessSummary.mockResolvedValue(qualityWatchScenario.completeness);
  api.getLowCompletenessQualitySymbols.mockResolvedValue(qualityWatchScenario.lowCompleteness);
  api.getUnacknowledgedQualityAnomalies.mockResolvedValue(qualityWatchScenario.anomalies);
  api.getStaleQualitySymbols.mockResolvedValue(overrides.stale ?? qualityWatchScenario.stale);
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

  const reads = [
    ["getQualityHealth", "Health"],
    ["getUnhealthyQualitySymbols", "Unhealthy symbols"],
    ["getQualityLatencyStatistics", "Latency statistics"],
    ["getHighLatencyQualitySymbols", "High latency"],
    ["getTopErrorQualitySymbols", "Top error symbols"],
    ["getQualityCompletenessSummary", "Completeness summary"],
    ["getLowCompletenessQualitySymbols", "Low completeness"],
    ["getUnacknowledgedQualityAnomalies", "Unacknowledged anomalies"],
    ["getStaleQualitySymbols", "Stale symbols"]
  ] as const;

  it.each(reads)("recovers %s independently without refetching unrelated evidence", async (key, label) => {
    primeReads();
    api[key].mockRejectedValueOnce(new ApiError({ status: 503, path: "/api/quality", detail: "Service unavailable" }));
    const user = userEvent.setup();
    render(<DataQualityWatch />);

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent(`${label}: Service unavailable`);
    expect(screen.queryByText(/^No (unhealthy symbols|symbols returned|unacknowledged anomalies|symbol-dates returned)/)).toBeNull();
    expect(screen.queryByText("0")).toBeNull();
    if (key !== "getTopErrorQualitySymbols") expect(screen.getByText("1,200 errors")).toBeVisible();
    if (key !== "getUnhealthyQualitySymbols") expect(screen.getByText("Sequence gaps")).toBeVisible();
    if (key === "getStaleQualitySymbols") expect(screen.queryByText("None")).toBeNull();

    within(alert).getByRole("button", { name: `Retry loading ${label}` }).focus();
    await user.keyboard("{Enter}");
    expect(await screen.findByText(`${label} loaded.`)).toBeVisible();
    expect(screen.getByRole("heading", { name: "Quality watch" })).toHaveFocus();
    expect(screen.queryByRole("alert")).toBeNull();
    for (const [read] of reads) expect(api[read]).toHaveBeenCalledTimes(read === key ? 2 : 1);
  });

  it.each([401, 403])("drops previous evidence on HTTP %s and identifies the access restriction", async status => {
    primeReads();
    const view = render(<GlobalRefreshProvider sequence={0}><DataQualityWatch /></GlobalRefreshProvider>);
    await screen.findByText("1,200 errors");
    api.getTopErrorQualitySymbols.mockRejectedValue(new ApiError({ path: "/api/quality", status, detail: "Restricted details" }));
    view.rerender(<GlobalRefreshProvider sequence={1}><DataQualityWatch /></GlobalRefreshProvider>);

    expect(await screen.findByRole("alert")).toHaveTextContent("Top error symbols: Access unavailable.");
    const section = within(screen.getByRole("region", { name: "Noisiest symbols" }));
    expect(section.getByText("Access unavailable.")).toBeVisible();
    expect(section.queryByText("0")).toBeNull();
    expect(section.queryByRole("table")).toBeNull();
    expect(screen.queryByText("1,200 errors")).toBeNull();
    expect(screen.queryByText(/Restricted details/)).toBeNull();
    expect(screen.getByText("Price spike")).toBeVisible();
  });

  it("rejects nulls, malformed lists and incomplete rows instead of claiming a successful read", async () => {
    primeReads();
    api.getUnhealthyQualitySymbols.mockResolvedValue(null as never);
    api.getTopErrorQualitySymbols.mockResolvedValue({} as never);
    api.getLowCompletenessQualitySymbols.mockResolvedValue([{ symbol: "TSLA" }] as never);
    api.getQualityCompletenessSummary.mockResolvedValue({} as never);
    render(<DataQualityWatch />);

    const issues = within(await screen.findByRole("alert"));
    expect(issues.getAllByText(/incomplete or invalid evidence/)).toHaveLength(4);
    expect(screen.queryByText(/^No (unhealthy symbols|symbols returned|symbol-dates returned)/)).toBeNull();
    expect(screen.queryByRole("button", { name: /Inspect gaps/ })).toBeNull();
    expect(screen.getByText("Price spike")).toBeVisible();
  });

  it("renders a verified empty list without waiting for a stalled read", async () => {
    primeReads();
    api.getHighLatencyQualitySymbols.mockImplementation(() => new Promise(() => {}));
    api.getUnacknowledgedQualityAnomalies.mockResolvedValue([]);
    render(<DataQualityWatch />);

    expect(await screen.findByText("No unacknowledged anomalies returned.")).toBeVisible();
    expect(within(screen.getByRole("region", { name: "Unacknowledged anomalies" })).getByText("0")).toBeVisible();
    const slow = within(screen.getByRole("region", { name: /Slowest symbols/ }));
    expect(slow.getByText("Loading evidence…")).toBeVisible();
    expect(slow.queryByText("0")).toBeNull();
    expect(screen.getByText("1,200 errors")).toBeVisible();
  });

  it("discards a late individual retry after a header refresh", async () => {
    primeReads();
    let finish!: (rows: string[]) => void;
    api.getStaleQualitySymbols.mockRejectedValueOnce(new Error("Service unavailable"))
      .mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }));
    const view = render(<GlobalRefreshProvider sequence={0}><DataQualityWatch /></GlobalRefreshProvider>);
    fireEvent.click(await screen.findByRole("button", { name: "Retry loading Stale symbols" }));
    const signal = api.getStaleQualitySymbols.mock.calls[1]?.[0]?.signal;
    expect(screen.getByText("Loading quality evidence for Stale symbols…")).toBeVisible();
    expect(screen.getByText("1,200 errors")).toBeVisible();
    view.rerender(<GlobalRefreshProvider sequence={1}><DataQualityWatch /></GlobalRefreshProvider>);
    expect(await screen.findByText("None")).toBeVisible();
    expect(signal?.aborted).toBe(true);
    await act(async () => { finish(["OBSOLETE"]); });
    expect(screen.queryByText(/OBSOLETE/)).toBeNull();
    expect(screen.queryByText(/Stale symbols loaded/)).toBeNull();
  });

  it("qualifies the page refresh while any rollup remains missing and clears the failure on recovery", async () => {
    function Page() {
      const { registry, pageRefresh } = usePageTrustRegistry();
      return <PageTrustProvider registry={registry}>
        <span>Page refresh {pageRefresh ?? "settled"}</span>
        <DataQualityWatch />
      </PageTrustProvider>;
    }
    primeReads();
    for (const [read] of reads) api[read].mockRejectedValueOnce(new Error("quality service offline"));
    render(<Page />);
    expect(screen.getByText("Page refresh refreshing")).toBeVisible();
    expect(await screen.findByText("Page refresh failed")).toBeVisible();
    fireEvent.click(screen.getByRole("button", { name: "Retry loading Unhealthy symbols" }));
    expect(await screen.findByText("Sequence gaps")).toBeVisible();
    expect(screen.getByText("Page refresh partial")).toBeVisible();
    fireEvent.click(screen.getByRole("button", { name: "Retry loading the quality watch" }));
    expect(await screen.findByText("Page refresh settled")).toBeVisible();
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("says an outage once instead of repeating it under every table", async () => {
    for (const [read] of reads) api[read].mockRejectedValue(new Error("quality service offline"));
    render(<DataQualityWatch />);

    expect(await screen.findByText("Quality watch unavailable")).toBeInTheDocument();
    expect(within(screen.getByRole("alert")).getAllByRole("button", { name: /Retry loading/ })).toHaveLength(9);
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

  it("dismisses the pinned observation when the completeness collection becomes inaccessible", async () => {
    primeReads();
    vi.stubGlobal("fetch", vi.fn().mockImplementation(() => Promise.resolve(Response.json(analysis))));
    const view = render(<GlobalRefreshProvider sequence={0}><DataQualityWatch /></GlobalRefreshProvider>);
    fireEvent.click(await screen.findByRole("button", { name: /Inspect gaps for TSLA/ }));
    expect(await screen.findByText("Trade · Feed A")).toBeVisible();
    api.getLowCompletenessQualitySymbols.mockRejectedValueOnce(new ApiError({ path: "/api/quality", status: 403 }));
    view.rerender(<GlobalRefreshProvider sequence={1}><DataQualityWatch /></GlobalRefreshProvider>);
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(screen.queryByText(/8,400 events recorded/)).toBeNull();
    expect(screen.getByRole("heading", { name: "Quality watch" })).toHaveFocus();
    view.rerender(<GlobalRefreshProvider sequence={2}><DataQualityWatch /></GlobalRefreshProvider>);
    await screen.findByRole("button", { name: /Inspect gaps for TSLA/ });
    expect(screen.queryByRole("dialog")).toBeNull();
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
