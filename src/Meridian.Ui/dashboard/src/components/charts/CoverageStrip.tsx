// Meridian coverage strip — one compact row of cells per subject over time, each cell shaded by
// how much of its period was covered (days with a bar out of trading days). Cells are whatever
// period the caller aggregated to (a day, a month). Draws at its measured pixel size; give the
// wrapper the height from `coverageStripHeight`.
import { AXIS_LABEL_STYLE } from "./axis-ticks";
import { ChartSvg, type ChartA11yProps } from "./chart-a11y";
import { useChartSize } from "./use-chart-size";

export interface CoverageStripCell {
  /** Names the period in the hover text, e.g. "Mar 2014". */
  label: string;
  covered: number;
  /** Zero means the period has nothing to cover. */
  total: number;
}

export interface CoverageStripRow {
  id: string;
  label: string;
  cells: readonly CoverageStripCell[];
}

export interface CoverageStripTick {
  /** Cell position the label sits at. */
  index: number;
  label: string;
}

export type CoverageLevel = "full" | "most" | "some" | "none" | "empty";

export interface CoverageStripProps extends ChartA11yProps {
  rows: readonly CoverageStripRow[];
  ticks?: readonly CoverageStripTick[];
  /** Legend text per level; a level is listed only when some cell has it. */
  legend?: Partial<Record<CoverageLevel, string>>;
  /** What one unit of `covered` is, for hover text. @default "days" */
  unit?: string;
}

const PLOT = "var(--chart-plot, #F8F7F3)";
const AXIS = "var(--chart-axis, #606870)";

const LEVEL_STYLE: Record<CoverageLevel, { fill: string; opacity: number }> = {
  full: { fill: "var(--chart-equity, #2E7655)", opacity: 0.8 },
  most: { fill: "var(--chart-warning, #986717)", opacity: 0.45 },
  some: { fill: "var(--chart-warning, #986717)", opacity: 1 },
  none: { fill: "var(--chart-drawdown, #B54B42)", opacity: 1 },
  empty: { fill: "var(--chart-grid, #E2DED5)", opacity: 0.6 }
};

const DEFAULT_LEGEND: Record<CoverageLevel, string> = {
  full: "Fully covered",
  most: "90% or more covered",
  some: "Under 90% covered",
  none: "Not covered",
  empty: "Nothing to cover"
};

const LEVELS: readonly CoverageLevel[] = ["full", "most", "some", "none", "empty"];
const ROW = 18;
const ROW_GAP = 8;
const AXIS_H = 24;
const EDGE = 6;

/** `most` is at least 90% covered; `empty` is a period with nothing to cover. */
export function coverageLevel(covered: number, total: number): CoverageLevel {
  if (!(total > 0)) return "empty";
  if (covered >= total) return "full";
  if (covered <= 0) return "none";
  return covered / total >= 0.9 ? "most" : "some";
}

/** Pixel height that draws every row at its natural size (legend not included). */
export function coverageStripHeight(rowCount: number, withAxis = true): number {
  return EDGE * 2 + Math.max(1, rowCount) * (ROW + ROW_GAP) - ROW_GAP + (withAxis ? AXIS_H : 0);
}

export function CoverageStrip({
  rows,
  ticks = [],
  legend = {},
  unit = "days",
  ariaLabel = "Coverage over time",
  ariaDescription,
  accessibleData
}: CoverageStripProps) {
  const [plotRef, size] = useChartSize({ width: 960, height: coverageStripHeight(rows.length, ticks.length > 0) });
  const W = size.width;
  const H = size.height;
  const labelW = Math.min(150, Math.round(W * 0.22));
  const plotL = labelW;
  const plotR = W - 8;
  const cellCount = Math.max(1, ...rows.map((row) => row.cells.length));
  const cellW = (plotR - plotL) / cellCount;
  const gap = cellW >= 5 ? 1 : 0;
  const present = new Set<CoverageLevel>();
  for (const row of rows) {
    for (const cell of row.cells) present.add(coverageLevel(cell.covered, cell.total));
  }
  const maxChars = Math.max(4, Math.floor((labelW - 10) / 6.8));
  const legendText = { fontFamily: AXIS_LABEL_STYLE.fontFamily, fontSize: 12, color: "var(--text-secondary, #535C65)" };

  return (
    <div style={{ display: "flex", flexDirection: "column", height: "100%" }}>
      <div style={{ display: "flex", gap: 16, padding: "0 8px 6px", flexWrap: "wrap" }}>
        {LEVELS.filter((level) => present.has(level)).map((level) => (
          <span key={level} data-coverage-legend={level} style={{ display: "inline-flex", alignItems: "center", gap: 6, ...legendText }}>
            <span style={{ width: 12, height: 10, background: LEVEL_STYLE[level].fill, opacity: LEVEL_STYLE[level].opacity }} />
            {legend[level] ?? DEFAULT_LEGEND[level]}
          </span>
        ))}
      </div>
      <div ref={plotRef} style={{ flex: 1, minHeight: 0 }}>
        <ChartSvg viewBox={`0 0 ${W} ${H}`} style={{ width: "100%", height: "100%", display: "block" }}
          ariaLabel={ariaLabel} ariaDescription={ariaDescription} accessibleData={accessibleData}>
          <rect x="0" y="0" width={W} height={H} fill={PLOT} />
          {rows.map((row, r) => {
            const top = EDGE + r * (ROW + ROW_GAP);
            return (
              <g key={row.id} data-coverage-row={row.id}>
                <text x={4} y={top + ROW - 5} fill={AXIS} style={AXIS_LABEL_STYLE}>
                  <title>{row.label}</title>
                  {row.label.length > maxChars ? `${row.label.slice(0, maxChars - 1)}…` : row.label}
                </text>
                {row.cells.map((cell, c) => {
                  const level = coverageLevel(cell.covered, cell.total);
                  return (
                    <rect key={c} x={plotL + c * cellW} y={top} width={Math.max(0.5, cellW - gap)} height={ROW} data-coverage-level={level}
                      fill={LEVEL_STYLE[level].fill} opacity={LEVEL_STYLE[level].opacity}>
                      <title>{cell.total > 0 ? `${row.label}, ${cell.label}: ${cell.covered} of ${cell.total} ${unit}` : `${row.label}, ${cell.label}: nothing to cover`}</title>
                    </rect>
                  );
                })}
              </g>
            );
          })}
          {ticks.map((tick, k) => (
            <text key={k} x={plotL + tick.index * cellW} y={H - 8} fill={AXIS} textAnchor="start" style={AXIS_LABEL_STYLE}>{tick.label}</text>
          ))}
        </ChartSvg>
      </div>
    </div>
  );
}

CoverageStrip.displayName = "CoverageStrip";
