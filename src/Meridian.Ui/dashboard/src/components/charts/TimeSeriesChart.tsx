import { seriesPattern } from "./series-pattern";
// Meridian time-series pane — one or more lines over a shared day axis, with gaps where a value
// is missing, optional horizontal threshold rules, point markers (trade entries and exits) and a
// crosshair. Points carry their own position on the axis, so a caller can thin a long series for
// drawing while markers and the crosshair stay on the exact day. Draws at its measured pixel size
// with the same left and right insets as EquityCurve, so stacked panes share a time axis.
import { AXIS_LABEL_STYLE, fitValueTicks, selectTimeTickIndices, timeTickFormatter } from "./axis-ticks";
import { ChartSvg, type ChartA11yProps } from "./chart-a11y";
import { ChartInteractionOverlay, isChartInteractive } from "./chart-interaction";
import { useChartSize } from "./use-chart-size";
import { formatFixed, formatDecimal } from "@/lib/format";

export interface TimeSeriesPoint {
  /** Position on the time axis: an index into `labels`. */
  index: number;
  /** Null breaks the line. */
  value: number | null;
}

export interface TimeSeriesLine {
  label: string;
  /** CSS color (token var). */
  color: string;
  /** Ascending by `index`; need not cover every index. */
  points: readonly TimeSeriesPoint[];
  dashed?: boolean;
  /** Shade between the line and zero (drawdown). */
  fillToZero?: boolean;
}

export interface TimeSeriesThreshold {
  label: string;
  value: number;
  color?: string;
}

export interface TimeSeriesMarker {
  id: string;
  /** Index into `labels`. */
  index: number;
  /** Where on the value axis to draw it; null pins it to the bottom of the plot. */
  value: number | null;
  /** `up` is a filled triangle pointing up, `down` a hollow one pointing down. */
  shape: "up" | "down";
  color: string;
  /** Hover text. */
  title: string;
}

export interface TimeSeriesChartProps extends ChartA11yProps {
  /** One label per position on the time axis (ISO dates are shortened on the axis). */
  labels: readonly string[];
  series: readonly TimeSeriesLine[];
  thresholds?: readonly TimeSeriesThreshold[];
  markers?: readonly TimeSeriesMarker[];
  /**
   * Called with a marker's id when it is clicked. A pointer shortcut only: the markers stay hidden
   * from assistive technology, so a chart that sets this must offer the same choice another way.
   */
  onMarkerActivate?: (id: string) => void;
  /** @default v => v.toFixed(2) */
  valueFmt?: (value: number) => string;
  crosshairIndex?: number | null;
  /** Providing this enables the pointer and keyboard overlay. */
  onCrosshairChange?: (index: number | null) => void;
  /** Draw the time labels under the plot. @default true */
  showTimeAxis?: boolean;
  /**
   * Width in px kept clear to the right of the plot; threshold labels are printed there. Give
   * stacked panes the same value so their day axes line up. @default 12
   */
  rightGutter?: number;
  /** Space in pixels for formatted value labels. Match adjacent chart panes. */
  leftGutter?: number;
  /** @default 5 */
  valueTicks?: number;
  /** @default 7 */
  timeTicks?: number;
}

const PLOT = "var(--chart-plot, #F8F7F3)";
const GRID = "var(--chart-grid, #E2DED5)";
const AXIS = "var(--chart-axis, #606870)";
const BORDER = "var(--chart-border, #AAA49A)";
const CROSSHAIR = "var(--chart-crosshair, #C56343)";

/** Runs of consecutive points that have a value; a null point ends a run. */
export function splitLineSegments(points: readonly TimeSeriesPoint[]): Array<Array<{ index: number; value: number }>> {
  const segments: Array<Array<{ index: number; value: number }>> = [];
  let current: Array<{ index: number; value: number }> = [];
  for (const point of points) {
    if (point.value === null || !Number.isFinite(point.value)) {
      if (current.length > 0) segments.push(current);
      current = [];
    } else {
      current.push({ index: point.index, value: point.value });
    }
  }
  if (current.length > 0) segments.push(current);
  return segments;
}

export function TimeSeriesChart({
  labels,
  series,
  thresholds = [],
  markers = [],
  onMarkerActivate,
  valueFmt = (value) => formatDecimal(value, 2),
  crosshairIndex = null,
  onCrosshairChange,
  showTimeAxis = true,
  leftGutter = 64,
  rightGutter = 12,
  valueTicks = 5,
  timeTicks = 7,
  ariaLabel = "Time series chart",
  ariaDescription,
  accessibleData
}: TimeSeriesChartProps) {
  const [plotRef, size] = useChartSize({ width: 960, height: 260 });
  const W = size.width;
  const H = size.height;
  const plotL = Math.min(leftGutter, Math.max(64, W / 3));
  const plotR = W - Math.max(12, rightGutter);
  const labelsInGutter = rightGutter >= 48;
  const plotT = 12;
  const plotB = H - (showTimeAxis ? 28 : 8);
  const count = labels.length;
  const denom = count > 1 ? count - 1 : 1;

  const drawn = series.map((line) => ({ line, segments: splitLineSegments(line.points) }));
  let min = Infinity;
  let max = -Infinity;
  for (const { segments } of drawn) {
    for (const segment of segments) {
      for (const point of segment) {
        if (point.value < min) min = point.value;
        if (point.value > max) max = point.value;
      }
    }
  }
  for (const threshold of thresholds) {
    if (threshold.value < min) min = threshold.value;
    if (threshold.value > max) max = threshold.value;
  }
  if (series.some((line) => line.fillToZero)) {
    min = Math.min(min, 0);
    max = Math.max(max, 0);
  }
  if (!Number.isFinite(min) || !Number.isFinite(max)) {
    min = 0;
    max = 1;
  }
  const pad = (max - min) * 0.08 || Math.abs(max) * 0.08 || 1;
  // A drawdown pane keeps zero on its top edge; everything else gets headroom on both sides.
  const top = max === 0 && series.some((line) => line.fillToZero) ? 0 : max + pad;
  const bottom = min - pad;

  const x = (index: number) => plotL + index * ((plotR - plotL) / denom);
  const y = (value: number) => plotT + (top - value) * ((plotB - plotT) / (top - bottom || 1));
  const path = (segment: Array<{ index: number; value: number }>) =>
    segment.map((point, position) => `${position === 0 ? "M" : "L"}${formatFixed(x(point.index), 1)},${formatFixed(y(point.value), 1)}`).join(" ");

  const vTicks = fitValueTicks(bottom, top, valueTicks, plotB - plotT);
  const timeTickIndices = selectTimeTickIndices(count, plotR - plotL, timeTicks);
  const timeLabel = timeTickFormatter(labels, timeTickIndices);
  const interactive = isChartInteractive(count, onCrosshairChange);

  const markerLayer = markers.length > 0 ? (
    <g aria-hidden="true" data-chart-markers="">
      {markers.map((marker) => {
        const cx = x(marker.index);
        const cy = marker.value === null || !Number.isFinite(marker.value)
          ? plotB - 7
          : Math.min(plotB - 5, Math.max(plotT + 5, y(marker.value)));
        const points = marker.shape === "up"
          ? `${cx},${cy - 5.5} ${cx - 5},${cy + 4} ${cx + 5},${cy + 4}`
          : `${cx},${cy + 5.5} ${cx - 5},${cy - 4} ${cx + 5},${cy - 4}`;
        return (
          <polygon key={marker.id} points={points} data-marker-shape={marker.shape} data-marker-index={marker.index}
            fill={marker.shape === "up" ? marker.color : PLOT} stroke={marker.shape === "up" ? PLOT : marker.color}
            strokeWidth={marker.shape === "up" ? 0.8 : 1.6} strokeLinejoin="round"
            {...(onMarkerActivate ? { onClick: () => onMarkerActivate(marker.id), style: { cursor: "pointer" } } : {})}>
            <title>{marker.title}</title>
          </polygon>
        );
      })}
    </g>
  ) : null;

  return (
    <div className="financial-series">
      {series.length > 1 && <ul className="financial-series-key" aria-label="Series">
        {series.map((line, index) => (
          <li key={index}>
            <svg aria-hidden="true" width="26" height="8">
              <line x1="0" x2="26" y1="4" y2="4" stroke={line.color} strokeWidth="2" strokeDasharray={seriesPattern(line, index)} />
            </svg>
            {line.label}
          </li>
        ))}
      </ul>}
      <div ref={plotRef} className="financial-series-plot">
      <ChartSvg
        viewBox={`0 0 ${W} ${H}`}
        style={{ width: "100%", height: "100%", display: "block" }}
        ariaLabel={ariaLabel}
        ariaDescription={ariaDescription}
        accessibleData={accessibleData}
        overlay={interactive ? (
          <>
            <ChartInteractionOverlay x={plotL} y={plotT} width={plotR - plotL} height={plotB - plotT} count={count}
              crosshairIndex={crosshairIndex} onCrosshairChange={onCrosshairChange}
              ariaLabel={`Move the crosshair across ${ariaLabel}`}
              valueText={crosshairIndex == null ? undefined : labels[crosshairIndex]} />
            {markerLayer}
          </>
        ) : null}
      >
        <rect x="0" y="0" width={W} height={H} fill={PLOT} />
        {vTicks.map((value, k) => (
          <g key={k}>
            <line x1={plotL} x2={plotR} y1={y(value)} y2={y(value)} stroke={GRID} strokeWidth="0.8" opacity="0.65" />
            <text x={plotL - 8} y={y(value) + 4} fill={AXIS} textAnchor="end" style={AXIS_LABEL_STYLE}>{valueFmt(value)}</text>
          </g>
        ))}
        {timeTickIndices.map((index) => (
          <g key={`t${index}`}>
            <line x1={x(index)} x2={x(index)} y1={plotT} y2={plotB} stroke={GRID} strokeWidth="0.8" opacity="0.55" />
            {showTimeAxis ? (
              <text x={x(index)} y={H - 8} fill={AXIS} textAnchor={index === 0 ? "start" : index === count - 1 ? "end" : "middle"} style={AXIS_LABEL_STYLE}>
                {timeLabel(labels[index] ?? "")}
              </text>
            ) : null}
          </g>
        ))}
        {bottom < 0 && top >= 0 ? <line x1={plotL} x2={plotR} y1={y(0)} y2={y(0)} stroke={BORDER} strokeWidth="1" opacity="0.7" /> : null}
        <line x1={plotL} x2={plotL} y1={plotT} y2={plotB} stroke={BORDER} strokeWidth="1.2" />
        <line x1={plotL} x2={plotR} y1={plotB} y2={plotB} stroke={BORDER} strokeWidth="1.2" />

        {drawn.map(({ line, segments }, k) => (
          <g key={k} data-series={line.label}>
            {line.fillToZero ? segments.map((segment, s) => (
              <path key={`a${s}`} fill={line.color} opacity="0.14"
                d={`M${formatFixed(x(segment[0]!.index), 1)},${formatFixed(y(0), 1)} ${path(segment).replace(/^M/, "L")} L${formatFixed(x(segment[segment.length - 1]!.index), 1)},${formatFixed(y(0), 1)} Z`} />
            )) : null}
            {segments.map((segment, s) => segment.length === 1 ? (
              <circle key={s} cx={x(segment[0]!.index)} cy={y(segment[0]!.value)} r="1.3" fill={line.color} />
            ) : (
              <path key={s} d={path(segment)} fill="none" stroke={line.color} strokeWidth={k === 0 ? 2 : 1.75}
                strokeDasharray={seriesPattern(line, k)} strokeLinejoin="round" />
            ))}
          </g>
        ))}

        {thresholds.map((threshold, k) => (
          <g key={`h${k}`} data-threshold={threshold.label}>
            <line x1={plotL} x2={plotR} y1={y(threshold.value)} y2={y(threshold.value)} stroke={threshold.color ?? CROSSHAIR}
              strokeWidth="1.2" strokeDasharray="6 4" />
            <text x={labelsInGutter ? plotR + 6 : plotR - 4} y={labelsInGutter ? y(threshold.value) + 4 : y(threshold.value) - 4}
              fill={threshold.color ?? CROSSHAIR} textAnchor={labelsInGutter ? "start" : "end"}
              style={{ ...AXIS_LABEL_STYLE, fontWeight: 600, paintOrder: "stroke", stroke: PLOT, strokeWidth: 3 }}>
              {threshold.label}
            </text>
          </g>
        ))}

        {interactive ? null : markerLayer}

        {crosshairIndex != null && crosshairIndex >= 0 && crosshairIndex < count ? (
          <line data-chart-crosshair="" x1={x(crosshairIndex)} x2={x(crosshairIndex)} y1={plotT} y2={plotB} stroke={CROSSHAIR}
            strokeWidth="1.2" strokeDasharray="4 2" opacity="0.8" />
        ) : null}
      </ChartSvg>
      </div>
    </div>
  );
}

TimeSeriesChart.displayName = "TimeSeriesChart";
