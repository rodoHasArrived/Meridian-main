import { fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import * as breakEvenApi from "@/lib/api/financial-arrangement-break-even.api";
import { breakEvenTerms, FinancialArrangementBreakEvenPanel } from "./financial-arrangement-break-even-panel";
import { toArrangementDefinition, type ArrangementDraft } from "./financial-arrangement-builder";
import type { FinancialArrangementBreakEven } from "@/types/financial-arrangement-break-even.types";
import type { FinancialArrangementDefinition, FinancialArrangementTemplate } from "@/types/financial-arrangement.types";

vi.mock("@/lib/api/financial-arrangement-break-even.api", () => ({
  solveFinancialArrangementBreakEven: vi.fn()
}));

const api = vi.mocked(breakEvenApi);
afterEach(() => vi.resetAllMocks());

const bullet = (name: string, fixedRate: string): FinancialArrangementDefinition => ({
  templateId: "fixed-rate-bullet", name, currency: "USD", startDate: "2026-01-01", maturityDate: "2028-01-01",
  principal: "100000", paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent", repayment: { kind: "Bullet" }, fixedRate
});
const baseline = bullet("Bank A 6%", "6");
const alternative = bullet("Bank B 5.5%", "5.5");

// Hand-worked (see the C# regression): 100,000 × 0.5% × (1/1.06 + 1/1.06²) = 916.6963 → 916.70.
const solved: FinancialArrangementBreakEven = {
  term: "UpfrontFee", unit: "USD", statedValue: "0", solvedValue: "916.70", changeFromStated: "916.70", asOfDate: "2026-01-01",
  discountRateFraction: "0.06", baselinePresentValue: "100000.00000000", alternativePresentValue: "99083.30366679",
  achievedPresentValue: "100000.00366679", residual: "0.00366679", tolerance: "0.02",
  solvedDefinition: { ...alternative, fees: [{ feeId: "break-even-upfront-fee", kind: "Upfront", basis: "FixedAmount", amount: "916.70" }] },
  solvedDefinitionHash: "abc", evaluations: 3, methodology: "Break-even equates discounted payments.",
  diagnostics: [{ code: "BreakEvenIsAnalytical", severity: "Info", field: "methodology", message: "Not a price, offer or fair value." }],
  isHypothetical: true, isFairValue: false, isSolved: true
};

describe("FinancialArrangementBreakEvenPanel", () => {
  it("renders nothing until a baseline and an alternative exist", () => {
    const { container } = render(<FinancialArrangementBreakEvenPanel alternatives={[baseline]} discountRate="6" rateUnit="Percent" />);
    expect(container).toBeEmptyDOMElement();
  });

  it("offers only the terms the alternative's own components support", () => {
    expect(breakEvenTerms(alternative)).toEqual(["FixedRate", "UpfrontFee"]);
    expect(breakEvenTerms({ ...alternative, fixedRate: null, floating: { indexName: "SOFR", spread: "2" } })).toEqual(["FloatingSpread", "UpfrontFee"]);
  });

  it("refuses to solve without a chosen term or a discount rate", () => {
    const { rerender } = render(<FinancialArrangementBreakEvenPanel alternatives={[baseline, alternative]} discountRate="6" rateUnit="Percent" />);
    fireEvent.click(screen.getByRole("button", { name: "Solve break-even" }));
    expect(screen.getByRole("alert")).toHaveTextContent("none is assumed");

    rerender(<FinancialArrangementBreakEvenPanel alternatives={[baseline, alternative]} discountRate="" rateUnit="Percent" />);
    fireEvent.change(screen.getByLabelText("Break-even term"), { target: { value: "UpfrontFee" } });
    fireEvent.click(screen.getByRole("button", { name: "Solve break-even" }));
    expect(screen.getByRole("alert")).toHaveTextContent("no default rate");
    expect(api.solveFinancialArrangementBreakEven).not.toHaveBeenCalled();
  });

  it("shows the solved fee with exact decimals and can add the solved terms to the comparison", async () => {
    api.solveFinancialArrangementBreakEven.mockResolvedValue(solved);
    const onAddSolved = vi.fn();
    const { container } = render(
      <FinancialArrangementBreakEvenPanel alternatives={[baseline, alternative]} discountRate="6" rateUnit="Percent" onAddSolved={onAddSolved} />);
    fireEvent.change(screen.getByLabelText("Break-even term"), { target: { value: "UpfrontFee" } });
    fireEvent.click(screen.getByRole("button", { name: "Solve break-even" }));

    expect(await screen.findByLabelText("Break-even value")).toHaveTextContent("Additional upfront fee: 916.70 USD");
    expect(api.solveFinancialArrangementBreakEven).toHaveBeenCalledWith(
      { baseline, alternative, term: "UpfrontFee", discountRate: "6", discountRateUnit: "Percent" },
      expect.objectContaining({ signal: expect.any(AbortSignal) }));
    expect(screen.getByText(/residual 0.00366679/)).toBeInTheDocument();
    expect(screen.getByText(/not an offer/)).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Add solved terms to comparison" }));
    expect(onAddSolved).toHaveBeenCalledWith(expect.objectContaining({
      name: "Bank B 5.5% (break-even additional upfront fee)",
      fees: [expect.objectContaining({ feeId: "break-even-upfront-fee", amount: "916.70" })]
    }));
    expect((await axe(container)).violations).toEqual([]);
  });

  it("shows refusals without a solved value", async () => {
    api.solveFinancialArrangementBreakEven.mockResolvedValue({
      ...solved, solvedValue: null, solvedDefinition: null, isSolved: false,
      diagnostics: [{ code: "BreakEvenNoNonnegativeFee", severity: "Error", field: "term", message: "No nonnegative upfront fee equalizes them." }]
    });
    render(<FinancialArrangementBreakEvenPanel alternatives={[baseline, alternative]} discountRate="6" rateUnit="Percent" onAddSolved={vi.fn()} />);
    fireEvent.change(screen.getByLabelText("Break-even term"), { target: { value: "UpfrontFee" } });
    fireEvent.click(screen.getByRole("button", { name: "Solve break-even" }));

    expect(await screen.findByText(/No nonnegative upfront fee/)).toBeInTheDocument();
    expect(screen.queryByLabelText("Break-even value")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Add solved terms to comparison" })).not.toBeInTheDocument();
  });
});

describe("payment-in-kind authoring", () => {
  const template: FinancialArrangementTemplate = {
    templateId: "fixed-rate-bullet", title: "Fixed-rate bullet", description: "", floatingRate: false, repayments: ["Bullet"],
    calculableFees: ["Upfront"], allowsCalls: true, allowsPrepayment: true, allowsCapitalizedInterest: true, limitations: []
  };
  const draft = (pikSharePercent: string, repayment: ArrangementDraft["repayment"] = "Bullet"): ArrangementDraft => ({
    templateId: "fixed-rate-bullet", name: "PIK note", currency: "usd", startDate: "2026-01-01", maturityDate: "2029-01-01", principal: "100000",
    paymentMonths: "12", dayCount: "Thirty360", rateUnit: "Percent", fixedRate: "10", indexName: "", spread: "", floor: "", cap: "",
    fixingDate: "", fixingRate: "", fixingSource: "", repayment, interestOnlyPeriods: "", upfrontFee: "", firstCallDate: "", callPrice: "",
    chargeOpeningBalanceFee: false, openingBalanceFeeId: "", openingBalanceFeeRate: "", prepaymentPermitted: false, prepaymentFeeRate: "",
    pikSharePercent, perspective: "Lender"
  });

  it("states the capitalized share as an exact percent string only when entered on a bullet", () => {
    expect(toArrangementDefinition(draft(" 50 "), template).capitalizedInterest).toEqual({ capitalizedSharePercent: "50" });
    expect(toArrangementDefinition(draft(""), template)).not.toHaveProperty("capitalizedInterest");
    expect(toArrangementDefinition(draft("50", "EqualPrincipal"), template)).not.toHaveProperty("capitalizedInterest");
    expect(toArrangementDefinition(draft("50"), { ...template, allowsCapitalizedInterest: false })).not.toHaveProperty("capitalizedInterest");
  });
});
