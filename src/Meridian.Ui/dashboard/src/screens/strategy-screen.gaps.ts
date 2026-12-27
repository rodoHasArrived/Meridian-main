import type { RunComparisonOverlay, WindowPath } from "./strategy-screen.comparison.view-model";

/** Signed index-point difference at the largest absolute separation. Keep the first tie. */
export function widestObservedGap(path: WindowPath, baseline: WindowPath, days: string[]) {
  let widest: { index: number; gap: number } | null = null;
  for (const [index, day] of days.entries()) {
    const a = path.values[index]!;
    const b = baseline.values[index]!;
    if (a.observed !== day || b.observed !== day) continue;
    const gap = a.index - b.index;
    if (widest === null || Math.abs(gap) > Math.abs(widest.gap)) widest = { index, gap };
  }
  return widest;
}

/** Derive both plots and their table alternatives from the same aligned observations. */
export function relativePlots(overlay: RunComparisonOverlay, baseline: WindowPath) {
  function plot(field: "index" | "drawdown", units: string) {
    const entries = overlay.equity.map((entry, j) => ({
      ...entry,
      points: overlay.plotted.map(i => overlay.paths[j]!.values[i]![field] - baseline.values[i]![field])
    }));
    const table = {
      caption: `${units} relative to ${baseline.label}, run minus baseline`,
      columns: ["Date", ...entries.map(entry => entry.label)],
      rows: overlay.plotted.map((i, slot) => {
        const day = overlay.days[i]!;
        const baseDate = baseline.values[i]!.observed;
        return [day, ...entries.map((entry, j) => {
          const source = overlay.paths[j]!.values[i]!.observed;
          return [String(entry.points[slot]), source !== day && `run carried from ${source}`,
            baseDate !== day && `baseline carried from ${baseDate}`].filter(Boolean).join(" · ");
        })];
      })
    };
    return { entries, table };
  }
  const equity = plot("index", "Index points");
  const loss = plot("drawdown", "Drawdown percentage points");
  return { equity: equity.entries, drawdown: loss.entries, equityTable: equity.table, drawdownTable: loss.table };
}
