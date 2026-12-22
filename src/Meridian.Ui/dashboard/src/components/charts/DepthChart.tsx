// Meridian DepthChart — order-book market depth (volume profile). Cumulative bid size rises as a
// green step area toward the mid from the left; cumulative ask size rises red to the right. The
// mid price marks the spread. Reads a live order book at a glance. Explicit-height svg.
import { AXIS_LABEL_STYLE } from "./axis-ticks";
import { ChartSvg, type ChartA11yProps } from "./chart-a11y";
import { useChartSize } from "./use-chart-size";
import { ChartEvidenceMark, type ChartInspection } from "./chart-evidence";
import { formatFixed, formatDecimal } from "@/lib/format";

export interface DepthLevel {
  price: number;
  size: number;
}

export interface DepthChartProps extends ChartA11yProps {
  /** Bid levels — any order; cumulated outward from the mid. */
  bids?: DepthLevel[];
  /** Ask levels — any order; cumulated outward from the mid. */
  asks?: DepthLevel[];
  /** Mid price. @default midpoint of best bid / best ask */
  mid?: number | null;
  /** Format for price-axis values. @default p => p.toFixed(2) */
  priceFmt?: (p: number) => string;
  /** Format for cumulative-size axis. @default 1.2k-style */
  sizeFmt?: (s: number) => string;
  /** @default 4 */
  sizeTicks?: number;
  /** @default 7 */
  priceTicks?: number;
  /** Read-only displayed-depth coverage illustration; never an execution estimate. */
  illustration?: { side: "Buy" | "Sell"; quantity: number; terminalPrice: number | null } | null;
  profile?: ReturnType<typeof buildDepthProfile>;
  inspection?: ChartInspection;
}

const PLOT = "var(--chart-plot, #F8F7F3)";
const GRID = "var(--chart-grid, #E2DED5)";
const AXIS = "var(--chart-axis, #606870)";
const BORDER = "var(--chart-border, #AAA49A)";
const CROSSHAIR = "var(--chart-crosshair, #C56343)";
const UP = "var(--chart-equity, #2E7655)";
const DOWN = "var(--chart-drawdown, #B54B42)";

export function buildDepthProfile<T extends DepthLevel>(bids: readonly T[], asks: readonly T[], mid: number | null = null) {
  const cumulative = (levels: readonly T[], direction: number) => {
    let depth = 0;
    return [...levels].sort((a, b) => direction * (a.price - b.price)).map((level) => {
      depth += level.size;
      return { ...level, depth };
    });
  };
  const bidPoints = cumulative(bids, -1);
  const askPoints = cumulative(asks, 1);
  const bestBid = bidPoints[0]?.price;
  const bestAsk = askPoints[0]?.price;
  const twoSided = bestBid !== undefined && bestAsk !== undefined;
  return {
    bidPoints,
    askPoints,
    midPrice: mid ?? (twoSided ? (bestBid + bestAsk) / 2 : bestBid ?? bestAsk ?? 0),
    midBasis: mid !== null ? "Mid price supplied by the order-book snapshot."
      : twoSided ? "Average of the best bid and best ask."
      : "Best available price in a one-sided book."
  };
}

export function DepthChart({
  bids = [],
  asks = [],
  mid = null,
  priceFmt = (p) => formatDecimal(p, 2),
  sizeFmt = (s) => (s >= 1000 ? `${formatDecimal(s / 1000, 1)}k` : String(s)),
  sizeTicks = 4,
  priceTicks = 7,
  illustration = null,
  ariaLabel = "Order-book depth chart",
  ariaDescription,
  accessibleData,
  profile = buildDepthProfile(bids, asks, mid),
  inspection
}: DepthChartProps) {
  const [plotRef, size] = useChartSize({ width: 960, height: 360 });
  const W = size.width;
  const H = size.height;
  const padT = 16;
  const axisB = 26;
  const axisL = 8;
  const axisR = 52;
  const plotL = axisL;
  const plotR = W - axisR;
  const plotT = padT;
  const plotB = H - axisB;

  const { bidPoints: bidPts, askPoints: askPts, midPrice } = profile;
  const bestBid = bidPts[0]?.price;
  const bestAsk = askPts[0]?.price;
  const levelPoints = [...bidPts, ...askPts];
  const allP = levelPoints.map((d) => d.price);
  const pLo = allP.length ? Math.min(...allP) : midPrice - 1;
  const pHi = allP.length ? Math.max(...allP) : midPrice + 1;
  const pSpan = pHi - pLo || 1;
  const maxDepth = Math.max(1, ...bidPts.map((p) => p.depth), ...askPts.map((p) => p.depth));

  const x = (p: number) => plotL + ((p - pLo) / pSpan) * (plotR - plotL);
  const y = (d: number) => plotB - (d / maxDepth) * (plotB - plotT);

  const step = (pts: Array<{ price: number; depth: number }>) => {
    if (!pts.length) return "";
    let d = `M${formatFixed(x(midPrice), 1)},${formatFixed(y(0), 1)}`;
    let prevDepth = 0;
    for (const p of pts) {
      d += ` L${formatFixed(x(p.price), 1)},${formatFixed(y(prevDepth), 1)} L${formatFixed(x(p.price), 1)},${formatFixed(y(p.depth), 1)}`;
      prevDepth = p.depth;
    }
    const last = pts[pts.length - 1];
    d += ` L${formatFixed(x(last.price), 1)},${formatFixed(y(0), 1)} Z`;
    return d;
  };

  const bidPath = step(bidPts);
  const askPath = step(askPts);

  const labelFont = { fontFamily: AXIS_LABEL_STYLE.fontFamily, fontVariantNumeric: "tabular-nums", fontSize: 12 };
  const sTicks = Array.from({ length: sizeTicks + 1 }, (_, i) => Math.round((i / sizeTicks) * maxDepth));
  const pStep = Math.max(1, Math.round(priceTicks));
  const priceLabels = Array.from({ length: pStep + 1 }, (_, i) => pLo + (i / pStep) * pSpan);

  return (
    <div ref={plotRef} style={{ width: "100%", height: "100%", minHeight: 0 }}>
    <ChartSvg
      viewBox={`0 0 ${W} ${H}`}
      style={{ width: "100%", height: "100%", display: "block" }}
      ariaLabel={ariaLabel}
      ariaDescription={ariaDescription}
      accessibleData={accessibleData}
      overlayHintId={inspection?.hintId}
      overlay={inspection ? (
        <>
          {levelPoints.map((point, index) => (
            <ChartEvidenceMark key={inspection.pointId(index)} inspection={inspection} index={index} geometry={{ x: x(point.price), y: y(point.depth), radius: 9 }} />
          ))}
          <ChartEvidenceMark inspection={inspection} index={levelPoints.length} geometry={{ x: x(midPrice) - 38, y: plotT - 2, width: 76, height: 17 }} />
          {illustration?.terminalPrice != null ? (
            <ChartEvidenceMark
              inspection={inspection}
              index={levelPoints.length + 1}
              geometry={{ x: x(illustration.terminalPrice) - 3, y: plotT, width: 6, height: plotB - plotT }}
            />
          ) : null}
        </>
      ) : null}
    >
      <rect x="0" y="0" width={W} height={H} fill={PLOT} />
      {[...new Set(sTicks)].map((s, k) => (
        <g key={k}>
          <line x1={plotL} x2={plotR} y1={y(s)} y2={y(s)} stroke={GRID} strokeWidth="0.8" opacity="0.55" />
          <text x={plotR + 8} y={y(s) + 4} fill={AXIS} textAnchor="start" style={labelFont}>
            {sizeFmt(s)}
          </text>
        </g>
      ))}

      {bidPath && <path d={bidPath} fill={UP} opacity="0.18" />}
      {bidPath && <path d={bidPath} fill="none" stroke={UP} strokeWidth="1.6" />}
      {askPath && <path d={askPath} fill={DOWN} opacity="0.18" />}
      {askPath && <path d={askPath} fill="none" stroke={DOWN} strokeWidth="1.6" />}

      {illustration && illustration.terminalPrice !== null ? <g role="group" aria-label={`${illustration.side} snapshot illustration boundary`}>
        <rect x={Math.min(x(illustration.side === "Buy" ? bestAsk ?? midPrice : bestBid ?? midPrice), x(illustration.terminalPrice))} y={plotT} width={Math.max(2, Math.abs(x(illustration.terminalPrice) - x(illustration.side === "Buy" ? bestAsk ?? midPrice : bestBid ?? midPrice)))} height={plotB - plotT} fill="var(--interaction-selected, #496C8F)" opacity="0.12" />
        <line x1={x(illustration.terminalPrice)} x2={x(illustration.terminalPrice)} y1={plotT} y2={plotB} stroke="var(--interaction-selected, #496C8F)" strokeWidth="2" strokeDasharray="3 3" />
        <line x1={plotL} x2={plotR} y1={y(Math.min(illustration.quantity, maxDepth))} y2={y(Math.min(illustration.quantity, maxDepth))} stroke="var(--interaction-selected, #496C8F)" strokeDasharray="6 4" />
      </g> : null}

      {/* mid / spread */}
      <line x1={x(midPrice)} x2={x(midPrice)} y1={plotT} y2={plotB} stroke={CROSSHAIR} strokeWidth="1.2" strokeDasharray="4 3" />
      <rect x={x(midPrice) - 38} y={plotT - 2} width="76" height="17" fill={CROSSHAIR} opacity="0.95" />
      <text x={x(midPrice)} y={plotT + 11} fill="#fff" textAnchor="middle" style={{ ...labelFont, fontWeight: 600 }}>
        mid {priceFmt(midPrice)}
      </text>

      {priceLabels.map((p, i) => (
        <text key={"p" + i} x={x(p)} y={H - 8} fill={AXIS} textAnchor="middle" style={labelFont}>
          {priceFmt(p)}
        </text>
      ))}
      <line x1={plotL} x2={plotR} y1={plotB} y2={plotB} stroke={BORDER} strokeWidth="1.2" />
    </ChartSvg>
    </div>
  );
}

DepthChart.displayName = "DepthChart";
