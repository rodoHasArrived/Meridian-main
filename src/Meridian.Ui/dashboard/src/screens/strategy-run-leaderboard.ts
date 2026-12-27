import type { StrategyRunRecord } from "@/types";
import { compareExactDecimals, strategyPerformance } from "@/lib/strategy-performance";

export interface RunLeaderboardRow {
  id: string;
  strategyName: string;
  sharpe: string | null;
  sharpeText: string;
  sharpeMethodology: string | null;
  pnlText: string;
  returnText: string;
  maxDrawdown: number | null;
  trendValues: number[] | null;
  href: string;
}

export interface RunLeaderboardModel {
  ranked: RunLeaderboardRow[];
  unranked: RunLeaderboardRow[];
  mixedMethods: boolean;
}

/** Only rank comparable retained ratios. Stable sorting preserves the library's order for ties. */
export function buildRunLeaderboard(runs: readonly StrategyRunRecord[], limit = 5): RunLeaderboardModel {
  const rows = runs.map((run): RunLeaderboardRow => {
    const values = run.trendValues ?? [];
    const performance = strategyPerformance(run);
    return {
      id: run.id,
      strategyName: run.strategyName,
      sharpe: performance.sharpeExact,
      sharpeText: performance.sharpe,
      sharpeMethodology: performance.sharpeMethodology,
      pnlText: performance.pnl,
      returnText: performance.totalReturn,
      maxDrawdown: Number.isFinite(run.maxDrawdown) ? run.maxDrawdown ?? null : null,
      trendValues: values.length >= 2 && values.every(Number.isFinite) ? values : null,
      href: `/strategy/promotions?runId=${encodeURIComponent(run.id)}`
    };
  });
  const candidates = rows.filter((row): row is RunLeaderboardRow & { sharpe: string } => row.sharpe !== null);
  const mixedMethods = new Set(candidates.map((row) => row.sharpeMethodology)).size > 1;
  if (mixedMethods) return { ranked: [], unranked: rows, mixedMethods };
  const ranked = candidates.sort((a, b) => compareExactDecimals(b.sharpe, a.sharpe)).slice(0, limit);
  return { ranked, unranked: rows.filter((row) => row.sharpe === null), mixedMethods };
}
