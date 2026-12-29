// @vitest-environment node
import { describe, expect, it } from "vitest";
import { resolveDevFixture } from "@/lib/dev-fixtures";
import type { InstrumentCapabilityAvailabilityReport } from "@/types";
import type { AnalyticalClassificationCatalog, ClassifiedExposureReport } from "@/types/analytical-classifications";
import type { PortfolioWatchConditionCatalog } from "@/types/portfolio-watch-conditions";

describe("portfolio tool dev fixtures", () => {
  it("groups the sample exposure by the sample scheme without losing any of it", () => {
    const { schemes: [scheme] } = resolveDevFixture<AnalyticalClassificationCatalog>("/api/portfolio/classifications")!;
    const report = resolveDevFixture<ClassifiedExposureReport>(`/api/portfolio/classifications/${scheme.schemeId}/exposure`)!;

    expect(report.schemeRevision).toBe(scheme.current.revision);
    expect(report.buckets.map((bucket) => bucket.bucket)).toEqual(scheme.current.buckets);
    expect(report.buckets.reduce((total, bucket) => total + bucket.grossExposure, 0)).toBe(report.grossExposure);
    expect([...report.buckets.flatMap((bucket) => bucket.symbols), ...report.assignedSymbolsNotHeld].sort())
      .toEqual(scheme.current.assignments.map((assignment) => assignment.symbol).sort());
    expect(resolveDevFixture("/api/portfolio/classifications/another-scheme/exposure")).toBeUndefined();
  });

  it("offers a sample watch condition but never a sample evaluation", () => {
    const catalog = resolveDevFixture<PortfolioWatchConditionCatalog>("/api/portfolio/watch-conditions")!;
    expect(catalog.conditions).toHaveLength(1);
    expect(catalog.conditions[0].lastEvaluation).toBeNull();
    expect(catalog.metrics.map((metric) => metric.metric)).toContain(catalog.conditions[0].current.definition.metric);
    expect(resolveDevFixture("/api/portfolio/watch-conditions/evaluate")).toBeUndefined();
  });

  it("never presents a sample provider as available", () => {
    const report = resolveDevFixture<InstrumentCapabilityAvailabilityReport>("/api/providers/instrument-availability?instrumentType=equity")!;
    expect(report.instrumentTypes.map((item) => item.instrumentType)).toEqual(["Equity"]);
    expect(report.instrumentTypes[0].workflows.every((workflow) => workflow.state === "NotConfigured")).toBe(true);
    expect(report.limitations.join(" ")).toMatch(/sample data/i);
  });
});
