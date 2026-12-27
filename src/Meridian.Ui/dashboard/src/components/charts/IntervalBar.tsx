// Meridian interval bar — one estimate with its interval on a horizontal value axis: a line from
// the low end to the high end, a dot at the estimate and a dashed rule at zero, so it reads at a
// glance whether the interval clears zero. Draws at its measured pixel size.
import { AXIS_LABEL_STYLE } from "./axis-ticks";
import { ChartSvg, type ChartA11yProps } from "./chart-a11y";
import { useChartSize } from "./use-chart-size";

export interface IntervalBarProps extends ChartA11yProps {
  low: number;
  high: number;
  /** The estimate, drawn as a dot. */
  mean: number;
  /** @default v => String(v) */
  valueFmt?: (value: number) => string;
  /** Printed beside the dot. @default "mean" */
  meanLabel?: string;
}

const PLOT = "var(--chart-plot, #F8F7F3)";
const AXIS = "var(--chart-axis, #606870)";
const BORDER = "var(--chart-border, #AAA49A)";
const UP = "var(--chart-equity, #2E7655)";
const DOWN = "var(--chart-drawdown, #B54B42)";
const NEUTRAL = "var(--chart-primary, #29323A)";

/** The value range drawn: the interval and zero, with a margin on each side. */
export function intervalBarDomain(low: number, high: number): [number, number] {
  const min = Math.min(low, high, 0);
  const max = Math.max(low, high, 0);
  const span = max - min || Math.abs(max) || 1;
  return [min - span * 0.08, max + span * 0.08];
}

export function IntervalBar({
  low,
  high,
  mean,
  valueFmt = (value) => String(value),
  meanLabel = "mean",
  ariaLabel = "Estimate with its interval",
  ariaDescription,
  accessibleData
}: IntervalBarProps) {
  const [plotRef, size] = useChartSize({ width: 560, height: 76 });
  const W = size.width;
  const H = size.height;
  const pad = 56;
  const [min, max] = intervalBarDomain(low, high);
  const x = (value: number) => pad + ((value - min) / (max - min)) * (W - pad * 2);
  const mid = Math.round(H / 2);
  const left = Math.min(low, high);
  const right = Math.max(low, high);
  // Above zero the whole interval is a gain, below it a loss; straddling zero it is neither.
  const color = left > 0 ? UP : right < 0 ? DOWN : NEUTRAL;
  const zeroInside = left < 0 && right > 0;
  const text = { ...AXIS_LABEL_STYLE, paintOrder: "stroke" as const, stroke: PLOT, strokeWidth: 3 };

  return (
    <div ref={plotRef} style={{ width: "100%", height: "100%", minHeight: 0 }}>
      <ChartSvg viewBox={`0 0 ${W} ${H}`} style={{ width: "100%", height: "100%", display: "block" }}
        ariaLabel={ariaLabel} ariaDescription={ariaDescription} accessibleData={accessibleData}>
        <rect x="0" y="0" width={W} height={H} fill={PLOT} />
        <line data-interval-zero="" x1={x(0)} x2={x(0)} y1={6} y2={H - 18} stroke={BORDER} strokeWidth="1.2" strokeDasharray="4 3" />
        <text x={x(0)} y={H - 5} fill={AXIS} textAnchor="middle" style={text}>0</text>
        <line data-interval-range={zeroInside ? "straddles-zero" : left > 0 ? "above-zero" : "below-zero"}
          x1={x(left)} x2={x(right)} y1={mid} y2={mid} stroke={color} strokeWidth="3" />
        <line x1={x(left)} x2={x(left)} y1={mid - 7} y2={mid + 7} stroke={color} strokeWidth="2" />
        <line x1={x(right)} x2={x(right)} y1={mid - 7} y2={mid + 7} stroke={color} strokeWidth="2" />
        <circle data-interval-mean="" cx={x(mean)} cy={mid} r="5" fill={color} stroke={PLOT} strokeWidth="1.5" />
        <text x={x(left) - 6} y={mid + 4} fill={AXIS} textAnchor="end" style={text}>{valueFmt(left)}</text>
        <text x={x(right) + 6} y={mid + 4} fill={AXIS} textAnchor="start" style={text}>{valueFmt(right)}</text>
        <text x={x(mean)} y={mid - 11} fill={AXIS} textAnchor="middle" style={{ ...text, fontWeight: 600 }}>
          {meanLabel} {valueFmt(mean)}
        </text>
      </ChartSvg>
    </div>
  );
}

IntervalBar.displayName = "IntervalBar";
