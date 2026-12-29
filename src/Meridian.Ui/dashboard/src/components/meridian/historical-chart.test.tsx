import { afterEach, beforeEach, describe, expect, it, vi, type MockInstance } from "vitest";
import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";

import {
  HISTORICAL_CHART_TIMEFRAMES,
  HistoricalChartCard,
  computeChartStats,
  formatIntervalLabel
} from "@/components/meridian/historical-chart";
import * as api from "@/lib/api";
import type { HistoricalBarPoint, HistoricalBarsResponse } from "@/types";

function bar(start: string, open: number, high: number, low: number, close: number, volume: number, vwap?: number): HistoricalBarPoint {
  return { start, open, high, low, close, volume, vwap: vwap ?? close, tradeCount: 1, exactSizeTradeCount: 0 };
}

function response(bars: HistoricalBarPoint[], intervalMinutes = 5): HistoricalBarsResponse {
  return {
    success: true,
    message: null,
    symbol: "AAPL",
    intervalMinutes,
    from: null,
    to: null,
    totalBars: bars.length,
    filesProcessed: 1,
    totalFiles: 1,
    queryTimeMs: 1,
    bars,
    sources: []
  };
}

describe("computeChartStats", () => {
  it("returns nulls for empty input", () => {
    const stats = computeChartStats([]);
    expect(stats.open).toBeNull();
    expect(stats.high).toBeNull();
    expect(stats.low).toBeNull();
    expect(stats.last).toBeNull();
    expect(stats.change).toBeNull();
    expect(stats.changePct).toBeNull();
    expect(stats.volume).toBe(0);
  });

  it("aggregates open from first bar and last from final close", () => {
    const stats = computeChartStats([
      bar("2024-06-03T14:30:00Z", 100, 101, 99.5, 100.5, 1000, 100.25),
      bar("2024-06-03T14:35:00Z", 100.5, 102, 100.4, 101.7, 800, 101.2)
    ]);

    expect(stats.open).toBe(100);
    expect(stats.last).toBe(101.7);
    expect(stats.high).toBe(102);
    expect(stats.low).toBe(99.5);
    expect(stats.change).toBeCloseTo(1.7, 5);
    expect(stats.changePct).toBeCloseTo(1.7, 5);
    expect(stats.volume).toBe(1800);
    // VWAP = (100.25*1000 + 101.2*800) / 1800
    expect(stats.vwap).toBeCloseTo(100.6722, 3);
  });

  it("falls back to close when bar vwap is missing or non-positive", () => {
    const stats = computeChartStats([
      bar("2024-06-03T14:30:00Z", 100, 100, 100, 100, 100, 0),
    ]);
    expect(stats.vwap).toBe(100);
  });
});

describe("formatIntervalLabel", () => {
  it("formats sub-hour intervals as minutes", () => {
    expect(formatIntervalLabel(5)).toBe("5m");
    expect(formatIntervalLabel(30)).toBe("30m");
  });

  it("formats hourly and daily intervals", () => {
    expect(formatIntervalLabel(60)).toBe("1h");
    expect(formatIntervalLabel(240)).toBe("4h");
    expect(formatIntervalLabel(1440)).toBe("1d");
  });
});

describe("HistoricalChartCard", () => {
  // Typed from the function being spied on rather than `ReturnType<typeof vi.spyOn>`, which
  // resolves to the unparameterised overload and leaves every `mock.calls` entry implicitly `any`.
  let getBarsSpy: MockInstance<typeof api.getHistoricalBars>;

  beforeEach(() => {
    getBarsSpy = vi.spyOn(api, "getHistoricalBars").mockResolvedValue(response([]));
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("renders all timeframe options", async () => {
    render(<HistoricalChartCard symbol="AAPL" />);

    expect(screen.getByRole("status")).toHaveTextContent(/Loading 1D bars for AAPL/);

    for (const tf of HISTORICAL_CHART_TIMEFRAMES) {
      const button = await screen.findByTestId(`historical-chart-timeframe-${tf.id}`);
      expect(button).toBeInTheDocument();
      expect(button).toHaveTextContent(tf.label);
    }
  });

  it("fetches bars for the active timeframe on mount", async () => {
    render(<HistoricalChartCard symbol="AAPL" />);

    await waitFor(() => expect(getBarsSpy).toHaveBeenCalled());
    const callArg = getBarsSpy.mock.calls[0]?.[1] as api.HistoricalBarsRequest | undefined;
    expect(callArg?.intervalMinutes).toBe(HISTORICAL_CHART_TIMEFRAMES[0]!.intervalMinutes);
    expect(callArg?.from).toMatch(/^\d{4}-\d{2}-\d{2}$/);
    expect(callArg?.to).toMatch(/^\d{4}-\d{2}-\d{2}$/);
  });

  it("refetches when a different timeframe is selected", async () => {
    const user = userEvent.setup();
    render(<HistoricalChartCard symbol="AAPL" />);

    await waitFor(() => expect(getBarsSpy).toHaveBeenCalledTimes(1));

    await user.click(screen.getByTestId("historical-chart-timeframe-1M"));

    await waitFor(() => expect(getBarsSpy).toHaveBeenCalledTimes(2));
    const secondCallArg = getBarsSpy.mock.calls[1]?.[1] as api.HistoricalBarsRequest | undefined;
    expect(secondCallArg?.intervalMinutes).toBe(60);
  });

  it("renders bars and computed stats once data resolves", async () => {
    getBarsSpy.mockResolvedValueOnce(response([
      bar("2024-06-03T14:30:00Z", 100, 101, 99.5, 100.5, 1000, 100.25),
      bar("2024-06-03T14:35:00Z", 100.5, 102, 100.4, 101.7, 800, 101.2)
    ]));

    render(<HistoricalChartCard symbol="AAPL" />);

    await waitFor(() => {
      expect(screen.getByRole("rowheader", { name: "Open" })).toBeInTheDocument();
    });

    // Last close is 101.70 which should appear as a price somewhere in the card.
    expect(screen.getAllByText(/101\.70/).length).toBeGreaterThan(0);
  });

  it("shows an empty state when no bars are returned", async () => {
    getBarsSpy.mockResolvedValueOnce(response([]));

    render(<HistoricalChartCard symbol="AAPL" />);

    await waitFor(() => {
      expect(
        screen.getByText(/No stored trades found for AAPL/)
      ).toBeInTheDocument();
    });
  });

  it("surfaces an error message when the fetch fails", async () => {
    getBarsSpy.mockRejectedValueOnce(new Error("boom"));

    render(<HistoricalChartCard symbol="AAPL" />);

    await waitFor(() => {
      expect(screen.getByRole("alert")).toHaveTextContent(/boom/);
    });
  });

  it("synchronizes candlestick pointer and keyboard inspection with values and proof", async () => {
    const user = userEvent.setup();
    getBarsSpy.mockResolvedValueOnce(response([
      { ...bar("2024-06-03T14:30:00Z", 100, 101, 99.5, 100.5, 1000), source: "Polygon", isAdjusted: false },
      bar("2024-06-03T14:35:00Z", 100.5, 102, 100.4, 101.7, 800)
    ]));

    render(<HistoricalChartCard symbol="AAPL" />);

    const chart = await screen.findByRole("group", { name: /AAPL 1D candlestick chart/i });
    const [first, second] = within(chart).getAllByRole("button", { name: /AAPL historical bar/ });
    const table = screen.getByRole("table", { name: /AAPL 1D candlestick chart.*chart data/ });
    const proof = screen.getByRole("link", { name: "Open stored bars for this date" });
    expect(proof).toHaveAttribute("href", expect.stringContaining("from=2024-06-03&to=2024-06-03"));

    await user.hover(first);
    const hovered = table.textContent;
    expect(within(table).getByRole("row", { name: /Close 100.5/ })).toBeInTheDocument();
    expect(screen.getByText(/Polygon. Unadjusted prices/)).toBeInTheDocument();

    await user.click(second);
    expect(within(table).getByRole("row", { name: /Close 101.7/ })).toBeInTheDocument();
    await user.keyboard("{ArrowLeft}");
    expect(first).toHaveFocus();
    expect(table.textContent).toBe(hovered);
    expect(screen.getByTestId("historical-chart-crosshair")).toBeInTheDocument();

    await user.keyboard("{End}");
    expect(within(table).getByRole("row", { name: /Window low 99.5/ })).toBeInTheDocument();
  });

  it("renders an SMA legend entry when enough bars are loaded", async () => {
    const bars = Array.from({ length: 22 }, (_, i) =>
      bar(
        new Date(2024, 5, 3, 14, 30 + i).toISOString(),
        100 + i,
        102 + i,
        99 + i,
        101 + i,
        1000 + i
      )
    );
    getBarsSpy.mockResolvedValueOnce(response(bars));

    render(<HistoricalChartCard symbol="AAPL" />);

    await waitFor(() => {
      expect(screen.getByRole("rowheader", { name: "Open" })).toBeInTheDocument();
    });

    expect(within(screen.getByRole("list", { name: "Indicator overlays" })).getByText("SMA 20")).toBeInTheDocument();
    expect(screen.getByTestId("historical-chart-sma-20")).toBeInTheDocument();
    const inspector = screen.getByRole("region", { name: /AAPL 1D candlestick chart.*inspector/ });
    expect(within(inspector).getByRole("row", { name: /SMA 20 112.5 .*Mean of the last 20 bar closes/ })).toBeInTheDocument();
    expect(within(inspector).getByRole("link", { name: "Open indicator input bars" })).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /Toggle simple moving average overlays/ }));
    expect(within(inspector).queryByRole("rowheader", { name: "SMA 20" })).toBeNull();
    expect(within(inspector).getByRole("link", { name: "Open stored bars for this date" })).toBeInTheDocument();
  });

  it("discloses failed sources and withholds partial prices until a complete retry", async () => {
    const bars = [bar("2024-06-03T14:30:00Z", 100, 101, 99, 100, 1000)];
    getBarsSpy.mockResolvedValueOnce({
      ...response(bars), success: false, isPartial: true,
      message: "Historical query incomplete: 1 of 2 file(s) failed.",
      fileFailures: [{ sourceFile: "AAPL/2024-06-03.jsonl.gz", error: "Invalid gzip" }]
    }).mockResolvedValueOnce(response(bars));
    const user = userEvent.setup();
    render(<HistoricalChartCard symbol="AAPL" />);

    expect(await screen.findByText("Historical query incomplete")).toBeVisible();
    expect(screen.getByRole("alert")).toHaveTextContent("AAPL/2024-06-03.jsonl.gz");
    expect(screen.queryByLabelText(/AAPL 1D candlestick chart/i)).not.toBeInTheDocument();
    expect(screen.queryByText("Open")).not.toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: /Retry loading/ }));
    expect(await screen.findByRole("rowheader", { name: "Open" })).toBeVisible();
    expect(screen.queryByText("Historical query incomplete")).not.toBeInTheDocument();
  });

  it("keeps a failed all-file query distinct from an empty successful query", async () => {
    getBarsSpy.mockResolvedValueOnce({ ...response([]), success: false, message: "All source files failed." });
    render(<HistoricalChartCard symbol="AAPL" />);
    expect(await screen.findByText("Historical query incomplete")).toBeVisible();
    expect(screen.getByRole("alert")).toHaveTextContent("All source files failed.");
    expect(screen.queryByText("No stored bars")).not.toBeInTheDocument();
  });

  it("discloses an incomplete comparison without drawing its recovered series", async () => {
    const bars = [bar("2024-06-03T14:30:00Z", 100, 101, 99, 100, 1000)];
    getBarsSpy.mockImplementation(async (symbol) => symbol === "MSFT" ? {
      ...response(bars), success: false, isPartial: true,
      fileFailures: [{ sourceFile: "MSFT/trades.jsonl.gz", error: "Invalid gzip" }]
    } : response(bars));
    const user = userEvent.setup();
    render(<HistoricalChartCard symbol="AAPL" />);
    await screen.findByRole("rowheader", { name: "Open" });
    await user.type(screen.getByPlaceholderText(/Compare with/i), "MSFT{Enter}");
    expect(await screen.findByText("Historical comparison incomplete")).toBeVisible();
    expect(screen.getByRole("alert")).toHaveTextContent("MSFT/trades.jsonl.gz");
    expect(screen.queryByLabelText(/MSFT.*comparison series/i)).not.toBeInTheDocument();
  });

  it("compares multiple symbols, fetches each, and renders normalized series with a legend", async () => {
    const aaplBars = [
      bar("2024-06-03T14:30:00Z", 100, 101, 99.5, 100, 1000),
      bar("2024-06-03T14:35:00Z", 100, 102, 99, 110, 800),
      bar("2024-06-03T14:40:00Z", 110, 112, 108, 115, 900)
    ];
    const msftBars = [
      bar("2024-06-03T14:30:00Z", 200, 201, 199, 200, 1000),
      bar("2024-06-03T14:35:00Z", 200, 202, 199, 220, 800),
      bar("2024-06-03T14:40:00Z", 220, 222, 218, 240, 900)
    ];

    getBarsSpy.mockImplementation(async (symbol: string) => {
      if (symbol === "MSFT") return response(msftBars);
      return response(aaplBars);
    });

    const user = userEvent.setup();
    render(<HistoricalChartCard symbol="AAPL" />);

    await waitFor(() => expect(getBarsSpy).toHaveBeenCalled());
    expect(screen.queryByTestId("historical-chart-compare-legend")).toBeNull();

    const compareInput = screen.getByPlaceholderText(/Compare with/i);
    await user.type(compareInput, "msft");
    await user.click(screen.getByTestId("historical-chart-compare-submit"));

    await waitFor(() =>
      expect(getBarsSpy.mock.calls.some(([s]) => s === "MSFT")).toBe(true)
    );

    const legend = await screen.findByTestId("historical-chart-compare-legend");
    expect(legend).toBeInTheDocument();
    expect(screen.getByTestId("historical-chart-compare-chip-MSFT")).toBeInTheDocument();
    // MSFT compared series should be drawn
    await waitFor(() =>
      expect(screen.getByTestId("historical-chart-compare-series-MSFT")).toBeInTheDocument()
    );

    // Remove MSFT via chip remove button — compare mode should turn off
    await user.click(screen.getByTestId("historical-chart-compare-chip-MSFT-remove"));
    await waitFor(() =>
      expect(screen.queryByTestId("historical-chart-compare-legend")).toBeNull()
    );
  });

  it("rejects duplicate and base-symbol compare entries with an inline error", async () => {
    getBarsSpy.mockResolvedValue(response([
      bar("2024-06-03T14:30:00Z", 100, 101, 99, 100, 1000)
    ]));

    const user = userEvent.setup();
    render(<HistoricalChartCard symbol="AAPL" />);
    await waitFor(() => expect(getBarsSpy).toHaveBeenCalled());

    const duplicateInput = screen.getByPlaceholderText(/Compare with/i);
    await user.type(duplicateInput, "AAPL");
    await user.click(screen.getByTestId("historical-chart-compare-submit"));

    const alert = await screen.findByTestId("historical-chart-compare-feedback");
    expect(alert).toHaveTextContent(/base symbol/i);
    expect(alert).toHaveAttribute("role", "alert");
    expect(duplicateInput).toHaveAttribute("aria-invalid", "true");
    expect(duplicateInput).toHaveAttribute("aria-errormessage", "historical-chart-compare-feedback");
    expect(duplicateInput).toHaveAttribute("aria-describedby", "historical-chart-compare-feedback");
  });

  it("links compare helper state to the input before validation errors", async () => {
    render(<HistoricalChartCard symbol="AAPL" />);
    await waitFor(() => expect(getBarsSpy).toHaveBeenCalled());

    const helperInput = screen.getByPlaceholderText(/Compare with/i);
    const feedback = screen.getByTestId("historical-chart-compare-feedback");

    expect(helperInput).not.toHaveAttribute("aria-invalid");
    expect(helperInput).not.toHaveAttribute("aria-errormessage");
    expect(helperInput).toHaveAttribute("aria-describedby", "historical-chart-compare-feedback");
    expect(feedback).not.toHaveAttribute("role");
    expect(feedback).not.toHaveAttribute("aria-live");
    expect(feedback).toHaveClass("sr-only");
    expect(feedback).toHaveTextContent("0 of 3 comparison symbols active.");
  });
});
