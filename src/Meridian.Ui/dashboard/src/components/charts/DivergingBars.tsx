// Meridian diverging bars — horizontal bars around a zero line for signed categorical values
// (P&L by exit reason), optionally several bars per row (training against test per window).
// CategoryBars covers the non-negative, single-value case. Draws at its measured pixel size; give
// the wrapper the height from `divergingBarsHeight`.
import { AXIS_LABEL_STYLE } from "./axis-ticks";
import { ChartSvg, type ChartA11yProps } from "./chart-a11y";
import { useChartSize } from "./use-chart-size";

export interface DivergingBarSeries {
  label: string;
  /** One colour for the series; omitted, each bar takes the gain or loss colour of its sign. */
  color?: string;
}

export interface DivergingBarRow {
  id: string;
  label: string;
  /** Parallel to `series`; null draws no bar. */
  values: ReadonlyArray<number | null>;
  /** Parallel to `values`: the figure printed at the right of each bar. */
  valueLabels: readonly string[];
}

export interface DivergingBarsProps extends ChartA11yProps {
  rows: readonly DivergingBarRow[];
  /** @default one unnamed series coloured by sign */
  series?: readonly DivergingBarSeries[];
}

const PLOT = "var(--chart-plot, #F8F7F3)";
const GRID = "var(--chart-grid, #E2DED5)";
const AXIS = "var(--chart-axis, #606870)";
const BORDER = "var(--chart-border, #AAA49A)";
const UP = "var(--chart-equity, #2E7655)";
const DOWN = "var(--chart-drawdown, #B54B42)";

const BAR = 14;
const BAR_GAP = 3;
const ROW_PAD = 12;
const EDGE = 8;

/** Pixel height that draws every row at its natural size. */
export function divergingBarsHeight(rowCount: number, seriesCount = 1): number {
  const bars = Math.max(1, seriesCount);
  return EDGE * 2 + Math.max(1, rowCount) * (bars * BAR + (bars - 1) * BAR_GAP + ROW_PAD);
}

export function DivergingBars({
  rows,
  series = [{ label: "" }],
  ariaLabel = "Bar chart of signed values",
  ariaDescription,
  accessibleData
}: DivergingBarsProps) {
  const [plotRef, size] = useChartSize({ width: 720, height: divergingBarsHeight(rows.length, series.length) });
  const W = size.width;
  const H = size.height;
  const labelW = Math.min(240, Math.round(W * 0.3));
  const valueW = 104;
  const plotL = labelW;
  const plotR = W - valueW;
  const bars = Math.max(1, series.length);
  const rowH = bars * BAR + (bars - 1) * BAR_GAP + ROW_PAD;

  let min = 0;
  let max = 0;
  for (const row of rows) {
    for (const value of row.values) {
      if (value === null || !Number.isFinite(value)) continue;
      if (value < min) min = value;
      if (value > max) max = value;
    }
  }
  if (min === 0 && max === 0) max = 1;
  const x = (value: number) => plotL + ((value - min) / (max - min)) * (plotR - plotL);
  const maxChars = Math.max(6, Math.floor((labelW - 12) / 6.6));
  const legendText = { fontFamily: AXIS_LABEL_STYLE.fontFamily, fontSize: 12, color: "var(--text-secondary, #535C65)" };

  return (
    <div style={{ display: "flex", flexDirection: "column", height: "100%" }}>
      {series.length > 1 ? (
        <div style={{ display: "flex", gap: 16, padding: "0 8px 6px", flexWrap: "wrap" }}>
          {series.map((entry, k) => (
            <span key={k} style={{ display: "inline-flex", alignItems: "center", gap: 6, ...legendText }}>
              <span style={{ width: 12, height: 10, background: entry.color ?? AXIS }} />
              {entry.label}
            </span>
          ))}
        </div>
      ) : null}
      <div ref={plotRef} style={{ flex: 1, minHeight: 0 }}>
        <ChartSvg viewBox={`0 0 ${W} ${H}`} style={{ width: "100%", height: "100%", display: "block" }}
          ariaLabel={ariaLabel} ariaDescription={ariaDescription} accessibleData={accessibleData}>
          <rect x="0" y="0" width={W} height={H} fill={PLOT} />
          {rows.map((row, r) => {
            const top = EDGE + r * rowH + ROW_PAD / 2;
            return (
              <g key={row.id} data-bar-row={row.id}>
                {r > 0 ? <line x1={0} x2={W} y1={top - ROW_PAD / 2} y2={top - ROW_PAD / 2} stroke={GRID} strokeWidth="0.8" opacity="0.6" /> : null}
                <text x={4} y={top + (rowH - ROW_PAD) / 2 + 4} fill={AXIS} style={AXIS_LABEL_STYLE}>
                  <title>{row.label}</title>
                  {row.label.length > maxChars ? `${row.label.slice(0, maxChars - 1)}…` : row.label}
                </text>
                {series.map((entry, k) => {
                  const value = row.values[k] ?? null;
                  const barTop = top + k * (BAR + BAR_GAP);
                  const drawn = value !== null && Number.isFinite(value);
                  const left = drawn ? Math.min(x(0), x(value)) : x(0);
                  const width = drawn ? Math.max(value === 0 ? 0 : 1.5, Math.abs(x(value) - x(0))) : 0;
                  return (
                    <g key={k}>
                      {drawn ? (
                        <rect x={left} y={barTop} width={width} height={BAR} fill={entry.color ?? (value < 0 ? DOWN : UP)} opacity="0.85"
                          data-bar-sign={value < 0 ? "negative" : "positive"} />
                      ) : null}
                      <text x={W - 4} y={barTop + BAR - 3} fill={AXIS} textAnchor="end" style={AXIS_LABEL_STYLE}>{row.valueLabels[k] ?? ""}</text>
                    </g>
                  );
                })}
              </g>
            );
          })}
          <line x1={x(0)} x2={x(0)} y1={EDGE / 2} y2={H - EDGE / 2} stroke={BORDER} strokeWidth="1.2" />
        </ChartSvg>
      </div>
    </div>
  );
}

DivergingBars.displayName = "DivergingBars";
