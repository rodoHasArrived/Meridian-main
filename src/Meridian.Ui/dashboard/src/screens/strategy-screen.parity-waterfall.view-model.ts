/**
 * Cash gap between a run's fills and its parent backtest's, after every charge, split by cause.
 * Every figure is backtest less observed cash: positive is a cost to the observed run.
 */
export interface ParityGapComponents {
  price: number; timing: number;
  /** Null when either side keeps its modelled slippage inside its fill prices; price and timing then include it. */
  slippage?: number | null;
  commissionAndFees: number; quantity: number; missedFills: number; extraFills: number;
}
export interface ParityGapAttribution {
  status: "unassessed" | "attributed" | "partial" | string; detail: string;
  observedSource?: "execution-journal" | "run-fill" | string | null;
  from?: string | null; to?: string | null;
  backtestNetCash?: number | null; observedNetCash?: number | null; totalGap?: number | null;
  components?: ParityGapComponents | null;
  /** Slippage the run paid as separate cash; null when any fill does not report it. */
  observedExplicitSlippage?: number | null;
  backtestTradedValue?: number;
  matched?: number; missed?: number; extra?: number; quantityDifferences?: number; delayed?: number;
  /** Each group's gap with its own split by cause; older hosts send no components. */
  buckets?: Array<{ bucket: string; orders: number; gap: number; components?: ParityGapComponents | null }> | null;
  symbols?: Array<{ symbol: string; gap: number; matched: number; missed: number; extra: number; quantityDifferences: number }> | null;
  unknownComponents?: string[] | null;
  /** Symbols whose net quantity differs between the runs: their missed, extra and quantity cash is matched by unmarked holdings. */
  positionDifferences?: string[] | null;
  /** Symbols left out of every figure because a fill in them moved no notional (variation margin). */
  excludedSymbols?: string[] | null;
}
export interface ParityBandedVerdict {
  status: "within-tolerance" | "outside-tolerance" | "unassessed" | string; detail: string;
  bands: { absoluteGapTolerance: number; relativeGapToleranceBasisPoints: number; timingToleranceSeconds: number; maxUnmatchedFills: number; maxQuantityDifferences: number };
  totalGap?: number | null; allowedGap?: number | null;
}

export type ParityWaterfallKind = "cost" | "saving" | "zero" | "total" | "in-price";
export interface ParityWaterfallStep {
  key: string; label: string;
  /** Null for slippage the backtest keeps inside its prices. */
  amount: number | null;
  /** Running gap before and after this step, in the same money as `amount`. */
  start: number; end: number;
  kind: ParityWaterfallKind;
}
export interface ParityWaterfall { steps: ParityWaterfallStep[]; low: number; high: number }

const STEPS: Array<{ key: keyof ParityGapComponents; label: string }> = [
  { key: "price", label: "Price" },
  { key: "slippage", label: "Slippage" },
  { key: "commissionAndFees", label: "Commission and fees" },
  { key: "timing", label: "Timing" },
  { key: "missedFills", label: "Missed fills" },
  { key: "extraFills", label: "Extra fills" },
  { key: "quantity", label: "Quantity differences" }
];

/** Steps from no gap through each cause to the total; null when the gap was not attributed. */
export function buildParityCostWaterfall(gap: ParityGapAttribution | null | undefined): ParityWaterfall | null {
  const components = gap?.components;
  if (!gap || gap.status === "unassessed" || !components || gap.totalGap == null) return null;
  const steps: ParityWaterfallStep[] = [];
  let running = 0;
  for (const { key, label } of STEPS) {
    const value = components[key];
    if (value == null) {
      steps.push({ key, label, amount: null, start: running, end: running, kind: "in-price" });
      continue;
    }
    steps.push({ key, label, amount: value, start: running, end: running + value, kind: value > 0 ? "cost" : value < 0 ? "saving" : "zero" });
    running += value;
  }
  // The total is the server's exact figure; the running sum of rounded parts can differ by a cent.
  steps.push({ key: "total", label: "Gap to the backtest", amount: gap.totalGap, start: 0, end: gap.totalGap, kind: "total" });
  const points = steps.flatMap((step) => [step.start, step.end]);
  return { steps, low: Math.min(0, ...points), high: Math.max(0, ...points) };
}

/** Horizontal position of a running value as a percentage of the plotted span. */
export function waterfallPercent(value: number, waterfall: ParityWaterfall): number {
  const span = waterfall.high - waterfall.low;
  return span === 0 ? 0 : ((value - waterfall.low) / span) * 100;
}
