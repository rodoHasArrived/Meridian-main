// Meridian "Concrete" chart primitives — SVG-based, responsive, token-driven (with hex fallbacks).
// Charts flex-fill their container: give the wrapper a definite height (see ChartCard).
export { ChartCard } from "./ChartCard";
export type { ChartCardProps, ChartReadoutItem } from "./ChartCard";

export type { ChartA11yProps, ChartAccessibleData } from "./chart-a11y";

export { CandleChart } from "./CandleChart";
export type { CandleChartProps, Candle, CandleOverlay } from "./CandleChart";

export { EquityCurve } from "./EquityCurve";
export type { EquityCurveProps, EquitySeries } from "./EquityCurve";

export { DrawdownChart } from "./DrawdownChart";
export type { DrawdownChartProps } from "./DrawdownChart";

export { Histogram } from "./Histogram";
export type { HistogramProps, HistogramBin } from "./Histogram";

export { DepthChart } from "./DepthChart";
export type { DepthChartProps, DepthLevel } from "./DepthChart";

export { CorrelationHeatmap } from "./CorrelationHeatmap";
export type { CorrelationHeatmapProps } from "./CorrelationHeatmap";

export { TimeSeriesChart } from "./TimeSeriesChart";
export type { TimeSeriesChartProps, TimeSeriesLine, TimeSeriesMarker, TimeSeriesPoint, TimeSeriesThreshold } from "./TimeSeriesChart";

export { DivergingBars, divergingBarsHeight } from "./DivergingBars";
export type { DivergingBarsProps, DivergingBarRow, DivergingBarSeries } from "./DivergingBars";

export { IntervalBar, intervalBarDomain } from "./IntervalBar";
export type { IntervalBarProps } from "./IntervalBar";

export { CoverageStrip, coverageStripHeight, coverageLevel } from "./CoverageStrip";
export type { CoverageStripProps, CoverageStripRow, CoverageStripCell, CoverageStripTick, CoverageLevel } from "./CoverageStrip";

export { ValueHeatmap, heatmapShade, heatmapDomain } from "./ValueHeatmap";
export type { ValueHeatmapProps, ValueHeatmapCell, ValueHeatmapScale } from "./ValueHeatmap";

export { CategoryBars } from "./CategoryBars";
export type { CategoryBar } from "./CategoryBars";

export { Sparkline } from "./Sparkline";
export type { SparklineProps } from "./Sparkline";

export {
  ChartSyncProvider,
  useChartSync,
  useChartCrosshairSync,
  nearestTimestampIndex
} from "./chart-sync";
export type { ChartSyncState, ChartSyncApi, ChartCrosshairSync } from "./chart-sync";

export { ComparisonPlate, PlateGrid } from "./ComparisonPlate";
export type { ComparisonPlateProps, PlateGridProps, PlateSpec } from "./ComparisonPlate";

export {
  SelectionCompareProvider,
  CompareToggle,
  CompareTray,
  CompareSheet,
  useSelectionCompare
} from "./SelectionCompare";
export type {
  SelectionCompareProviderProps,
  CompareItem,
  CompareToggleProps,
  CompareTrayProps,
  CompareSheetProps
} from "./SelectionCompare";
