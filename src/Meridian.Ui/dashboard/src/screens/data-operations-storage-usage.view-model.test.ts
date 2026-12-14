import { describe, expect, it } from "vitest";
import { storageClassLabel, storageUsageRows, summarizeStorageUsage } from "@/screens/data-operations-storage-usage.view-model";
import type { StorageUsageReport } from "@/types/market-data-lifecycle.types";

function report(overrides: Partial<StorageUsageReport> = {}): StorageUsageReport {
  return {
    measuredAtUtc: "2026-12-14T12:00:00Z",
    totalBytes: 4096,
    totalFiles: 4,
    truncated: false,
    classes: [
      { informationClass: "MarketData", description: "md", bytes: 3072, files: 2, contributors: [{ name: "hot", bytes: 2048, files: 1 }, { name: "warm", bytes: 1024, files: 1 }] },
      { informationClass: "FinancialAndOperationalRecords", description: "records", bytes: 1024, files: 2, contributors: [{ name: "ledger", bytes: 1024, files: 2 }] },
      { informationClass: "WriteAheadLog", description: "wal", bytes: 0, files: 0, contributors: [] }
    ],
    marketData: {
      logicalPartitions: 1,
      multiTierPartitions: 1,
      additionalCopyBytes: 1024,
      byTier: [],
      byEventType: [],
      byAge: [],
      multiTierExamples: ["AAPL/Trade/2024-01-02.jsonl"]
    },
    limitations: [],
    ...overrides
  };
}

describe("storage usage view model", () => {
  it("lists classes with files, with their share and largest contributors", () => {
    const rows = storageUsageRows(report());
    expect(rows.map((row) => row.label)).toEqual(["Market data", "Financial and operational records"]);
    expect(rows[0]).toMatchObject({ bytesLabel: "3.0 KB", share: "75.0%", filesLabel: "2 files", contributors: "hot 2.0 KB · warm 1.0 KB" });
  });

  it("summarizes partitions in more than one tier without calling them duplicates of equal data", () => {
    const summary = summarizeStorageUsage(report());
    expect(summary.headline).toBe("4.0 KB in 4 files");
    expect(summary.detail).toContain("1 partition is stored in more than one tier (1.0 KB in additional copies)");
  });

  it("says totals are lower bounds when the measurement stopped early", () => {
    expect(summarizeStorageUsage(report({ truncated: true })).headline).toContain("lower bounds");
  });

  it("falls back to the host's class name for an unknown class", () => {
    expect(storageClassLabel("Something")).toBe("Something");
  });
});
