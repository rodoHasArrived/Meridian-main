import type { StrategyPlotToolPayload } from "@/types";

// Independent synthetic records. Deliberately unrelated SVG coordinates make it
// possible to detect any substitution of display positions for source values.
export const retainedPlot = {
  analyticsEvidenceStatus: "Retained",
  tabs: [],
  studies: [
    {
      id: "run-1", title: "Mean Reversion FX", subtitle: "FX Majors",
      statusText: "Running", statusBadgeLabel: "PAPER", statusBadgeVariant: "paper",
      metricText: "Return +4.2%", noteText: "Primary paper candidate.", isActive: true
    },
    {
      id: "run-2", title: "Index Momentum", subtitle: "US Equities",
      statusText: "Completed", statusBadgeLabel: "BACKTEST", statusBadgeVariant: "research",
      metricText: "Return +1.9%", noteText: "Completed backtest run.", isActive: false
    }
  ],
  workspace: { points: [{ x: 561, y: 279, emphasis: true }], toolbarPills: [] },
  statistics: {
    distributionBars: [0, 3, 1],
    distributionSummary: "Source distribution",
    moments: [{ id: "mean", label: "Mean spread", value: "8.00 bps", benchmark: "Study window" }],
    regression: { equation: "y = 2x + 1", detailItems: ["Study regression"] },
    sampleRows: [{
      id: "sample-1", timestamp: "2026-04-24T14:30:00Z", spreadText: "8.125 bps",
      impliedVolText: "17.25%", zScoreText: "+0.42", signalText: "Neutral", tone: "default"
    }]
  }
} satisfies StrategyPlotToolPayload;
