import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import type { AcquisitionCostEstimate } from "@/types";
import { BackfillModeledCost } from "./data-screen.backfill-quota";

const complete: AcquisitionCostEstimate = {
  providerId: "synthetic",
  planName: "Synthetic Standard",
  currency: "USD",
  billingPeriod: "monthly",
  usageUnit: "requests",
  verification: "user-configured",
  sourceUrl: null,
  planEffectiveFrom: null,
  planEffectiveTo: null,
  proposedRequests: 5000,
  unitsPerRequest: 1,
  proposedUnits: 5000,
  includedUnitsPerPeriod: 10000,
  unitsUsedBeforeAcquisition: 8000,
  usageSource: "operator-entered",
  usageAsOf: "2026-12-06T17:00:00Z",
  includedUnitsRemaining: 2000,
  unitsBeyondAllowanceMinimum: 3000,
  unitsBeyondAllowanceMaximum: 3000,
  overageAllowed: true,
  fixedFeePerPeriod: 100,
  overageUnitPrice: 0.01,
  incrementalCharge: 30,
  incrementalChargeLowerBound: 30,
  incrementalChargeUpperBound: 30,
  unpricedUnits: 0,
  modeledPeriodTotal: 130,
  modeledPeriodTotalKnownPortion: 130,
  exceedsPlanAllowance: true,
  mayExceedPlanAllowance: true,
  isComplete: true,
  assumptions: ["Modeled from the user-configured plan 'Synthetic Standard'; not a vendor invoice or quote."]
};

describe("BackfillModeledCost", () => {
  it("shows the incremental charge separately from the period total and labels it as modeled", () => {
    render(<BackfillModeledCost cost={complete} title="Modeled acquisition cost" />);

    expect(screen.getByText("$30.00")).toBeInTheDocument();
    expect(screen.getByText("$130.00")).toBeInTheDocument();
    expect(screen.getByText(/Operator-entered terms · Modeled estimate, not an invoice/)).toBeInTheDocument();
    expect(screen.queryByText(/Incomplete/)).not.toBeInTheDocument();
  });

  it("keeps unknown overage pricing visible instead of showing a zero charge", () => {
    render(<BackfillModeledCost title="Modeled acquisition cost" cost={{
      ...complete,
      overageUnitPrice: null,
      incrementalCharge: null,
      incrementalChargeLowerBound: 0,
      incrementalChargeUpperBound: null,
      unpricedUnits: 3000,
      modeledPeriodTotal: null,
      modeledPeriodTotalKnownPortion: 100,
      isComplete: false
    }} />);

    expect(screen.getByText("At least $0.00")).toBeInTheDocument();
    expect(screen.getByText("$100.00 known")).toBeInTheDocument();
    // Both the units beyond the allowance and the unpriced units are 3,000 requests.
    expect(screen.getAllByText("3,000 requests")).toHaveLength(2);
    expect(screen.getByText(/Incomplete: some pricing or usage inputs are unknown/)).toBeInTheDocument();
  });

  it("counts credits separately from requests and warns when a capped plan would be exceeded", () => {
    render(<BackfillModeledCost title="Modeled acquisition cost" cost={{
      ...complete,
      usageUnit: "credits",
      unitsPerRequest: 5,
      proposedRequests: 250,
      proposedUnits: 1250,
      overageAllowed: false,
      overageUnitPrice: null,
      incrementalCharge: 0,
      incrementalChargeUpperBound: 0,
      incrementalChargeLowerBound: 0
    }} />);

    expect(screen.getByText("1,250 credits (250 requests)")).toBeInTheDocument();
    expect(screen.getByText(/refuses usage beyond its allowance/)).toBeInTheDocument();
  });
});
