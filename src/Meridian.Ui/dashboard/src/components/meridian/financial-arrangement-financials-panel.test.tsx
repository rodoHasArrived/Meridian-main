import { saveValuationEvidence, verifyValuationEvidence } from "@/lib/api/financial-arrangement-valuation-evidence.api";
import { ValuationReplay } from "./financial-arrangement-valuation-evidence";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { axe } from "jest-axe";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as financialsApi from "@/lib/api/financial-arrangement-financials.api";
import { FinancialArrangementFinancialsPanel } from "./financial-arrangement-financials-panel";
import type { ArrangementAccountingPreview, ArrangementValuation } from "@/types/financial-arrangement-financials.types";
import type { FinancialArrangementDefinition } from "@/types/financial-arrangement.types";

vi.mock("@/lib/api/financial-arrangement-valuation-evidence.api", () => ({
  saveValuationEvidence: vi.fn(), verifyValuationEvidence: vi.fn()
}));
vi.mock("@/lib/api/financial-arrangement-financials.api", () => ({
  valueFinancialArrangement: vi.fn(), measureFinancialArrangementRisk: vi.fn(), previewFinancialArrangementAccounting: vi.fn()
}));
vi.mock("@/components/meridian/exact-curve-inputs", () => ({
  ExactCurveInputs: ({ onChange }: { onChange: (pins: unknown[]) => void }) =>
    <button type="button" onClick={() => onChange([{ role: "Discount", curveId: "c", curveVersionId: "v" }, { role: "SYNTH", curveId: "f", curveVersionId: "fv" }])}>Pin curves</button>
}));

const api = vi.mocked(financialsApi);
afterEach(() => { vi.restoreAllMocks(); vi.resetAllMocks(); });

const bond: FinancialArrangementDefinition = {
  templateId: "fixed-rate-bullet", name: "Bond", currency: "USD", startDate: "2026-01-01", maturityDate: "2028-01-01", principal: "100000", paymentMonths: 12, dayCount: "Thirty360",
  rateUnit: "Percent", repayment: { kind: "Bullet" }, fixedRate: "6", fees: [{ feeId: "upfront", kind: "Upfront", basis: "PercentOfOriginalPrincipal", amount: "1" }]
};
const valued: ArrangementValuation = {
  name: "Bond", currency: "USD", valuationDate: "2026-01-01", value: "101100", accruedInterest: "0", cleanValue: "101100", outstandingPrincipal: "100000", cleanPricePercentOfOutstanding: "101.1",
  cashDueOnValuationDate: "1000", undrawnCommitment: "0", discountCurve: { curveKey: "OIS", curveVersionId: "v", version: 3, asOf: "2026-01-01", contentSha256: "h" }, creditSpreadBps: "0", creditSpreadSource: "Desk",
  excludedValue: ["The issuer's call right: cash runs to maturity."],
  lines: [{ date: "2027-01-01", component: "Interest", componentId: "main", amount: "6000", discountFactor: "0.95", presentValue: "5700" }],
  risk: { dv01: "19.65", spreadDv01: "19.65", effectiveDuration: "1.94", spreadDuration: "1.94", convexity: "3.83", valueUp100: "99154.24", valueDown100: "103084.49", keyRates: [{ tenor: "2Y", date: "2028-01-01", dv01: "19.08" }] },
  diagnostics: [], methodology: "Discounted.", isCalculated: true, isCompleteEstimate: false
};
const accounted: ArrangementAccountingPreview = {
  policyReference: "Policy v1", nominalAnnualYield: "0.0654964153", initialCarryingAmount: "99000", totalEffectiveInterest: "13000", totalContractualInterest: "12000", totalAmortization: "1000", feesAsIncurred: "0",
  schedule: [{ periodStart: "2026-01-01", periodEnd: "2027-01-01", openingCarryingAmount: "99000", effectiveInterest: "6484.15", contractualInterest: "6000", amortization: "484.15", cashReceived: "6000", closingCarryingAmount: "99484.15", contractualPrincipal: "100000", unamortizedDeferral: "515.85" }],
  entries: [{ date: "2027-01-01", description: "Deferred fees amortized", lines: [{ accountRole: "UnamortizedDeferral", debit: "484.15", credit: "0", hasRegisteredRole: false }, { accountRole: "LoanInterestIncome", debit: "0", credit: "484.15", hasRegisteredRole: true }] }],
  unresolved: ["Approval of the named accounting policy."], diagnostics: [], methodology: "Amortized cost.", isCalculated: true
};
const set = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

describe("FinancialArrangementFinancialsPanel", () => {
  it("saves the exact verified blob for the same pins, spread and date as the displayed value", async () => {
    const blob = new Blob(['{"contentHash":"synthetic"}']);
    api.valueFinancialArrangement.mockResolvedValue(valued);
    vi.mocked(saveValuationEvidence).mockResolvedValue(blob);
    const create = vi.fn(() => "blob:valuation");
    Object.defineProperty(URL, "createObjectURL", { configurable: true, value: create });
    Object.defineProperty(URL, "revokeObjectURL", { configurable: true, value: vi.fn() });
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => undefined);
    render(<FinancialArrangementFinancialsPanel definition={bond} />);
    set("Valuation date", "2026-01-01");
    set("Credit spread", "0");
    set("Credit spread source", "Desk");
    fireEvent.click(screen.getByRole("button", { name: "Pin curves" }));
    fireEvent.click(screen.getByRole("button", { name: "Value and measure risk" }));
    fireEvent.click(await screen.findByRole("button", { name: "Recalculate and download valuation evidence" }));
    await waitFor(() => expect(create).toHaveBeenCalledWith(blob));
    expect(vi.mocked(saveValuationEvidence).mock.calls[0][0]).toEqual(api.valueFinancialArrangement.mock.calls[0][0]);
  });

  it("replays the original bytes separately from the draft and suppresses stale estimates after a refusal", async () => {
    vi.mocked(verifyValuationEvidence).mockResolvedValueOnce({ content: { valuation: valued, methodVersion: "v1" }, contentHash: "h" })
      .mockRejectedValueOnce(new Error("Invalid package"));
    render(<ValuationReplay />);
    const open = (raw: string) => {
      const file = new File([raw], "value.json");
      Object.defineProperty(file, "text", { value: async () => raw });
      fireEvent.change(screen.getByLabelText("Open valuation evidence"), { target: { files: [file] } });
    };
    const raw = '{"value":"9007199254740993.00000001"}';
    open(raw);
    expect(await screen.findByText(/Reproduced partial estimate/)).toHaveTextContent("101,100 USD");
    expect(vi.mocked(verifyValuationEvidence).mock.calls[0][0]).toBe(raw);
    expect(screen.getByText(/Excluded/)).toHaveTextContent("issuer's call right");
    expect(screen.getByRole("table", { name: "Reproduced discounted payments" })).toHaveTextContent("5,700");
    expect((await axe(document.body)).violations).toEqual([]);
    open("{}");
    await screen.findByRole("alert");
    expect(screen.queryByText(/Reproduced partial estimate/)).toBeNull();
  });

  it("needs a stated spread and discount curve, then names what the value leaves out", async () => {
    api.valueFinancialArrangement.mockResolvedValue(valued);
    render(<FinancialArrangementFinancialsPanel definition={bond} />);
    set("Valuation date", "2026-01-01");
    fireEvent.click(screen.getByRole("button", { name: "Value and measure risk" }));
    expect(screen.getByRole("alert")).toHaveTextContent("even when it is 0");
    set("Credit spread", " 0 ");
    set("Credit spread source", "Desk");
    fireEvent.click(screen.getByRole("button", { name: "Value and measure risk" }));
    expect(screen.getByRole("alert")).toHaveTextContent("exactly one curve");
    expect(api.valueFinancialArrangement).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Pin curves" }));
    fireEvent.click(screen.getByRole("button", { name: "Value and measure risk" }));

    expect(await screen.findByLabelText("Discounted value")).toHaveTextContent("Partial value 101,100 USD");
    expect(screen.getByLabelText("Value not included")).toHaveTextContent("call right");
    expect(screen.getByLabelText("Rate and spread risk")).toHaveTextContent("DV01 19.65");
    expect(api.valueFinancialArrangement.mock.calls[0][0]).toEqual({
      definition: bond, valuationDate: "2026-01-01", basis: { discountCurve: { benchmarkKey: "Discount", curveId: "c", curveVersionId: "v" }, creditSpreadBps: "0", creditSpreadSource: "Desk" },
      curvePins: null, keyRateTenorsYears: [1, 2, 3, 5, 7, 10]
    });
    expect((await axe(document.body)).violations).toEqual([]);
    set("Credit spread", "50");
    expect(screen.queryByLabelText("Discounted value")).toBeNull();
  });

  it("sends forward pins only for a floating loan and measures the compared arrangements together", async () => {
    const floater: FinancialArrangementDefinition = { ...bond, templateId: "floating-rate-loan", fixedRate: null, floating: { indexName: "SYNTH", spread: "2" } };
    api.measureFinancialArrangementRisk.mockResolvedValue({
      arrangements: [], diagnostics: [], methodology: "", isComplete: true,
      currencies: [{ currency: "USD", netValue: "1", netDv01: "2", netSpreadDv01: "3", lentOutstanding: "400000", borrowedOutstanding: "0", undrawnCommitmentToLend: "0", largestLendingSharePercent: "75", lendingMaturities: [{ year: 2028, principal: "400000", sharePercent: "100" }], borrowingMaturities: [] }]
    });
    render(<FinancialArrangementFinancialsPanel definition={bond} others={[bond, floater]} />);
    set("Valuation date", "2026-01-01"); set("Credit spread", "25"); set("Credit spread source", "Desk");
    fireEvent.click(screen.getByRole("button", { name: "Pin curves" }));
    fireEvent.click(screen.getByRole("button", { name: "Measure the 2 added to comparison together" }));
    expect(await screen.findByRole("table", { name: "Risk by currency" })).toHaveTextContent("75");
    expect(screen.getByRole("table", { name: "Principal maturities by year" })).toHaveTextContent("2028");
    const sent = api.measureFinancialArrangementRisk.mock.calls[0][0];
    expect(sent.map((row) => row.curvePins)).toEqual([null, [{ benchmarkKey: "SYNTH", curveId: "f", curveVersionId: "fv" }]]);
  });

  it("asks for the policy and every fee's treatment before showing amortized cost", async () => {
    api.previewFinancialArrangementAccounting.mockResolvedValue(accounted);
    render(<FinancialArrangementFinancialsPanel definition={bond} />);
    const preview = () => fireEvent.click(screen.getByRole("button", { name: "Preview amortized cost" }));
    preview();
    expect(screen.getByRole("alert")).toHaveTextContent("policy and version");
    set("Accounting policy and version", " Policy v1 ");
    preview();
    expect(screen.getByRole("alert")).toHaveTextContent("No treatment is assumed");
    set("Recognize fee upfront", "EffectiveInterest");
    preview();
    expect(await screen.findByRole("table", { name: "Amortized cost schedule" })).toHaveTextContent("6,484.15");
    expect(screen.getByRole("table", { name: "Illustrative entries" })).toHaveTextContent("no account role yet");
    expect(screen.getByLabelText("Unresolved accounting matters")).toHaveTextContent("Approval");
    expect(api.previewFinancialArrangementAccounting.mock.calls[0][0]).toEqual({ definition: bond, policyReference: "Policy v1", feeElections: [{ feeId: "upfront", treatment: "EffectiveInterest" }] });
    set("Recognize fee upfront", "AsIncurred");
    await waitFor(() => expect(screen.queryByRole("table", { name: "Amortized cost schedule" })).toBeNull());
  });
});
