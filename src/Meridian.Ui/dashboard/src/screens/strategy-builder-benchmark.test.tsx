import { render, screen, within } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import type { BenchmarkRelativeMetrics, StrategyDefinition } from "@/types";
import { BenchmarkComparison } from "@/screens/strategy-builder-benchmark";
import { buildBenchmarkReading } from "@/screens/strategy-builder-benchmark.view-model";
import { buildBacktestRequest, createBacktestForm, studyBacktestForm } from "@/screens/strategy-builder-screen.view-model";

const measured: BenchmarkRelativeMetrics = {
  benchmarkSymbol: "SPY",
  status: "Available",
  unavailableReason: null,
  alignedObservations: 251,
  minimumObservations: 20,
  periodsPerYear: 252,
  alphaRiskFreeRate: 0.02,
  firstAlignedDate: "2024-01-02",
  lastAlignedDate: "2024-12-31",
  priceBasis: "Raw",
  priceTreatment: "RawWithRunActions",
  beta: 0.83,
  annualizedAlpha: 0.0412,
  correlation: 0.91,
  annualizedTrackingError: 0.052,
  informationRatio: 0.74,
  activeReturn: 0.038,
  strategyAlignedReturn: 0.21,
  benchmarkTotalReturn: 0.172,
  benchmarkMaxDrawdown: 0.085
};

const unmeasured: BenchmarkRelativeMetrics = {
  ...measured,
  status: "Unavailable",
  unavailableReason: "No stored daily bars for SPY in the run's window.",
  alignedObservations: 0,
  firstAlignedDate: null,
  lastAlignedDate: null,
  beta: null, annualizedAlpha: null, correlation: null, annualizedTrackingError: null, informationRatio: null,
  activeReturn: null, strategyAlignedReturn: null, benchmarkTotalReturn: null, benchmarkMaxDrawdown: null
};

const definition = { series: [] } as unknown as StrategyDefinition;
const dated = { ...createBacktestForm(), from: "2024-01-02", to: "2024-12-31" };

describe("benchmark reading", () => {
  it("is absent when the run named no benchmark", () => {
    expect(buildBenchmarkReading(null)).toBeNull();
    expect(buildBenchmarkReading(undefined)).toBeNull();
  });

  it("shows every benchmark-relative figure the service measured", () => {
    const reading = buildBenchmarkReading(measured)!;

    expect(reading.available).toBe(true);
    expect(Object.fromEntries(reading.tiles.map((tile) => [tile.id, tile.value]))).toMatchObject({
      "active-return": "+3.80%",
      "benchmark-return": "+17.20%",
      "benchmark-drawdown": "8.50%",
      beta: "0.83",
      alpha: "+4.12%",
      correlation: "0.91",
      "tracking-error": "5.20%",
      "information-ratio": "0.74",
      observations: "251"
    });
    expect(reading.tiles.find((tile) => tile.id === "active-return")!.tone).toBe("success");
    expect(reading.basis).toContain("251 paired daily returns over 2024-01-02 to 2024-12-31");
    expect(reading.basis).toContain("total return");
    expect(reading.basis).toContain("risk-free rate of 2.00%");
  });

  it("shows the reason, and no figure, when the benchmark could not be measured", () => {
    const reading = buildBenchmarkReading(unmeasured)!;

    expect(reading.available).toBe(false);
    expect(reading.tiles).toEqual([]);
    expect(reading.unavailableReason).toBe("No stored daily bars for SPY in the run's window.");
    expect(reading.basis).toContain("no shared dates");
  });

  it("renders the tiles, or the unavailable reason", () => {
    const { rerender } = render(<BenchmarkComparison metrics={measured} />);
    const region = screen.getByRole("region", { name: "Benchmark comparison" });
    expect(within(region).getByText("Against SPY")).toBeVisible();
    expect(within(region).getByLabelText("Beta: 0.83")).toBeVisible();

    rerender(<BenchmarkComparison metrics={unmeasured} />);
    expect(screen.getByText("SPY could not be measured against this run")).toBeVisible();
    expect(screen.getByText("No stored daily bars for SPY in the run's window.")).toBeVisible();
    expect(screen.queryByLabelText(/Beta:/)).not.toBeInTheDocument();

    rerender(<BenchmarkComparison metrics={null} />);
    expect(screen.queryByRole("region", { name: "Benchmark comparison" })).not.toBeInTheDocument();
  });
});

describe("benchmark in the backtest request", () => {
  it("sends the symbol upper-cased, and nothing when blank", () => {
    const sent = buildBacktestRequest(definition, { ...dated, benchmarkSymbol: " spy " });
    const blank = buildBacktestRequest(definition, { ...dated, benchmarkSymbol: "  " });

    expect(sent.ok === true && sent.request.benchmarkSymbol).toBe("SPY");
    expect(blank.ok).toBe(true);
    expect(blank.ok === true && "benchmarkSymbol" in blank.request).toBe(false);
  });

  it.each(["1SPY", "../ESCAPE", "SPY/QQQ", "A..B", "A".repeat(33)])("refuses %s as a benchmark", (symbol) => {
    const result = buildBacktestRequest(definition, { ...dated, benchmarkSymbol: symbol });

    expect(result.ok).toBe(false);
    expect(result.ok === false && result.errors.benchmarkSymbol).toMatch(/starting with a letter/);
  });

  it("is left out of the settings a study runs on, valid or not", () => {
    const valid = buildBacktestRequest(definition, studyBacktestForm({ ...dated, benchmarkSymbol: "SPY" }));
    const invalid = buildBacktestRequest(definition, studyBacktestForm({ ...dated, benchmarkSymbol: "../ESCAPE" }));

    expect(valid.ok === true && "benchmarkSymbol" in valid.request).toBe(false);
    expect(invalid.ok).toBe(true);
    expect(JSON.stringify(studyBacktestForm({ ...dated, benchmarkSymbol: "SPY" }))).toBe(JSON.stringify(studyBacktestForm(dated)));
  });
});
