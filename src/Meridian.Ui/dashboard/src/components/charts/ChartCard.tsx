// Meridian chart card — the ChartCardStyle wrapper: header row (title + optional small-caps
// OHLC/stat readout + actions) over a framed plot area. Hosts EquityCurve / TimeSeriesChart panes.
// Flat Concrete surface: white panel, hairline border, no shadow.
import { useId, type CSSProperties, type ReactNode } from "react";
import { VALUE_STATE_LABELS } from "@/lib/format";
import "@/styles/financial-charts.css";

export interface ChartReadoutItem {
  label: string;
  value: ReactNode;
  /** Override the value color (e.g. green / red). */
  color?: string;
}

export interface ChartCardProps {
  title: string;
  subtitle?: string;
  /** Inline OHLC / stat readout shown beside the title. */
  readout?: ChartReadoutItem[];
  /** Right-aligned controls (timeframe buttons, etc.). */
  actions?: ReactNode;
  /**
   * Plot-area height in px. Pass `null` to let the plot flex-fill a definite-height parent.
   * @default 320
   */
  height?: number | null;
  children?: ReactNode;
  style?: CSSProperties;
}

export function ChartCard({ title, subtitle, readout, actions, height = 320, children, style = {} }: ChartCardProps) {
  const id = useId();
  return (
    <figure className="financial-chart" style={style} aria-labelledby={id}>
      <figcaption className="financial-chart-header">
        <div className="financial-chart-heading">
          <strong id={id}>{title}</strong>
          {subtitle && <div className="financial-chart-subtitle">{subtitle}</div>}
        </div>
        {readout && readout.length > 0 && (
          <dl className="financial-chart-readout">
            {readout.map(({ label, value, color }, index) => (
              <div key={index}>
                <dt>{label}</dt>
                <dd style={{ color }}>{value ?? VALUE_STATE_LABELS.unavailable}</dd>
              </div>
            ))}
          </dl>
        )}
        {actions && <div className="financial-chart-actions">{actions}</div>}
      </figcaption>
      <div className="financial-chart-plot" style={height == null ? { flex: 1 } : { height }}>
        {children}
      </div>
    </figure>
  );
}

ChartCard.displayName = "ChartCard";
