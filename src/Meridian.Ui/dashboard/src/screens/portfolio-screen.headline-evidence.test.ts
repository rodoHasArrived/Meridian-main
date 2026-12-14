import { describe, expect, it } from "vitest";
import { withPortfolioMarkEvidence } from "@/screens/portfolio-screen.headline-evidence";
import type { MetricSnapshot } from "@/types";

const metrics: MetricSnapshot[] = [
  { id: "portfolio-total-exposure", label: "Total exposure", value: "$18,900.00", delta: "", tone: "default", freshness: "fresh" },
  { id: "portfolio-unrealized-pnl", label: "Unrealized P&L", value: "+$90.00", delta: "", tone: "success", freshness: "fresh" },
  { id: "portfolio-cash", label: "Cash", value: "$0.00", delta: "", tone: "default", freshness: "fresh" },
  { id: "portfolio-open-positions", label: "Open positions", value: "3", delta: "", tone: "default", freshness: "fresh" }
];
const current = { markFreshness: { reviewRequired: false } };
const needsReview = { markFreshness: { reviewRequired: true } };
const byId = (result: typeof metrics) => Object.fromEntries(result.map((metric) => [metric.id, metric]));

describe("withPortfolioMarkEvidence", () => {
  it("leaves the totals alone when every position's mark is current", () => {
    expect(withPortfolioMarkEvidence(metrics, [current, current, current], "fresh")).toEqual(metrics);
  });

  it("marks the valuation totals unverified and says how many marks need review", () => {
    const result = byId(withPortfolioMarkEvidence(metrics, [current, needsReview, needsReview], "fresh"));

    expect(result["portfolio-total-exposure"]).toMatchObject({ freshness: "unverified", delta: "2 of 3 marks need review" });
    expect(result["portfolio-unrealized-pnl"]).toMatchObject({ freshness: "unverified", delta: "2 of 3 marks need review" });
    // A count of positions does not depend on any mark.
    expect(result["portfolio-open-positions"]!.freshness).toBe("fresh");
    expect(result["portfolio-cash"]!.freshness).toBe("fresh");
  });

  it("words a single mark correctly", () => {
    const result = byId(withPortfolioMarkEvidence(metrics, [needsReview], "fresh"));
    expect(result["portfolio-total-exposure"]!.delta).toBe("1 of 1 mark needs review");
  });

  it("keeps independent P&L coverage and stale exposure evidence through a fresh reload", () => {
    const result = byId(withPortfolioMarkEvidence([
      { ...metrics[0], freshness: "stale", delta: "2 of 3 holdings valued · Stale · observed 2026-06-30T12:15:00Z" },
      { ...metrics[1], delta: "3 of 3 holdings valued" }
    ], [needsReview, current, current], "fresh"));

    expect(result["portfolio-total-exposure"]).toMatchObject({
      freshness: "stale", delta: "2 of 3 holdings valued · Stale · observed 2026-06-30T12:15:00Z · 1 of 3 marks needs review"
    });
    expect(result["portfolio-unrealized-pnl"]).toMatchObject({
      freshness: "unverified", delta: "3 of 3 holdings valued · 1 of 3 marks needs review"
    });
  });

  it("lowers every figure after a failed refresh, including figures with current marks", () => {
    expect(withPortfolioMarkEvidence(metrics, [current], "stale").every(metric => metric.freshness === "stale")).toBe(true);
  });

  it("never raises a stale payload's verdict", () => {
    const result = byId(withPortfolioMarkEvidence(metrics, [needsReview, current], "stale"));
    expect(result["portfolio-total-exposure"]!.freshness).toBe("stale");
  });
});
