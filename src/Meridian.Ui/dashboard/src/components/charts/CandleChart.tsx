// Meridian candlestick chart — price/time axes with labels, gridlines, MA overlays, a crosshair
// readout with a right-axis price chip, and an optional volume histogram subpane. Up candles use
// --chart-equity (green, hollow body); down use --chart-drawdown (red, filled). SVG, flex-fills
// its container — give the wrapper a definite height (see ChartCard).
import { AXIS_LABEL_STYLE } from "./axis-ticks";
import { ChartSvg, type ChartA11yProps } from "./chart-a11y";
import { ChartInteractionOverlay, isChartInteractive } from "./chart-interaction";
import { niceTicks } from "./ticks";
import { useChartSize } from "./use-chart-size";
import { formatFixed, formatDecimal } from "@/lib/format";

export interface Candle {
  /** X-axis time label, e.g. "10:48". */
  t: string;
  o: number;
  h: number;
  l: number;
  c: number;
  /** Volume (drives the histogram subpane). */
  v?: number;
}

export interface CandleOverlay {
  label: string;
  /** CSS color (token var), e.g. "var(--brand-signal, #C56343)". */
  color: string;
  /** Moving-average window in bars. */
  win: number;
}

export interface CandleChartProps extends ChartA11yProps {
  bars: Candle[];
  /** MA overlays. @default MA20 (accent) + MA50 (warning) */
  overlays?: CandleOverlay[];
  /** Bar index to mark with the crosshair + price chip. */
  crosshairIndex?: number | null;
  /**
   * Emit the hovered/keyboard-focused bar index (null on leave). Providing this
   * (or `onPointActivate`) enables an interactive overlay over the plot area.
   */
  onCrosshairChange?: (index: number | null) => void;
  /** Emit the activated bar index (click, Enter, or Space). */
  onPointActivate?: (index: number) => void;
  /** Show the volume histogram subpane. @default true */
  showVolume?: boolean;
  /** Approx. number of price gridlines. @default 6 */
  priceTicks?: number;
  /** Approx. number of time labels. @default 7 */
  timeTicks?: number;
}

const DEFAULT_OVERLAYS: CandleOverlay[] = [
  // MA20 is the violet overlay role, not the accent: copper sits 11 degrees from the brick
  // down candle, which is the collision --chart-ma20 exists to avoid.
  { label: "MA20", color: "var(--chart-ma20, #5D7286)", win: 20 },
  { label: "MA50", color: "var(--chart-warning, #986717)", win: 50 }
];

const UP = "var(--chart-equity, #2E7655)";
const DOWN = "var(--chart-drawdown, #B54B42)";
const PLOT = "var(--chart-plot, #F8F7F3)";
const GRID = "var(--chart-grid, #E2DED5)";
const AXIS = "var(--chart-axis, #606870)";
const BORDER = "var(--chart-border, #AAA49A)";
const CROSSHAIR = "var(--chart-crosshair, #C56343)";

export function CandleChart({
  bars,
  overlays = DEFAULT_OVERLAYS,
  crosshairIndex = null,
  onCrosshairChange,
  onPointActivate,
  showVolume = true,
  priceTicks = 6,
  timeTicks = 7,
  ariaLabel = "Candlestick price chart",
  ariaDescription,
  accessibleData
}: CandleChartProps) {
  const [plotRef, size] = useChartSize({ width: 960, height: 540 });
  const W = size.width;
  const H = size.height;
  const padL = 48;
  const padT = 14;
  const axisR = 64;
  const axisB = 28;
  const volH = showVolume ? 80 : 0;
  const volGap = showVolume ? 12 : 0;
  const plotL = padL;
  const plotR = W - axisR;
  const priceT = padT;
  const priceB = H - axisB - volH - volGap;
  const volB = H - axisB;
  const volT = priceB + volGap;

  const denom = bars.length > 1 ? bars.length - 1 : 1;
  const his = bars.map((b) => b.h);
  const los = bars.map((b) => b.l);
  let max = his.length ? Math.max(...his) : 1;
  let min = los.length ? Math.min(...los) : 0;
  const padv = (max - min) * 0.08 || 1;
  max += padv;
  min -= padv;
  const maxVol = Math.max(...bars.map((b) => b.v || 0), 0) || 1;

  const x = (i: number) => plotL + i * ((plotR - plotL) / denom);
  const yP = (v: number) => priceT + (max - v) * ((priceB - priceT) / (max - min || 1));
  const yV = (v: number) => volB - (v / maxVol) * (volB - volT);
  const bw = Math.max(2.2, ((plotR - plotL) / (bars.length || 1)) * 0.68);

  const ma = (win: number): Array<number | null> =>
    bars.map((_, i) => {
      if (i < win - 1) return null;
      const slice = bars.slice(i - win + 1, i + 1);
      return slice.reduce((acc, b) => acc + b.c, 0) / slice.length;
    });
  const maPath = (win: number) => {
    let d = "";
    let started = false;
    ma(win).forEach((v, i) => {
      if (v == null) return;
      d += `${started ? "L" : "M"}${formatFixed(x(i), 1)},${formatFixed(yP(v), 1)} `;
      started = true;
    });
    return d.trim();
  };

  const pTicks = niceTicks(min, max, priceTicks);
  const tStep = Math.max(1, Math.round((bars.length || 1) / timeTicks));
  const ch = crosshairIndex != null && bars[crosshairIndex] ? bars[crosshairIndex] : null;

  const axFont = { fontFamily: AXIS_LABEL_STYLE.fontFamily, fontVariantNumeric: "tabular-nums", fontSize: 12 };

  return (
    <div ref={plotRef} style={{ width: "100%", height: "100%", minHeight: 0 }}>
    <ChartSvg
      viewBox={`0 0 ${W} ${H}`}
      style={{ width: "100%", height: "100%", display: "block" }}
      ariaLabel={ariaLabel}
      ariaDescription={ariaDescription}
      accessibleData={accessibleData}
      overlay={
        isChartInteractive(bars.length, onCrosshairChange, onPointActivate) ? (
          <ChartInteractionOverlay
            x={plotL}
            y={priceT}
            width={plotR - plotL}
            height={volB - priceT}
            count={bars.length}
            crosshairIndex={crosshairIndex}
            onCrosshairChange={onCrosshairChange}
            onPointActivate={onPointActivate}
            ariaLabel="Move crosshair across price bars; activate to drill into the selected bar"
          />
        ) : null
      }
    >
      <rect x="0" y="0" width={W} height={H} fill={PLOT} />
      {/* price gridlines + right-axis labels */}
      {pTicks.map((v, k) => (
        <g key={k}>
          <line x1={plotL} x2={plotR} y1={yP(v)} y2={yP(v)} stroke={GRID} strokeWidth="1" />
          <text x={plotR + 7} y={yP(v) + 4} fill={AXIS} style={axFont}>
            {formatDecimal(v, 2)}
          </text>
        </g>
      ))}
      {/* time gridlines + bottom labels */}
      {bars.map((b, i) =>
        i % tStep === 0 || i === bars.length - 1 ? (
          <g key={"t" + i}>
            <line x1={x(i)} x2={x(i)} y1={priceT} y2={priceB} stroke={GRID} strokeWidth="1" opacity="0.6" />
            <text x={x(i)} y={H - 7} fill={AXIS} textAnchor="middle" style={axFont}>
              {b.t}
            </text>
          </g>
        ) : null
      )}
      {/* axis frame */}
      <line x1={plotL} x2={plotR} y1={priceB} y2={priceB} stroke={BORDER} strokeWidth="1" />
      <line x1={plotR} x2={plotR} y1={priceT} y2={volB} stroke={BORDER} strokeWidth="1" />

      {/* volume histogram */}
      {showVolume &&
        bars.map((b, i) => {
          const up = b.c >= b.o;
          const top = yV(b.v || 0);
          return (
            <rect
              key={"v" + i}
              x={x(i) - bw / 2}
              y={top}
              width={bw}
              height={Math.max(0, volB - top)}
              fill={up ? UP : DOWN}
              opacity="0.28"
            />
          );
        })}
      {showVolume && <line x1={plotL - 1} x2={plotR} y1={volB} y2={volB} stroke={BORDER} strokeWidth="1.2" />}

      {/* candles */}
      {bars.map((b, i) => {
        const up = b.c >= b.o;
        const col = up ? UP : DOWN;
        const bodyY = yP(Math.max(b.o, b.c));
        const bodyH = Math.max(1, Math.abs(yP(b.o) - yP(b.c)));
        return (
          <g key={i}>
            <line x1={x(i)} x2={x(i)} y1={yP(b.h)} y2={yP(b.l)} stroke={col} strokeWidth="1" />
            <rect x={x(i) - bw / 2} y={bodyY} width={bw} height={bodyH} fill={up ? PLOT : col} stroke={col} strokeWidth="1" />
          </g>
        );
      })}

      {/* MA overlays */}
      {overlays.map((o, k) => (
        <path key={k} d={maPath(o.win)} fill="none" stroke={o.color} strokeWidth="1.5" />
      ))}

      {/* crosshair */}
      {ch && crosshairIndex != null && (
        <g>
          <line
            x1={x(crosshairIndex)}
            x2={x(crosshairIndex)}
            y1={priceT}
            y2={volB}
            stroke={CROSSHAIR}
            strokeWidth="1.2"
            strokeDasharray="4 2"
            opacity="0.8"
          />
          <line x1={plotL} x2={plotR} y1={yP(ch.c)} y2={yP(ch.c)} stroke={CROSSHAIR} strokeWidth="1.2" strokeDasharray="4 2" opacity="0.8" />
          <circle cx={x(crosshairIndex)} cy={yP(ch.c)} r="4" fill={CROSSHAIR} opacity="0.9" />
          <rect x={plotR + 2} y={yP(ch.c) - 10} width={axisR - 4} height="20" fill={CROSSHAIR} rx="2" opacity="0.95" />
          <text
            x={plotR + axisR / 2}
            y={yP(ch.c) + 5}
            fill="#fff"
            textAnchor="middle"
            style={{ ...axFont, fontWeight: 600, fontSize: 13 }}
          >
            {formatDecimal(ch.c, 2)}
          </text>
        </g>
      )}
    </ChartSvg>
    </div>
  );
}

CandleChart.displayName = "CandleChart";
