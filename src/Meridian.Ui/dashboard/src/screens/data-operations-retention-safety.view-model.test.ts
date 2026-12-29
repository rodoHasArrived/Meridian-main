import { describe, expect, it } from "vitest";
import {
  buildHoldRequest,
  buildReceiptRows,
  buildRetentionPreviewMetrics,
  countDispositionDecisions,
  describeBlockingReference,
  describeHoldScope,
  dispositionDecisionLabel,
  dispositionDecisionTone,
  parseWhatIfDays,
  retentionAuthorityLabel
} from "@/screens/data-operations-retention-safety.view-model";
import type {
  MarketDataDispositionItem,
  MarketDataDispositionPreview,
  MarketDataPreservationHold
} from "@/types/market-data-lifecycle.types";

function item(decision: string, overrides: Partial<MarketDataDispositionItem> = {}): MarketDataDispositionItem {
  return {
    relativePath: "SPY/Trade/2024-01-02.jsonl",
    sizeBytes: 2048,
    lastWriteUtc: "2024-01-02T21:00:00Z",
    scope: { symbol: "SPY", eventType: "Trade", periodStart: "2024-01-02", periodEnd: "2024-01-02" },
    decision: decision as MarketDataDispositionItem["decision"],
    blockingReferences: [],
    explanation: "",
    fileFingerprint: "fp",
    ...overrides
  };
}

function preview(overrides: Partial<MarketDataDispositionPreview> = {}): MarketDataDispositionPreview {
  return {
    generatedAtUtc: "2026-12-07T12:00:00Z",
    policy: { retentionDays: 365, authority: "ImplicitDefault", explanation: "365 days is the maintenance sweep's built-in fallback." },
    cutoffUtc: "2025-12-07T12:00:00Z",
    holdRevision: 3,
    holdRegisterProblem: null,
    activeHoldCount: 1,
    coverage: [{ sourceName: "Retained backtests", status: "Complete", dependencyCount: 2, detail: null }],
    dependencyCoverageComplete: true,
    basisFingerprint: "basis-1",
    candidateCount: 3,
    truncated: false,
    eligibleCount: 1,
    eligibleBytes: 1024,
    blockedCount: 2,
    blockedBytes: 4096,
    items: [],
    limitations: [],
    ...overrides
  };
}

const hold: MarketDataPreservationHold = {
  holdId: "hold-1",
  reason: "Vendor price challenge",
  symbols: ["GLD"],
  from: "2024-01-01",
  to: "2024-03-31",
  eventTypes: [],
  placedBy: "ops-lead",
  placedAtUtc: "2026-12-01T09:00:00Z",
  releasedBy: null,
  releasedAtUtc: null,
  releaseReason: null
};

describe("retention safety view model", () => {
  it("labels the built-in fallback and what-if periods as not host-attested", () => {
    const fallback = buildRetentionPreviewMetrics(preview()).find((metric) => metric.id === "policy")!;
    expect(fallback.detail).toBe("Built-in fallback (not configured)");
    expect(fallback.tone).toBe("warning");

    const configured = buildRetentionPreviewMetrics(preview({ policy: { retentionDays: 90, authority: "HostConfiguration", explanation: "" } }))
      .find((metric) => metric.id === "policy")!;
    expect(configured.value).toBe("90 days");
    expect(configured.tone).toBe("default");
    expect(retentionAuthorityLabel("OperatorWhatIf")).toBe("What-if (not host policy)");
    expect(retentionAuthorityLabel("OrphanCleanup")).toBe("Orphan cleanup (not a retention period)");
  });

  it("reports incomplete dependency coverage, including the no-source case, as danger", () => {
    const none = buildRetentionPreviewMetrics(preview({ coverage: [], dependencyCoverageComplete: false })).find((metric) => metric.id === "coverage")!;
    expect(none.value).toBe("Incomplete");
    expect(none.tone).toBe("danger");
    expect(none.detail).toContain("No dependency source is registered");

    const partial = buildRetentionPreviewMetrics(preview({
      coverage: [
        { sourceName: "Retained backtests", status: "Unavailable", dependencyCount: 0, detail: "history unreadable" },
        { sourceName: "Working sets", status: "Complete", dependencyCount: 0, detail: null }
      ],
      dependencyCoverageComplete: false
    })).find((metric) => metric.id === "coverage")!;
    expect(partial.detail).toBe("1 of 2 dependency sources could not be read.");
  });

  it("counts decisions in host declaration order and treats unknown decisions as needing attention", () => {
    const counts = countDispositionDecisions([
      item("BlockedByRetainedDependency"),
      item("Eligible"),
      item("BlockedByRetainedDependency"),
      item("SomethingNew")
    ]);
    expect(counts.map((entry) => [entry.decision, entry.count])).toEqual([
      ["Eligible", 1],
      ["BlockedByRetainedDependency", 2],
      ["SomethingNew", 1]
    ]);
    expect(dispositionDecisionLabel("SomethingNew")).toBe("Unrecognised decision (SomethingNew)");
    expect(dispositionDecisionTone("SomethingNew")).toBe("danger");
    expect(dispositionDecisionTone("Eligible")).toBe("warning");
    expect(dispositionDecisionTone("BlockedByPreservationHold")).toBe("success");
  });

  it("links retained-backtest dependents to the run and names holds by their reason", () => {
    expect(describeBlockingReference("strategy-run:run 42", [hold])).toEqual({
      id: "strategy-run:run 42",
      label: "Retained backtest run",
      href: "/strategy/promotions?runId=run%2042"
    });
    expect(describeBlockingReference("hold-1", [hold])).toEqual({ id: "hold-1", label: "Hold: Vendor price challenge", href: null });
    expect(describeBlockingReference("working-set:abc", [hold])).toEqual({ id: "working-set:abc", label: "Other retained record", href: null });
  });

  it("requires a reason and an ordered date range before a hold is sent", () => {
    expect(buildHoldRequest({ reason: " ", symbols: "", from: "", to: "", eventTypes: "" })).toMatchObject({ ok: false });
    expect(buildHoldRequest({ reason: "x", symbols: "", from: "2024-03-01", to: "2024-01-01", eventTypes: "" }))
      .toEqual({ ok: false, error: "From must be on or before To." });
    expect(buildHoldRequest({ reason: "x", symbols: "", from: "03/01/2024", to: "", eventTypes: "" }))
      .toEqual({ ok: false, error: "From must be a date (YYYY-MM-DD)." });

    const built = buildHoldRequest({ reason: " Audit request ", symbols: "spy, qqq;SPY", from: "2024-01-01", to: "", eventTypes: "Trade" });
    expect(built).toEqual({
      ok: true,
      request: { reason: "Audit request", symbols: ["SPY", "QQQ"], from: "2024-01-01", to: null, eventTypes: ["Trade"] },
      scopeSummary: "SPY, QQQ · Trade · from 2024-01-01 onward"
    });
  });

  it("says plainly when a hold covers everything", () => {
    expect(describeHoldScope({ symbols: [], eventTypes: [], from: null, to: null })).toBe("every symbol · every event type · all dates");
    expect(describeHoldScope(hold)).toBe("GLD · every event type · 2024-01-01 to 2024-03-31");
  });

  it("marks only intent receipts without an outcome as interrupted and totals deleted bytes", () => {
    const policy = { retentionDays: 30, authority: "HostConfiguration" as const, explanation: "" };
    const rows = buildReceiptRows({
      totalReceipts: 3,
      interruptedReceiptIds: ["r-2"],
      receipts: [
        { schemaVersion: 1, receiptId: "r-2", executionId: "e-2", phase: "Intent", recordedAtUtc: "2026-12-07T02:00:00Z", policy, basisFingerprint: "b", holdRevision: 1, coverage: [], preservedCount: 4, files: [{ relativePath: "a", sizeBytes: 10, contentSha256: "aa", outcome: "Planned", detail: null }], note: "" },
        { schemaVersion: 1, receiptId: "r-1", executionId: "e-1", phase: "Outcome", recordedAtUtc: "2026-12-06T02:00:00Z", policy, basisFingerprint: "b", holdRevision: 1, coverage: [], preservedCount: 1, files: [
          { relativePath: "b", sizeBytes: 100, contentSha256: "bb", outcome: "Deleted", detail: null },
          { relativePath: "c", sizeBytes: 50, contentSha256: "cc", outcome: "Skipped", detail: "A hold appeared" }
        ], note: "" },
        { schemaVersion: 1, receiptId: "r-1", executionId: "e-1", phase: "Intent", recordedAtUtc: "2026-12-06T01:59:00Z", policy, basisFingerprint: "b", holdRevision: 1, coverage: [], preservedCount: 1, files: [], note: "" }
      ]
    });

    expect(rows.map((row) => [row.receiptId, row.phase, row.interrupted])).toEqual([
      ["r-2", "Intent", true],
      ["r-1", "Outcome", false],
      ["r-1", "Intent", false]
    ]);
    expect(rows[1].deletedCount).toBe(1);
    expect(rows[1].deletedBytes).toBe(100);
    expect(rows[1].policyLabel).toBe("30 days · Host configuration");
  });

  it("accepts a blank what-if as the host policy and refuses anything but whole days", () => {
    expect(parseWhatIfDays(" ")).toEqual({ ok: true, days: undefined });
    expect(parseWhatIfDays("30")).toEqual({ ok: true, days: 30 });
    expect(parseWhatIfDays("0")).toMatchObject({ ok: false });
    expect(parseWhatIfDays("1.5")).toMatchObject({ ok: false });
  });
});
