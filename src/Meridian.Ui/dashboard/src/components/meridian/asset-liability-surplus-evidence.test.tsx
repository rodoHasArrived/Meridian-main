import { fireEvent, render, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { AccountAssetLiabilityPanel } from "./account-asset-liability-panel";
import type { AlmSurplusAttribution, AssetLiabilityAnalysisResult, AssetLiabilityRunComparison } from "@/types/asset-liability.types";

const context = { asOf: "2027-01-01T00:00:00Z", settlementDate: "2027-01-01", knownAt: "2027-01-01T00:00:00Z" };
const run: AssetLiabilityAnalysisResult = {
  runId: "earlier", methodologyVersion: "alm-analysis-v5", scope: { tenantId: "t", companyId: "c", accountId: "account", bookId: "book", baseCurrency: "USD" },
  context, analysisStart: "2027-01-01", horizonEnd: "2029-01-01", holdingsBatchId: "batch", holdingsContentHash: "hash",
  liabilityProfileId: "synthetic", liabilityProfileVersion: "v1", liabilityProfileContentSha256: "abc", liabilityDiscount: null, assets: [], liabilities: [], ladders: [],
  economicPositions: [{ currency: "USD", assetValue: "30", liabilityValue: "100", surplus: "-70", fundingRatio: "0.3", assetDv01: "1", liabilityDv01: "1", netDv01: "0",
    assetDuration: null, liabilityDuration: null, durationGap: null, firstOrderSurplusChange: "0", scenarios: [], isComplete: true, issues: [],
    settledCash: "90", surplusIncludingCash: "20", fundingRatioIncludingCash: "1.2", assetConvexity: "25", liabilityConvexity: "41", symmetricShockSurplusChange: "-1.6" }],
  immunization: [], limitations: [], issues: [], isComplete: true, generatedAt: "2027-01-01T00:00:00Z"
};
const available: AlmSurplusAttribution = {
  methodologyVersion: "alm-surplus-attribution-v1", currency: "USD", isAvailable: true, includesSettledCash: true, surplusBase: "-50", surplusCompare: "-15", change: "35",
  effects: [{ effect: "LiabilitiesDue", amount: "100", detail: "1 base flow(s) due" }, { effect: "LiabilityRevision", amount: "-65", detail: "1 re-dated" }], notes: ["Order matters."]
};

async function openRun(comparison?: AssetLiabilityRunComparison, legacy = false) {
  const { settledCash: _cash, symmetricShockSurplusChange: _shock, ...older } = run.economicPositions[0];
  const analyze = vi.fn(async () => (legacy ? { ...run, economicPositions: [older] } : run));
  const compare = vi.fn(async () => comparison!);
  render(<AccountAssetLiabilityPanel bookId="book" accountId="account" asOf="2027-01-01" analyze={analyze} compare={compare} />);
  fireEvent.change(screen.getByLabelText(/Liability profile JSON/), { target: { value: '{"flows":[]}' } });
  fireEvent.change(screen.getByLabelText("Horizon end"), { target: { value: "2029-01-01" } });
  fireEvent.change(screen.getByLabelText("Asset spread widening (bp)"), { target: { value: "150" } });
  fireEvent.click(screen.getByRole("button", { name: "Analyze assets against liabilities" }));
  await screen.findByRole("region", { name: "Asset-liability analysis result" });
  if (comparison) {
    fireEvent.change(screen.getByLabelText("Compare with retained run ID"), { target: { value: "later" } });
    fireEvent.click(screen.getByRole("button", { name: "Compare retained runs" }));
    await screen.findByRole("region", { name: "Asset-liability run comparison" });
  }
  return { analyze, compare };
}

const comparisonWith = (surplusAttribution?: AlmSurplusAttribution[]): AssetLiabilityRunComparison => ({
  baseRunId: "earlier", compareRunId: "later", holdingsChanged: true, liabilityProfileChanged: true, discountBasisChanged: false, economicDateChanged: true, currencies: [], notes: [], surplusAttribution
});

describe("asset-liability surplus evidence", () => {
  it("sends the spread shock and shows cash-inclusive coverage beside the bond-only position", async () => {
    const { analyze } = await openRun();
    expect(analyze).toHaveBeenCalledWith("book", "account", expect.objectContaining({ assetSpreadWideningBps: "150" }), expect.any(Object));
    const table = screen.getByRole("table", { name: "Settled cash and convexity by currency" });
    expect(within(table).getByText("20")).toBeTruthy();
    expect(within(table).getByText("1.2")).toBeTruthy();
    expect(within(table).getByText("-1.6")).toBeTruthy();
  });

  it("omits the cash and convexity table for runs retained before those measures", async () => {
    await openRun(undefined, true);
    expect(screen.queryByRole("table", { name: "Settled cash and convexity by currency" })).toBeNull();
  });

  it("lists each additive effect behind a surplus change", async () => {
    const { compare } = await openRun(comparisonWith([available]));
    expect(compare).toHaveBeenCalledWith("book", "account", "earlier", "later", expect.any(Object));
    const table = screen.getByRole("table", { name: "USD surplus change attribution" });
    expect(within(table).getByText("Liabilities that fell due")).toBeTruthy();
    expect(within(table).getByText("-65")).toBeTruthy();
    expect(screen.getByText(/including settled cash -50 → -15 · change 35/)).toBeTruthy();
  });

  it("states why a change cannot be attributed instead of showing partial effects", async () => {
    await openRun(comparisonWith([{ ...available, isAvailable: false, change: null, effects: [], notes: ["The base run starts after the compared run."] }]));
    expect(screen.getByText("USD surplus change cannot be attributed")).toBeTruthy();
    expect(screen.getByText("The base run starts after the compared run.")).toBeTruthy();
    expect(screen.queryByRole("table", { name: "USD surplus change attribution" })).toBeNull();
  });
});
