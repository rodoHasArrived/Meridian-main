import { describe, expect, it } from "vitest";
import {
  archiveIntegrityStatusLabel,
  archiveIntegrityStatusTone,
  describeArchivedScope,
  orderArchiveIntegrityItems,
  summarizeArchiveIntegrity
} from "@/screens/data-operations-archive-integrity.view-model";
import type { MarketDataArchiveIntegrityItem, MarketDataArchiveIntegrityReport } from "@/types/market-data-lifecycle.types";

function item(overrides: Partial<MarketDataArchiveIntegrityItem>): MarketDataArchiveIntegrityItem {
  return {
    logicalPath: "SPY/Trade/2024-01-02.jsonl",
    scope: { symbol: "SPY", eventType: "Trade", periodStart: "2024-01-02", periodEnd: "2024-01-02" },
    targetTier: "Warm",
    targetRelativePath: "warm/SPY/Trade/2024-01-02.jsonl.gz",
    receiptId: "r",
    archivedAtUtc: "2026-12-01T00:00:00Z",
    expectedSha256: "a",
    actualSha256: "a",
    sourceStillPresent: false,
    status: "Verified",
    explanation: "",
    ...overrides
  };
}

function report(overrides: Partial<MarketDataArchiveIntegrityReport>): MarketDataArchiveIntegrityReport {
  return {
    checkedAtUtc: "2026-12-10T00:00:00Z",
    totalReceipts: 0,
    archivedPartitionCount: 0,
    checkedCount: 0,
    truncated: false,
    verifiedCount: 0,
    missingCount: 0,
    alteredCount: 0,
    unreadableCount: 0,
    unverifiableCount: 0,
    items: [],
    failedTransitions: [],
    limitations: [],
    ...overrides
  };
}

describe("archive integrity view model", () => {
  it("never reports success when an archived copy is missing or changed", () => {
    const summary = summarizeArchiveIntegrity(report({ archivedPartitionCount: 3, checkedCount: 3, verifiedCount: 1, missingCount: 1, alteredCount: 1 }));

    expect(summary.tone).toBe("danger");
    expect(summary.headline).toBe("2 archived partitions no longer match what was archived");
    expect(summary.detail).toContain("1 missing, 1 changed since archived");
    expect(summary.detail).toContain("independent backup");
  });

  it("warns about failed migrations and unverified copies even when every checked archive matches", () => {
    const summary = summarizeArchiveIntegrity(report({
      archivedPartitionCount: 2, checkedCount: 2, verifiedCount: 1, unverifiableCount: 1,
      failedTransitions: [{ logicalPath: "X", sourceRelativePath: "hot/X", targetTier: "Warm", sourceRetained: true, recordedAtUtc: "2026-12-01T00:00:00Z", detail: null }]
    }));

    expect(summary.tone).toBe("warning");
    expect(summary.headline).toBe("1 verified; 1 migration did not complete, 1 copied without verification");
  });

  it("distinguishes nothing archived from everything verified", () => {
    expect(summarizeArchiveIntegrity(report({})).headline).toBe("No archived partitions recorded");
    const verified = summarizeArchiveIntegrity(report({ archivedPartitionCount: 5, checkedCount: 2, verifiedCount: 2, truncated: true }));
    expect(verified.tone).toBe("success");
    expect(verified.detail).toBe("2 of 5 archived partitions checked; older archives were not checked.");
  });

  it("orders problems before unverifiable copies before verified archives", () => {
    const ordered = orderArchiveIntegrityItems([
      item({ logicalPath: "ok", status: "Verified" }),
      item({ logicalPath: "unverified", status: "Unverifiable" }),
      item({ logicalPath: "gone", status: "Missing" })
    ]);

    expect(ordered.map((row) => row.logicalPath)).toEqual(["gone", "unverified", "ok"]);
  });

  it("labels each status and describes the partition by its market scope", () => {
    expect(archiveIntegrityStatusLabel("Altered")).toBe("Changed since archived");
    expect(archiveIntegrityStatusTone("Unreadable")).toBe("danger");
    expect(archiveIntegrityStatusTone("Unverifiable")).toBe("warning");
    expect(describeArchivedScope(item({}))).toBe("SPY Trade · 2024-01-02 · Warm tier");
    expect(describeArchivedScope(item({ scope: { symbol: null, eventType: null, periodStart: null, periodEnd: null } })))
      .toBe("Unidentified symbol · period unknown · Warm tier");
  });
});
