import { describe, expect, it } from "vitest";
import {
  archiveRetrievalReadinessLabel,
  buildArchiveRetrievalRequest,
  canOfferArchiveRetrieval,
  describeArchiveRetrievalResult
} from "@/screens/data-operations-archive-retrieval.view-model";
import type {
  MarketDataArchiveIntegrityItem,
  MarketDataArchiveRetrievalPreview,
  MarketDataArchiveRetrievalResult
} from "@/types/market-data-lifecycle.types";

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

const preview: MarketDataArchiveRetrievalPreview = {
  preparedAtUtc: "2026-12-10T00:00:00Z",
  logicalPath: "SPY/Trade/2024-01-02.jsonl",
  scope: null,
  receiptId: "r1",
  archivedAtUtc: null,
  archiveTier: "Warm",
  archiveRelativePath: "warm/SPY/Trade/2024-01-02.jsonl.gz",
  archiveBytes: 1,
  destinationTier: "Hot",
  destinationRelativePath: "hot/SPY/Trade/2024-01-02.jsonl",
  expectedSha256: "a",
  actualSha256: "a",
  readiness: "Retrievable",
  canRetrieve: true,
  explanation: "",
  limitations: []
};

describe("archive retrieval view model", () => {
  it("offers retrieval only for a verified archive whose original is gone", () => {
    expect(canOfferArchiveRetrieval(item({}))).toBe(true);
    expect(canOfferArchiveRetrieval(item({ sourceStillPresent: true }))).toBe(false);
    expect(canOfferArchiveRetrieval(item({ status: "Altered" }))).toBe(false);
    expect(canOfferArchiveRetrieval(item({ status: "Unverifiable" }))).toBe(false);
    expect(canOfferArchiveRetrieval(item({ status: "Missing" }))).toBe(false);
  });

  it("builds a request only with a reason, a receipt and a retrievable preview", () => {
    expect(buildArchiveRetrievalRequest(preview, "  audit  ")).toEqual({
      logicalPath: "SPY/Trade/2024-01-02.jsonl", expectedReceiptId: "r1", reason: "audit"
    });
    expect(buildArchiveRetrievalRequest(preview, "   ")).toBeNull();
    expect(buildArchiveRetrievalRequest({ ...preview, canRetrieve: false }, "audit")).toBeNull();
    expect(buildArchiveRetrievalRequest({ ...preview, receiptId: null }, "audit")).toBeNull();
  });

  it("labels readiness and describes outcomes without claiming success on refusal", () => {
    expect(archiveRetrievalReadinessLabel("ArchiveAltered")).toBe("Archive changed since archived");
    expect(archiveRetrievalReadinessLabel("Something new")).toBe("Something new");
    const base: MarketDataArchiveRetrievalResult = {
      status: "Retrieved", retrievalId: "x", destinationRelativePath: "hot/SPY/Trade/2024-01-02.jsonl",
      materializedSha256: "a", materializedBytes: 1, explanation: "Kept.", assessment: preview
    };
    expect(describeArchiveRetrievalResult(base).tone).toBe("success");
    expect(describeArchiveRetrievalResult({ ...base, status: "StalePreview" }).tone).toBe("warning");
    expect(describeArchiveRetrievalResult({ ...base, status: "Refused" }).title).toContain("nothing was written");
    expect(describeArchiveRetrievalResult({ ...base, status: "Failed" }).tone).toBe("danger");
  });
});
