// Meridian ValueHeatmap — a rows × columns grid of one figure (a study's objective by two
// parameters), shaded by value with a legend. `diverging` washes gains green and losses red around
// zero, intensity by magnitude; `sequential` runs from the lowest value (unshaded) to the highest.
// A real table, so every figure is printed and read in place: it is its own text alternative.
// CorrelationHeatmap covers the square, −1..1 case.
import type { CSSProperties } from "react";
import { formatFixed } from "@/lib/format";

export interface ValueHeatmapCell {
  /** Null leaves the cell unshaded (a failed or missing run). */
  value: number | null;
  /** The figure as printed. */
  text: string;
  /** Marked with a ring and `note` (the best run). */
  emphasis?: boolean;
  note?: string;
  /** Printed in the danger colour (a failed run). */
  problem?: boolean;
}

export type ValueHeatmapScale = "diverging" | "sequential";

export interface ValueHeatmapProps {
  /** Accessible name of the table. */
  ariaLabel: string;
  rowTitle: string;
  columnTitle: string;
  rowLabels: readonly string[];
  columnLabels: readonly string[];
  /** `cells[row][column]`; null where there is nothing to show. */
  cells: ReadonlyArray<ReadonlyArray<ValueHeatmapCell | null>>;
  scale: ValueHeatmapScale;
  /** Formats the legend's end values. */
  valueFmt: (value: number) => string;
  /** Printed in a cell with nothing to show. */
  emptyText?: string;
}

export interface HeatmapShade {
  tone: "positive" | "negative" | "none";
  /** 0 (unshaded) to 1 (the strongest shade in the grid). */
  strength: number;
}

export interface HeatmapDomain {
  min: number;
  max: number;
}

const POSITIVE = "var(--green, #2E7655)";
const NEGATIVE = "var(--red, #B54B42)";
const SURFACE = "var(--bg-light, #F8F7F3)";
/** Strongest wash, as a share of the tone colour; keeps the printed figure legible in both themes. */
const MAX_MIX = 58;

/** Lowest and highest finite value in the grid, or null when it has none. */
export function heatmapDomain(cells: ReadonlyArray<ReadonlyArray<ValueHeatmapCell | null>>): HeatmapDomain | null {
  let min = Infinity;
  let max = -Infinity;
  for (const row of cells) {
    for (const cell of row) {
      if (!cell || cell.value === null || !Number.isFinite(cell.value)) continue;
      if (cell.value < min) min = cell.value;
      if (cell.value > max) max = cell.value;
    }
  }
  return Number.isFinite(min) ? { min, max } : null;
}

/** How a value is shaded within its grid. */
export function heatmapShade(value: number | null, domain: HeatmapDomain | null, scale: ValueHeatmapScale): HeatmapShade {
  if (value === null || !Number.isFinite(value) || !domain) return { tone: "none", strength: 0 };
  if (scale === "diverging") {
    const extent = Math.max(Math.abs(domain.min), Math.abs(domain.max));
    if (extent === 0 || value === 0) return { tone: "none", strength: 0 };
    return { tone: value > 0 ? "positive" : "negative", strength: Math.min(1, Math.abs(value) / extent) };
  }
  const span = domain.max - domain.min;
  return { tone: "positive", strength: span > 0 ? (value - domain.min) / span : 1 };
}

function wash(tone: HeatmapShade["tone"], strength: number): string {
  if (tone === "none" || strength <= 0) return SURFACE;
  return `color-mix(in srgb, ${tone === "positive" ? POSITIVE : NEGATIVE} ${Math.round(strength * MAX_MIX)}%, ${SURFACE})`;
}

const cellBase: CSSProperties = { padding: "8px 12px", textAlign: "right", fontVariantNumeric: "tabular-nums", whiteSpace: "nowrap" };
const headBase: CSSProperties = {
  ...cellBase,
  background: "var(--bg-medium, #EBE8E1)",
  color: "var(--text-secondary, #535C65)",
  fontWeight: 600
};

export function ValueHeatmap({ ariaLabel, rowTitle, columnTitle, rowLabels, columnLabels, cells, scale, valueFmt, emptyText = "" }: ValueHeatmapProps) {
  const domain = heatmapDomain(cells);
  const extent = domain ? Math.max(Math.abs(domain.min), Math.abs(domain.max)) : 0;
  const border = "1px solid var(--border-color, #D2CDC3)";
  const gradient = scale === "diverging"
    ? `linear-gradient(to right, ${wash("negative", 1)}, ${SURFACE}, ${wash("positive", 1)})`
    : `linear-gradient(to right, ${SURFACE}, ${wash("positive", 1)})`;
  const legendEnds = !domain ? null : scale === "diverging"
    ? [valueFmt(-extent), valueFmt(0), valueFmt(extent)]
    : [valueFmt(domain.min), valueFmt(domain.max)];

  return (
    <div className="min-w-0 space-y-2">
      <div className="overflow-x-auto">
        <table aria-label={ariaLabel} data-heatmap-scale={scale} className="text-sm text-foreground"
          style={{ borderCollapse: "collapse", border: "1px solid var(--border-strong, #AAA49A)" }}>
          <thead>
            <tr>
              <th scope="col" style={{ ...headBase, border, textAlign: "left" }}>{rowTitle} \ {columnTitle}</th>
              {columnLabels.map((label, c) => <th key={c} scope="col" style={{ ...headBase, border }}>{label}</th>)}
            </tr>
          </thead>
          <tbody>
            {rowLabels.map((label, r) => (
              <tr key={r}>
                <th scope="row" style={{ ...headBase, border }}>{label}</th>
                {columnLabels.map((_, c) => {
                  const cell = cells[r]?.[c] ?? null;
                  const shade = heatmapShade(cell?.value ?? null, domain, scale);
                  return (
                    <td key={c} data-heatmap-tone={shade.tone} data-heatmap-strength={formatFixed(shade.strength, 2)}
                      style={{
                        ...cellBase,
                        border,
                        minWidth: 84,
                        background: wash(shade.tone, shade.strength),
                        fontWeight: cell?.emphasis ? 600 : undefined,
                        boxShadow: cell?.emphasis ? "inset 0 0 0 2px var(--interaction-selected, #496C8F)" : undefined
                      }}>
                      {cell ? (
                        <>
                          <span className={cell.problem ? "text-danger" : undefined}>{cell.text}</span>
                          {cell.note ? <span className="ml-1 text-xs font-normal">({cell.note})</span> : null}
                        </>
                      ) : <span className="text-muted-foreground">{emptyText}</span>}
                    </td>
                  );
                })}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      {legendEnds ? (
        <div className="flex flex-wrap items-center gap-2 text-xs text-muted-foreground" data-heatmap-legend="" aria-hidden="true">
          <span className="tabular-nums">{legendEnds[0]}</span>
          <span className="relative block h-3 w-48 border border-border" style={{ background: gradient }}>
            {scale === "diverging" ? <span className="absolute inset-y-0 left-1/2 w-px bg-foreground/50" /> : null}
          </span>
          <span className="tabular-nums">{legendEnds[legendEnds.length - 1]}</span>
          {scale === "diverging" ? <span>(unshaded at {legendEnds[1]})</span> : null}
        </div>
      ) : null}
    </div>
  );
}

ValueHeatmap.displayName = "ValueHeatmap";
