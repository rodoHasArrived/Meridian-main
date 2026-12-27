import { fireEvent, render, screen, within } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import type { AlmFundingStressCurrency, AlmStressMovement } from "@/types/asset-liability.types";
import { StressEvidence } from "./funding-stress-evidence";

const coupon: AlmStressMovement = {
  scenario: "Pressure", currency: "USD", flowId: "coupon", securityId: "note", basis: "Contractual",
  paymentDate: "2027-01-01", originalEffectiveDate: "2027-01-01", stressedEffectiveDate: "2027-01-11",
  originalAmount: "40", stressedAmount: "40", reason: "Receipt delayed"
};
const payment: AlmStressMovement = {
  ...coupon, flowId: "claim", securityId: null, paymentDate: "2027-01-05", originalEffectiveDate: "2027-01-05",
  stressedEffectiveDate: "2027-01-05", originalAmount: "-40", stressedAmount: "-40", reason: "Unchanged payment"
};
const projected: AlmStressMovement = {
  ...payment, flowId: "withdrawal", basis: "Projected", paymentDate: "2027-01-24", originalEffectiveDate: "2027-01-24",
  stressedEffectiveDate: "2027-01-20", originalAmount: "-50", stressedAmount: "-55", reason: "Accelerated and increased"
};
const row: AlmFundingStressCurrency = {
  currency: "USD", isComplete: true, closingLiquidity: "-65", firstShortfallDate: "2027-01-05", largestShortfall: "65",
  closingLiquidityChange: "-5", newShortfall: false, receiptsRemoved: 0, receiptsPushedBeyondHorizon: 0,
  liabilityFlowsStressed: 1, issues: [], movements: [coupon, payment, projected, {
    ...payment, flowId: "fee", originalAmount: "-10", stressedAmount: "-10",
    paymentDate: "2027-01-24", originalEffectiveDate: "2027-01-24", stressedEffectiveDate: "2027-01-24"
  }],
  reserveBreachEpisodes: [
    { breachDate: "2027-01-05", worstShortfallDate: "2027-01-05", worstShortfall: "40", status: "Recovered", recoveryDate: "2027-01-11" },
    { breachDate: "2027-01-20", worstShortfallDate: "2027-01-24", worstShortfall: "65", status: "Open", recoveryDate: null }
  ]
};

async function open(overrides: Partial<AlmFundingStressCurrency> = {}) {
  render(<StressEvidence scenario="Pressure" row={{ ...row, ...overrides }} />);
  fireEvent.click(screen.getByText(/Pressure · USD stress movements/));
  return screen.findByRole("combobox", { name: "Pressure · USD stress movements through date" });
}

describe("stress cash through an episode date", () => {
  it("clears a delay at recovery and isolates an increase when the base payment falls due", async () => {
    const select = await open();
    expect(within(select).getAllByRole("option")).toHaveLength(4);
    for (const [day, expected] of [["05", "-40"], ["11", "0"], ["20", "-55"], ["24", "-5"]]) {
      const date = "2027-01-" + day;
      fireEvent.change(select, { target: { value: date } });
      expect(screen.getByText(`Cash change through ${date} · ${expected} USD`)).toBeTruthy();
    }
    expect(within(screen.getByRole("row", { name: /withdrawal/ })).getByText("-5")).toBeTruthy();
    expect(screen.queryByText(/Missing at first breach/)).toBeNull();
  });

  it("keeps removal, unchanged short cash and decimal differences distinct", async () => {
    await open({ movements: [
      { ...coupon, stressedEffectiveDate: null, stressedAmount: null, reason: "Default" },
      { ...payment, flowId: "short", securityId: "short-note" },
      { ...payment, flowId: "large", basis: "Projected", originalAmount: "-9007199254740992.01", stressedAmount: "-9007199254740992.02" }
    ] });
    expect(screen.getByText("Cash change through 2027-01-05 · -40.01 USD")).toBeTruthy();
    expect(within(screen.getByRole("row", { name: /short-note/ })).getByText("0")).toBeTruthy();
  });

  it("withholds the total on partial evidence and preserves a dated unknown", async () => {
    await open({ isComplete: false, movements: [coupon, { ...payment, stressedAmount: null, originalAmount: null }] });
    expect(screen.getByText("Cash change through 2027-01-05 · Unavailable USD")).toBeTruthy();
    expect(within(screen.getByRole("row", { name: /claim/ })).getByText("Unavailable")).toBeTruthy();
  });

  it("does not infer a total when the base comparison is unavailable", async () => {
    await open({ closingLiquidityChange: null });
    expect(screen.getByText("Cash change through 2027-01-05 · Unavailable USD")).toBeTruthy();
  });

  it.each([{ currency: "EUR" }, { scenario: "Other" }])("refuses mixed scope %o", (change) => {
    render(<StressEvidence scenario="Pressure" row={{ ...row, movements: [{ ...coupon, ...change }] }} />);
    expect(screen.getByText(/does not match/)).toBeTruthy();
  });
});
