// Pure logic for the backtest's "how far to trust it" sections: the significance of the closed
// trades' average return, the result by calendar year and the trades by regime. Nothing here
// touches React, the DOM or the network.
import type { ChartAccessibleData } from "@/components/charts/chart-a11y";
import { formatCount, formatDecimal, formatRatioAsPercent, pluralizeCount } from "@/lib/format";
import type { StrategyBuilderPeriodResult, StrategyBuilderRegimeResult, StrategyBuilderTradeSignificance } from "@/types";
import type { SignedBarsModel } from "@/screens/strategy-builder-charts.view-model";
import { formatShare, formatTradeReturn, type BacktestTile } from "@/screens/strategy-builder-screen.view-model";

function isFiniteNumber(value: number | null | undefined): value is number {
  return typeof value === "number" && Number.isFinite(value);
}

const signedAmount = (value: number | null | undefined) => formatDecimal(value, 2, { signed: true });
const toneOf = (value: number | null | undefined): BacktestTile["tone"] => (!isFiniteNumber(value) || value === 0 ? "neutral" : value > 0 ? "success" : "danger");

// --- Trade significance ---

/** A mean trade return to three decimals of a percent: intervals are often narrower than 0.01%. */
export function formatMeanReturn(value: number | null | undefined): string {
  return formatRatioAsPercent(value, { signed: true, minimumFractionDigits: 2, maximumFractionDigits: 3 });
}

export interface TrustInterval {
  low: number;
  high: number;
  mean: number;
  /** Where the 95% interval lies against zero. */
  position: "above" | "below" | "straddles";
  description: string;
  accessibleData: ChartAccessibleData;
}

export interface TradeTrustModel {
  /** The service's one-sentence reading of the figures. */
  verdict: string;
  tiles: BacktestTile[];
  /** Null when the service gave no interval (too few trades to estimate one). */
  interval: TrustInterval | null;
}

/** Null when the response carries no significance (a service that predates it, or no trade rules). */
export function buildTradeTrust(significance: StrategyBuilderTradeSignificance | null | undefined): TradeTrustModel | null {
  if (!significance) return null;
  const { meanReturn, meanReturnLow, meanReturnHigh } = significance;
  const hasInterval = isFiniteNumber(meanReturn) && isFiniteNumber(meanReturnLow) && isFiniteNumber(meanReturnHigh);
  const intervalText = isFiniteNumber(meanReturnLow) && isFiniteNumber(meanReturnHigh)
    ? `${formatMeanReturn(meanReturnLow)} to ${formatMeanReturn(meanReturnHigh)}`
    : formatMeanReturn(null);

  let interval: TrustInterval | null = null;
  if (hasInterval) {
    const low = Math.min(meanReturnLow, meanReturnHigh);
    const high = Math.max(meanReturnLow, meanReturnHigh);
    const position = low > 0 ? "above" : high < 0 ? "below" : "straddles";
    interval = {
      low,
      high,
      mean: meanReturn,
      position,
      description: `The mean return per closed trade is ${formatMeanReturn(meanReturn)}; its 95% interval runs from ${formatMeanReturn(low)} to ${formatMeanReturn(high)}, which ${
        position === "above" ? "lies wholly above zero" : position === "below" ? "lies wholly below zero" : "includes zero"
      }.`,
      accessibleData: {
        caption: "Mean return per closed trade with its 95% interval",
        columns: ["Figure", "Return on notional"],
        rows: [["Low end", formatMeanReturn(low)], ["Mean", formatMeanReturn(meanReturn)], ["High end", formatMeanReturn(high)]]
      }
    };
  }

  return {
    verdict: significance.verdict?.trim() ?? "",
    interval,
    tiles: [
      { id: "mean-return", label: "Mean return per trade", value: formatMeanReturn(meanReturn), tone: toneOf(meanReturn) },
      { id: "interval", label: "95% interval", value: intervalText, tone: interval ? (interval.position === "above" ? "success" : interval.position === "below" ? "danger" : "neutral") : "neutral" },
      { id: "t-statistic", label: "t-statistic", value: formatDecimal(significance.tStatistic, 2, { signed: true }), tone: "neutral" },
      { id: "share-positive", label: "Resamples above zero", value: formatShare(significance.shareOfResamplesPositive), tone: "neutral" },
      { id: "closed-trades", label: "Closed trades", value: formatCount(significance.closedTrades), tone: "neutral" }
    ]
  };
}

// --- By year ---

export interface YearlyRow {
  id: string;
  year: number;
  netPnl: number;
  baselineNetPnl: number | null;
  ruleContribution: number | null;
  closedTrades: number;
  wins: number;
  tradePnl: number;
}

/** Oldest year first. */
export function buildYearlyRows(yearly: readonly StrategyBuilderPeriodResult[] | null | undefined): YearlyRow[] {
  return [...(yearly ?? [])]
    .sort((left, right) => left.year - right.year)
    .map((entry) => ({
      id: `year-${entry.year}`,
      year: entry.year,
      netPnl: entry.netPnl,
      baselineNetPnl: entry.baselineNetPnl ?? null,
      ruleContribution: entry.ruleContribution ?? null,
      closedTrades: entry.closedTrades,
      wins: entry.wins,
      tradePnl: entry.tradePnl
    }));
}

export interface YearlyBarsModel extends SignedBarsModel {
  /** What the bars measure: rule contribution, or net P&L when the run had no baseline. */
  measure: "ruleContribution" | "netPnl";
}

/** One bar per year: what the rules added or cost; net P&L when no year has a baseline. Null with no years. */
export function buildYearlyBars(rows: readonly YearlyRow[]): YearlyBarsModel | null {
  if (rows.length === 0) return null;
  const measure = rows.some((row) => row.ruleContribution !== null) ? "ruleContribution" : "netPnl";
  const read = (row: YearlyRow) => (measure === "ruleContribution" ? row.ruleContribution : row.netPnl);
  const title = measure === "ruleContribution" ? "Rule contribution" : "Net P&L";
  const gains = rows.filter((row) => {
    const value = read(row);
    return value !== null && value > 0;
  }).length;
  const scored = rows.filter((row) => read(row) !== null).length;
  return {
    measure,
    rows: rows.map((row) => ({ id: row.id, label: String(row.year), values: [read(row)], valueLabels: [signedAmount(read(row))] })),
    description: `${title} was positive in ${gains} of ${pluralizeCount(scored, "year")}: ${rows.map((row) => `${row.year} ${signedAmount(read(row))}`).join("; ")}.`,
    accessibleData: {
      caption: `${title} by year`,
      columns: ["Year", title],
      rows: rows.map((row) => [String(row.year), signedAmount(read(row))])
    }
  };
}

// --- By regime ---

export interface RegimeRow {
  id: string;
  label: string;
  closedTrades: number;
  wins: number;
  /** Fraction of the regime's closed trades that gained; null with none. */
  winRate: number | null;
  tradePnl: number;
  averageReturn: number | null;
}

/** Null when the run was not asked to split trades (`regimes` absent or null); the service's order is kept. */
export function buildRegimeRows(regimes: readonly StrategyBuilderRegimeResult[] | null | undefined): RegimeRow[] | null {
  if (!Array.isArray(regimes)) return null;
  return regimes.map((entry, index) => ({
    id: `regime-${index}`,
    label: entry.label || "Unnamed regime",
    closedTrades: entry.closedTrades,
    wins: entry.wins,
    winRate: entry.closedTrades > 0 ? entry.wins / entry.closedTrades : null,
    tradePnl: entry.tradePnl,
    averageReturn: entry.averageReturn ?? null
  }));
}

/** Trade P&L per regime. Null when there is nothing to draw. */
export function buildRegimeBars(rows: readonly RegimeRow[] | null): SignedBarsModel | null {
  if (!rows || rows.length === 0) return null;
  return {
    rows: rows.map((row) => ({ id: row.id, label: row.label, values: [row.tradePnl], valueLabels: [signedAmount(row.tradePnl)] })),
    description: rows
      .map((row) => `${row.label}: ${signedAmount(row.tradePnl)} over ${pluralizeCount(row.closedTrades, "closed trade")}, average return ${formatTradeReturn(row.averageReturn)}`)
      .join("; ") + ".",
    accessibleData: {
      caption: "Trade P&L by regime",
      columns: ["Regime", "Closed trades", "Trade P&L"],
      rows: rows.map((row) => [row.label, formatCount(row.closedTrades), signedAmount(row.tradePnl)])
    }
  };
}
