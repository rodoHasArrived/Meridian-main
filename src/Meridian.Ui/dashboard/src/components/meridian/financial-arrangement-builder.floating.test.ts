import { describe, expect, it } from "vitest";
import { type ArrangementDraft, toArrangementDefinition } from "./financial-arrangement-builder";
import type { FinancialArrangementTemplate } from "@/types/financial-arrangement.types";

const floatingLoan: FinancialArrangementTemplate = {
  templateId: "floating-rate-loan", title: "Floating-rate loan", description: "", floatingRate: true, repayments: ["Bullet"],
  calculableFees: ["Upfront"], allowsCalls: false, allowsPrepayment: true, allowsPuts: false, limitations: []
};

const draft: ArrangementDraft = {
  templateId: "floating-rate-loan", name: "Step-up floater", currency: "USD", startDate: "2026-01-01", maturityDate: "2027-01-01", principal: "100000",
  paymentMonths: "3", dayCount: "Thirty360", rateUnit: "Percent", fixedRate: "", indexName: " SYNTH-SOFR ", spread: "2", floor: "0", cap: "",
  floorCapBasis: "ReferenceRate", spreadStepDate: "2026-07-01", spreadStepRate: " 2.5 ", spreadStepReason: " Margin step-up ",
  fixingDate: "2026-01-01", fixingRate: "4", fixingSource: "synthetic-fixing-feed", repayment: "Bullet", interestOnlyPeriods: "", upfrontFee: "",
  firstCallDate: "", callPrice: "", chargeOpeningBalanceFee: false, openingBalanceFeeId: "", openingBalanceFeeRate: "",
  prepaymentPermitted: false, prepaymentFeeRate: "", perspective: "Lender"
};

describe("toArrangementDefinition floating terms", () => {
  it("states the chosen floor/cap basis and the spread step with its reason, exactly as entered", () => {
    expect(toArrangementDefinition(draft, floatingLoan).floating).toEqual({
      indexName: "SYNTH-SOFR", spread: "2", floor: "0", cap: null, floorCapBasis: "ReferenceRate",
      fixings: [{ resetDate: "2026-01-01", rate: "4", source: "synthetic-fixing-feed" }],
      spreadSteps: [{ effectiveDate: "2026-07-01", spread: "2.5", reason: "Margin step-up" }]
    });
  });

  it("keeps drafts saved before these terms on the all-in basis and without a spreadSteps member", () => {
    const legacy: ArrangementDraft = { ...draft, floorCapBasis: undefined, spreadStepDate: undefined, spreadStepRate: undefined, spreadStepReason: undefined };
    const floating = toArrangementDefinition(legacy, floatingLoan).floating;
    expect(floating?.floorCapBasis).toBe("AllInRate");
    expect(floating && "spreadSteps" in floating).toBe(false);
    expect("spreadSteps" in (toArrangementDefinition({ ...draft, spreadStepRate: "" }, floatingLoan).floating ?? {})).toBe(false);
  });
});
