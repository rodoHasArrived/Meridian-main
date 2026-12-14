import { combineMetricFreshness, resolveMetricDelta } from "@/lib/metric-trust";
import type { MetricFreshness, MetricSnapshot } from "@/types";

const VALUATION_METRIC_IDS = new Set(["portfolio-total-exposure", "portfolio-unrealized-pnl"]);

/**
 * The host supplies each total and its own valuation coverage. A missing assessment
 * warrants review, even when a holding retains P&L evidence. Keep both facts visible.
 */
export function withPortfolioMarkEvidence<T extends MetricSnapshot>(
  metrics: readonly T[],
  positions: readonly { markFreshness: { reviewRequired: boolean } }[],
  payloadFreshness: MetricFreshness
): T[] {
  const needingReview = positions.filter((position) => position.markFreshness.reviewRequired).length;
  const caption = `${needingReview} of ${positions.length} mark${positions.length === 1 ? "" : "s"} need${needingReview === 1 ? "s" : ""} review`;
  return metrics.map((metric) => {
    const review = needingReview > 0 && VALUATION_METRIC_IDS.has(metric.id);
    const freshness = combineMetricFreshness(metric.freshness, payloadFreshness, review ? "unverified" : null);
    const observation = metric.financialValue?.observedAtUtc;
    // The registry already captions a stale valuation. A later refresh failure can
    // also make a previously current amount stale without changing its observation.
    const retained = freshness === "stale" && metric.financialValue?.availability !== "Stale" && observation;
    const delta = review || retained
      ? [resolveMetricDelta(metric.delta, metric.baseline)?.text, retained && `Observed ${observation}`, review && caption].filter(Boolean).join(" · ")
      : metric.delta;
    return { ...metric, delta, freshness };
  });
}
