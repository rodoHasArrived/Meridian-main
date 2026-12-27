import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { ProviderProvenancePanel, serializeProviderProvenance } from "@/components/meridian/provider-provenance-panel";
import type { ProviderProvenanceReceipt } from "@/types/provider-provenance";

const receipt: ProviderProvenanceReceipt = {
  schemaVersion: 1,
  receiptId: "00000000-0000-0000-0000-000000000001",
  capability: "HistoricalBars",
  routingDecision: "Composite failover",
  providers: [{
    providerId: "polygon", environment: "Public", feedLabel: "Default historical feed", entitlementLabel: "Entitlement not reported",
    dataSemantics: "Provider-reported historical bars", priority: 1, requests: 1, responsesWithData: 1, unavailable: 0,
    emptyResponses: 0, staleResponses: 0, staleResponsesAccepted: 0, replayEvents: 0
  }],
  fallbackChain: ["polygon", "alpaca"],
  fallbackOccurred: false,
  validationProfile: { version: "historical-backfill/v1", crossValidation: true },
  request: { symbols: ["SPY"], withheldSymbolCount: 0, usesDiscoveredUniverse: false },
  startedUtc: "2026-12-15T00:00:00Z",
  completedUtc: "2026-12-15T00:00:01Z",
  dataSemantics: "Provider-reported historical bars",
  crossValidationResults: [
    {
      symbol: "SPY", sourceProviderId: "polygon", comparisonProviderId: "alpaca", status: "Discrepant",
      barsCompared: 5, discrepancies: 1, tolerancePercent: 0.1, barsToCompare: 5,
      samples: [{ sessionDate: "2026-12-14", sourceClose: 100, comparisonClose: 100.5, differenceBps: 49.88 }]
    },
    {
      symbol: "QQQ", sourceProviderId: "polygon", comparisonProviderId: "alpaca", status: "ComparisonFailed",
      barsCompared: 0, discrepancies: 0, tolerancePercent: 0.1, barsToCompare: 5, samples: []
    }
  ]
};

describe("ProviderProvenancePanel cross-validation", () => {
  it("shows each recorded comparison outcome without treating a failed comparison as agreement", () => {
    render(<ProviderProvenancePanel receipt={receipt} />);

    expect(screen.getByText("Cross-validation SPY · Discrepant")).toBeInTheDocument();
    expect(screen.getByText("Cross-validation QQQ · Comparison failed")).toBeInTheDocument();
    expect(screen.getByText("100 vs 100.5 (49.88 bps)")).toBeInTheDocument();
  });

  it("includes comparison outcomes in both exports", () => {
    const json = JSON.parse(serializeProviderProvenance(receipt, "json"));
    expect(json.crossValidationResults[0]).toMatchObject({
      symbol: "SPY", status: "Discrepant", discrepancies: 1,
      samples: [{ sessionDate: "2026-12-14", differenceBps: 49.88 }]
    });

    const text = serializeProviderProvenance(receipt, "txt");
    expect(text).toContain("Cross-validation SPY · Discrepant");
    expect(text).toContain("Largest sampled difference (bps vs midpoint)  49.88");
  });

  it("omits the section when validation did not run", () => {
    render(<ProviderProvenancePanel receipt={{ ...receipt, crossValidationResults: null }} />);

    expect(screen.queryByText(/Cross-validation SPY/)).not.toBeInTheDocument();
  });
});
