import { describe, expect, it } from "vitest";
import { type ArrangementDraft, toArrangementDefinition } from "./financial-arrangement-builder";
import type { FinancialArrangementTemplate } from "@/types/financial-arrangement.types";

const bullet: FinancialArrangementTemplate = {
  templateId: "fixed-rate-bullet", title: "Fixed-rate bullet", description: "", floatingRate: false, repayments: ["Bullet"],
  calculableFees: ["Upfront"], allowsCalls: true, allowsPrepayment: true, allowsPuts: true, limitations: []
};

const draft: ArrangementDraft = {
  templateId: "fixed-rate-bullet", name: "Puttable", currency: "usd", startDate: "2026-01-01", maturityDate: "2029-01-01", principal: "100000",
  paymentMonths: "12", dayCount: "Thirty360", rateUnit: "Percent", fixedRate: "6", indexName: "", spread: "", floor: "", cap: "",
  fixingDate: "", fixingRate: "", fixingSource: "", repayment: "Bullet", interestOnlyPeriods: "", upfrontFee: "", firstCallDate: "", callPrice: "",
  firstPutDate: "2027-01-01", putPrice: " 98.5 ", chargeOpeningBalanceFee: false, openingBalanceFeeId: "", openingBalanceFeeRate: "",
  prepaymentPermitted: false, prepaymentFeeRate: "", perspective: "Lender"
};

describe("toArrangementDefinition holder puts", () => {
  it("states a put only on a template that accepts puts, with the exact decimal text", () => {
    expect(toArrangementDefinition(draft, bullet).puts).toEqual([{ firstPutDate: "2027-01-01", cleanPricePercentOfPar: "98.5" }]);
    expect("puts" in toArrangementDefinition(draft, { ...bullet, allowsPuts: false })).toBe(false);
  });

  it("omits the term when no put date or price is entered, so earlier definitions keep their JSON", () => {
    expect("puts" in toArrangementDefinition({ ...draft, putPrice: "" }, bullet)).toBe(false);
    expect("puts" in toArrangementDefinition({ ...draft, firstPutDate: undefined, putPrice: undefined }, bullet)).toBe(false);
  });
});
