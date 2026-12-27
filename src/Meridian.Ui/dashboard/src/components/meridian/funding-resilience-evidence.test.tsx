import { fireEvent, render, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { AccountAssetLiabilityPanel } from "./account-asset-liability-panel";
import { FundingResilienceEvidence } from "./funding-resilience-evidence";
import type { AlmFundingResilience, AssetLiabilityAnalysisResult } from "@/types/asset-liability.types";

const funded: AlmFundingResilience = {
  methodologyVersion: "alm-funding-resilience-v1", currency: "USD", status: "Funded", headroom: "60", tightestDate: "2027-02-10",
  fundedWithoutReceipts: false, toleratedReceiptDelayDays: 15, toleratedProjectedIncreasePercent: "120", notes: ["1 payment(s) after the horizon are not covered."],
  holdings: [
    { securityId: "bond-b", receiptsInHorizon: "70", toleratedLossPercent: "85.7142", firstShortfallDate: "2027-02-10", largestShortfall: "10", isCritical: true },
    { securityId: "bond-a", receiptsInHorizon: "60", toleratedLossPercent: "100", firstShortfallDate: null, largestShortfall: null, isCritical: false }
  ]
};
const short: AlmFundingResilience = { methodologyVersion: "alm-funding-resilience-v1", currency: "EUR", status: "AlreadyShort", headroom: "-15000", tightestDate: "2027-01-11", holdings: [], notes: [] };
const incomplete: AlmFundingResilience = { methodologyVersion: "alm-funding-resilience-v1", currency: "GBP", status: "Unavailable", headroom: null, tightestDate: null, holdings: [], notes: [] };
const row = (table: HTMLElement, text: string) => within(table).getByText(text).closest("tr")!.textContent;

describe("FundingResilienceEvidence", () => {
  it("shows each limit and the holdings funding depends on", () => {
    render(<FundingResilienceEvidence rows={[funded, short, incomplete]} />);
    const limits = screen.getByRole("table", { name: "Funding headroom and tolerances" });
    expect(row(limits, "USD")).toMatch(/60.*2027-02-10.*15 days.*120%/);
    expect(row(limits, "EUR")).toMatch(/-15,000 · short.*None.*None/);
    expect(row(limits, "GBP")).toMatch(/Not available/);
    expect(row(limits, "GBP")).not.toMatch(/None|days/);
    const holdings = screen.getByRole("table", { name: "Funding reliance on each holding" });
    expect(row(holdings, "bond-b")).toMatch(/85.7142%.*Short from 2027-02-10, largest 10 USD/);
    expect(row(holdings, "bond-a")).toMatch(/100%.*Reserve still met/);
  });

  it("shows nothing for runs retained before the limits existed", () => {
    const { container } = render(<FundingResilienceEvidence rows={undefined} />);
    expect(container.textContent).toBe("");
  });

  it("sends further discount bases and names every basis used", async () => {
    const basis = { kind: "FlatAnnualEffectiveAssumption", curveId: null, curveVersionId: null, curveContentSha256: null, curveAsOf: null };
    const result = {
      runId: "run", methodologyVersion: "alm-analysis-v5", scope: { accountId: "account", bookId: "book" }, analysisStart: "2027-01-01", horizonEnd: "2028-01-01",
      liabilityProfileId: "p", liabilityProfileVersion: "v1", holdingsBatchId: "batch", assets: [], liabilities: [], ladders: [], economicPositions: [], immunization: [],
      limitations: [], issues: [], isComplete: true, fundingResilience: [funded],
      liabilityDiscount: { ...basis, currency: "USD", description: "Dollar rate", flatAnnualEffectiveRate: "0.1" },
      additionalLiabilityDiscounts: [{ ...basis, currency: "EUR", description: "Euro rate", flatAnnualEffectiveRate: "0.03" }]
    } as unknown as AssetLiabilityAnalysisResult;
    const analyze = vi.fn(async () => result);
    render(<AccountAssetLiabilityPanel bookId="book" accountId="account" asOf="2027-01-01" analyze={analyze} />);
    fireEvent.change(screen.getByLabelText(/Liability profile JSON/), { target: { value: '{"flows":[]}' } });
    fireEvent.change(screen.getByLabelText("Horizon end"), { target: { value: "2028-01-01" } });
    fireEvent.change(screen.getByLabelText(/discount bases for liabilities in other currencies/), { target: { value: "{}" } });
    fireEvent.click(screen.getByRole("button", { name: "Analyze assets against liabilities" }));
    expect((await screen.findByRole("alert")).textContent).toContain("must be an array");
    expect(analyze).not.toHaveBeenCalled();

    const euro = { flatAnnualEffectiveRate: "0.03", currency: "EUR", assumptionLabel: "Euro rate" };
    fireEvent.change(screen.getByLabelText(/discount bases for liabilities in other currencies/), { target: { value: JSON.stringify([euro]) } });
    fireEvent.click(screen.getByRole("button", { name: "Analyze assets against liabilities" }));
    await screen.findByRole("table", { name: "Funding headroom and tolerances" });
    expect(analyze).toHaveBeenCalledWith("book", "account", expect.objectContaining({ additionalLiabilityDiscounts: [euro] }), expect.any(Object));
    expect(screen.getByText(/discount USD Dollar rate; EUR Euro rate/)).toBeTruthy();
  });
});
