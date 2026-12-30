import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { FamilyOfficeHoldings } from "./family-office-holdings";
import type { FamilyAssetSummary } from "@/types/family-office.types";

const holding = (change: Partial<FamilyAssetSummary>): FamilyAssetSummary => ({
  assetId: "holding-1", entityId: "entity-1", accountId: "account-1", displayName: "Synthetic share", assetClass: "Equity",
  symbol: "XYZ", currency: "USD", quantity: 10, marketValue: 250, sourceSystem: "synthetic", asOfDate: "2026-11-30",
  evidenceCompleteness: "Complete", reconciliationStatus: "Reconciled", ...change
});

describe("Household holdings", () => {
  it("lists accrued interest beside the value, and only when a holding has it", () => {
    const { rerender } = render(<FamilyOfficeHoldings holdings={[holding({})]} accounts={[]} scopeKey="one" />);
    expect(screen.queryByRole("columnheader", { name: /accrued interest/i })).not.toBeInTheDocument();

    rerender(<FamilyOfficeHoldings scopeKey="one" accounts={[]}
      holdings={[holding({}), holding({ assetId: "holding-2", displayName: "Synthetic note", assetClass: "Bond", marketValue: 9950, accruedInterest: 125.5 })]} />);
    expect(screen.getByRole("columnheader", { name: /accrued interest/i })).toBeInTheDocument();
    expect(screen.getByText(/125\.50/)).toBeInTheDocument();
    expect(screen.getByText(/is not part of the value/)).toBeInTheDocument();
  });
});
