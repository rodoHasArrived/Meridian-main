// The backtest measured against its benchmark symbol, in words and tiles. Every figure is the
// service's; nothing is computed here, and an unmeasured benchmark shows its reason, never a number.
import { formatCount, formatDecimal, formatRatioAsPercent } from "@/lib/format";
import type { BenchmarkRelativeMetrics } from "@/types";

export interface BenchmarkTile {
  id: string;
  label: string;
  value: string;
  tone: "neutral" | "success" | "danger";
}

export interface BenchmarkReading {
  symbol: string;
  available: boolean;
  title: string;
  /** The window, observations and pricing the figures rest on. */
  basis: string;
  unavailableReason: string | null;
  tiles: BenchmarkTile[];
}

const PRICE_TREATMENTS: Record<string, string> = {
  AdjustedBars: "the benchmark's bars back-adjusted as the run's were",
  RawWithRunActions: "the benchmark's raw closes restated with the run's splits and distributions (total return)",
  RawPriceOnly: "the benchmark's raw closes (price return), as the run applies no corporate actions"
};

const percent = (value: number | null | undefined, signed = false) =>
  formatRatioAsPercent(value, { signed, minimumFractionDigits: 2, maximumFractionDigits: 2 });

const tone = (value: number | null | undefined): BenchmarkTile["tone"] =>
  value == null || !Number.isFinite(value) || value === 0 ? "neutral" : value > 0 ? "success" : "danger";

/** Null when the run named no benchmark. */
export function buildBenchmarkReading(metrics: BenchmarkRelativeMetrics | null | undefined): BenchmarkReading | null {
  if (!metrics) return null;
  const symbol = metrics.benchmarkSymbol;
  const available = metrics.status === "Available";
  const window = metrics.firstAlignedDate && metrics.lastAlignedDate
    ? `${metrics.firstAlignedDate} to ${metrics.lastAlignedDate}`
    : "no shared dates";
  const treatment = metrics.priceTreatment ? PRICE_TREATMENTS[metrics.priceTreatment] ?? metrics.priceTreatment : null;
  const basis = [
    `${formatCount(metrics.alignedObservations)} paired daily returns over ${window}`,
    `at least ${formatCount(metrics.minimumObservations)} needed`,
    treatment ? `priced from ${treatment}` : null
  ].filter(Boolean).join("; ") + ".";

  if (!available) {
    return {
      symbol,
      available,
      title: `${symbol} could not be measured against this run`,
      basis,
      unavailableReason: metrics.unavailableReason?.trim() || "The service gave no reason.",
      tiles: []
    };
  }

  const alphaHurdle = metrics.alphaRiskFreeRate == null ? "" : ` Alpha is over a risk-free rate of ${percent(metrics.alphaRiskFreeRate)} a year.`;
  return {
    symbol,
    available,
    title: `Against ${symbol}`,
    basis: basis + alphaHurdle,
    unavailableReason: null,
    tiles: [
      { id: "active-return", label: "Active return", value: percent(metrics.activeReturn, true), tone: tone(metrics.activeReturn) },
      { id: "strategy-return", label: "Strategy return", value: percent(metrics.strategyAlignedReturn, true), tone: tone(metrics.strategyAlignedReturn) },
      { id: "benchmark-return", label: `${symbol} return`, value: percent(metrics.benchmarkTotalReturn, true), tone: tone(metrics.benchmarkTotalReturn) },
      { id: "benchmark-drawdown", label: `${symbol} max drawdown`, value: percent(metrics.benchmarkMaxDrawdown), tone: "neutral" },
      { id: "beta", label: "Beta", value: formatDecimal(metrics.beta, 2), tone: "neutral" },
      { id: "alpha", label: "Alpha (annualized)", value: percent(metrics.annualizedAlpha, true), tone: tone(metrics.annualizedAlpha) },
      { id: "correlation", label: "Correlation", value: formatDecimal(metrics.correlation, 2), tone: "neutral" },
      { id: "tracking-error", label: "Tracking error (annualized)", value: percent(metrics.annualizedTrackingError), tone: "neutral" },
      { id: "information-ratio", label: "Information ratio", value: formatDecimal(metrics.informationRatio, 2), tone: tone(metrics.informationRatio) },
      { id: "observations", label: "Aligned observations", value: formatCount(metrics.alignedObservations), tone: "neutral" }
    ]
  };
}
