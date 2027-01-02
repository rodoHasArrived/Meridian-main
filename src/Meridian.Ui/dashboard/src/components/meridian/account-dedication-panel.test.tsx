import { fireEvent, render, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { AccountDedicationPanel } from "./account-dedication-panel";
import type { AssetLiabilityDedicationResult } from "@/types/asset-liability.types";

const profile = { profileId: "synthetic", name: "Synthetic obligations", version: "v1", source: "synthetic fixture", assumptions: [], flows: [
  { flowId: "y1", paymentDate: "2027-01-01", currency: "USD", amount: "500", basis: "Contractual", category: "Scheduled payment" }
] };
const base: AssetLiabilityDedicationResult = {
  runId: "dedication-1", methodologyVersion: "alm-dedication-v1", scope: { tenantId: "t", companyId: "c", accountId: "account", bookId: "book", baseCurrency: "USD" },
  context: { asOf: "2026-01-01T00:00:00Z", settlementDate: "2026-01-01", knownAt: "2026-01-01T00:00:00Z" }, currency: "USD",
  analysisStart: "2026-01-01", horizonEnd: "2028-01-01", holdingsBatchId: "batch", holdingsContentHash: "hash",
  liabilityProfileId: "synthetic", liabilityProfileVersion: "v1", liabilityProfileContentSha256: "abc", status: "Proposed",
  openingCash: "100", minimumReserve: "0", newMoney: "350", totalPurchaseCost: "450",
  purchases: [{ securityId: "bond-a", issuer: "Issuer A", face: "432.69", cost: "450", costShare: "1" }],
  candidates: [
    { securityId: "bond-a", issuer: "Issuer A", finalPaymentDate: "2027-01-01", costPer100: "100", priceSource: "Stated clean price 100 per 100", eligible: true, exclusionReason: null },
    { securityId: "callable", issuer: "Issuer C", finalPaymentDate: "2030-01-01", costPer100: "101", priceSource: "Stated clean price 101 per 100", eligible: false, exclusionReason: "Embedded exercise rights make its receipts contingent." }
  ],
  currentLedger: [
    { date: "2026-01-01", liabilityPayments: "0", existingReceipts: "0", proposedReceipts: "0", purchaseCost: "0", newMoney: "0", closingCash: "100", shortfall: "0" },
    { date: "2027-01-01", liabilityPayments: "500", existingReceipts: "50", proposedReceipts: "0", purchaseCost: "0", newMoney: "0", closingCash: "-350", shortfall: "350" }
  ],
  currentFirstShortfallDate: "2027-01-01", currentLargestShortfall: "350",
  proposedLedger: [{ date: "2027-01-01", liabilityPayments: "500", existingReceipts: "50", proposedReceipts: "450", purchaseCost: "0", newMoney: "0", closingCash: "0", shortfall: "0" }],
  solver: { name: "HiGHS", runtimeVersion: "1.16.0", status: "Optimal" },
  diagnostics: ["Minimum new money 350 USD at 2026-01-01; verified on a decimal cash ledger."], assumptions: [],
  limitations: ["The proposal is a hypothetical analysis. It carries no order authority and changes no holdings, journals or mandates."], issues: [],
  generatedAt: "2026-01-01T00:00:00Z"
};

function fill() {
  fireEvent.change(screen.getByLabelText(/Liability profile JSON/), { target: { value: JSON.stringify(profile).replace('"500"', '9007199254740993') } });
  fireEvent.change(screen.getByLabelText(/Settled opening cash JSON/), { target: { value: '[{"currency":"USD","amount":"100","source":"statement"}]' } });
  fireEvent.change(screen.getByLabelText(/Candidate bonds JSON/), { target: { value: '[{"securityId":"bond-a","cleanPricePer100":"100"},{"securityId":"callable","cleanPricePer100":"101"}]' } });
  fireEvent.change(screen.getByLabelText("Dedication horizon end"), { target: { value: "2028-01-01" } });
}

describe("AccountDedicationPanel", () => {
  it("sends hard limits as decimals and shows the current shortfall, proposal and candidate exclusions", async () => {
    const propose = vi.fn(async () => base);
    render(<AccountDedicationPanel bookId="book" accountId="account" asOf="2026-01-01" propose={propose} />);
    fill();
    fireEvent.change(screen.getByLabelText("Maximum share per issuer"), { target: { value: "0.6" } });
    fireEvent.change(screen.getByLabelText("New money available"), { target: { value: "1000" } });
    fireEvent.click(screen.getByRole("button", { name: "Find dedicated funding" }));

    await screen.findByText(/Proposal found/);
    expect(propose).toHaveBeenCalledWith("book", "account", expect.objectContaining({
      liabilities: { ...profile, flows: [{ ...profile.flows[0], amount: "9007199254740993" }] },
      currency: "USD", includeExistingHoldings: true, maxIssuerCostShare: "0.6", maxNewMoney: "1000", maxPurchaseCost: null,
      candidates: [{ securityId: "bond-a", cleanPricePer100: "100" }, { securityId: "callable", cleanPricePer100: "101" }]
    }), expect.anything());
    expect(screen.getByText(/first shortfall on 2027-01-01, largest 350/)).toBeTruthy();
    const purchases = screen.getByRole("table", { name: "Proposed purchases" });
    expect(within(purchases).getByText("Issuer A")).toBeTruthy();
    expect(screen.getByText(/No: Embedded exercise rights/)).toBeTruthy();
  });

  it("shows an infeasible mandate without any purchases", async () => {
    const propose = vi.fn(async () => ({ ...base, status: "Infeasible" as const, newMoney: null, totalPurchaseCost: null, purchases: [], proposedLedger: [],
      diagnostics: ["The stated limits cannot all hold. No proposal is published and no limit was relaxed.", "The issuer or security concentration limits block funding; the other limits could hold without them."] }));
    render(<AccountDedicationPanel bookId="book" accountId="account" asOf="2026-01-01" propose={propose} />);
    fill();
    fireEvent.click(screen.getByRole("button", { name: "Find dedicated funding" }));

    await screen.findByText(/Infeasible: the stated limits cannot all hold/);
    expect(screen.queryByRole("table", { name: "Proposed purchases" })).toBeNull();
    expect(screen.getByText(/concentration limits block funding/)).toBeTruthy();
  });

  it("rejects a non-decimal limit before calling the service", async () => {
    const propose = vi.fn(async () => base);
    render(<AccountDedicationPanel bookId="book" accountId="account" asOf="2026-01-01" propose={propose} />);
    fill();
    fireEvent.change(screen.getByLabelText("Purchase cost ceiling"), { target: { value: "lots" } });
    fireEvent.click(screen.getByRole("button", { name: "Find dedicated funding" }));

    expect(await screen.findByRole("alert")).toBeTruthy();
    expect(propose).not.toHaveBeenCalled();
  });
});
