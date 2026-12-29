import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import * as arrangementApi from "@/lib/api/financial-arrangement.api";
import { FinancialArrangementBuilder, toArrangementDefinition, type ArrangementDraft } from "./financial-arrangement-builder";
import type { FinancialArrangementPreview, FinancialArrangementTemplate } from "@/types/financial-arrangement.types";

vi.mock("@/lib/api/financial-arrangement.api", () => ({
  listFinancialArrangementTemplates: vi.fn(),
  previewFinancialArrangement: vi.fn(),
  compareFinancialArrangements: vi.fn(),
  previewFinancialArrangementCallScenarios: vi.fn(),
  listFinancialArrangementFixingRequirements: vi.fn()
}));

const api = vi.mocked(arrangementApi);
afterEach(() => vi.resetAllMocks());

const templates: FinancialArrangementTemplate[] = [
  { templateId: "fixed-rate-bullet", title: "Fixed-rate bullet (bond or loan)", description: "", floatingRate: false, repayments: ["Bullet"], calculableFees: ["Upfront"], allowsCalls: true, allowsPrepayment: false, limitations: ["Hypothetical only: nothing is created."] },
  { templateId: "fixed-rate-amortizing-loan", title: "Amortizing loan", description: "", floatingRate: false, repayments: ["EqualPrincipal", "ExplicitSchedule"], calculableFees: ["Upfront", "AnnualOpeningBalance"], allowsCalls: false, allowsPrepayment: true, limitations: [] },
  { templateId: "floating-rate-loan", title: "Floating-rate loan", description: "", floatingRate: true, repayments: ["Bullet", "EqualPrincipal"], calculableFees: ["Upfront"], allowsCalls: false, allowsPrepayment: true, limitations: [] }
];

const calculated = (name: string): FinancialArrangementPreview => ({
  definition: { templateId: "fixed-rate-bullet", name, currency: "USD", startDate: "2026-01-01", maturityDate: "2028-01-01", principal: "100000", paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent", repayment: { kind: "Bullet" }, fixedRate: "6" },
  definitionHash: "hash-1", asOfDate: "2026-01-01", diagnostics: [],
  capabilities: [{ capability: "Accounting", level: "Unsupported", reason: "No accounting policy is attached." }],
  cashFlows: [
    { date: "2027-01-01", component: "Interest", componentId: "main", amount: "6000", accrualStart: "2026-01-01", accrualEnd: "2027-01-01", openingBalance: "100000", closingBalance: "100000", rateBasis: "FixedContractRate" },
    { date: "2028-01-01", component: "Principal", componentId: "main", amount: "100000", accrualStart: null, accrualEnd: null, openingBalance: "100000", closingBalance: "0", rateBasis: "FinalRepayment" }
  ],
  totals: { interest: "12000", capitalizedInterest: "0", principal: "100000", fees: "0", totalPayments: "112000", finalBalance: "0", weightedAverageLifeYears: "2", firstPaymentDate: "2027-01-01", lastPaymentDate: "2028-01-01" },
  engineResult: null, assumptions: [], isHypothetical: true, isPostable: false, grantsTransactionAuthority: false, isValid: true, isCalculated: true
});

async function fillBullet() {
  render(<FinancialArrangementBuilder />);
  await screen.findByRole("option", { name: "Fixed-rate bullet (bond or loan)" });
  fireEvent.change(screen.getByLabelText("Start date"), { target: { value: "2026-01-01" } });
  fireEvent.change(screen.getByLabelText("Maturity date"), { target: { value: "2028-01-01" } });
  fireEvent.change(screen.getByLabelText("Principal"), { target: { value: "100000" } });
  fireEvent.change(screen.getByLabelText("Fixed rate"), { target: { value: "6" } });
}

describe("FinancialArrangementBuilder", () => {
  it("sends explicit rate units and shows component cash, totals and the capability statement", async () => {
    api.listFinancialArrangementTemplates.mockResolvedValue(templates);
    api.previewFinancialArrangement.mockResolvedValue(calculated("Hypothetical arrangement"));
    await fillBullet();
    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));

    await screen.findByLabelText("Arrangement totals");
    const request = api.previewFinancialArrangement.mock.calls[0][0];
    expect(request.definition).toMatchObject({ templateId: "fixed-rate-bullet", rateUnit: "Percent", fixedRate: "6", principal: "100000", floating: null, repayment: { kind: "Bullet" } });
    expect(screen.getByLabelText("Arrangement totals")).toHaveTextContent("net payments 112,000");
    const download = screen.getByRole("link", { name: "Download arrangement definition" });
    expect(download).toHaveAttribute("download", "financial-arrangement.json");
    expect(JSON.parse(decodeURIComponent(download.getAttribute("href")!.split(",")[1]))).toEqual(request.definition);
    expect(screen.getByLabelText("Capability assessment")).toHaveTextContent("Unsupported Accounting");
    expect(screen.getByLabelText("Arrangement evidence")).toHaveTextContent("not postable");
    expect((await axe(document.body)).violations).toEqual([]);
  });

  it("rolls a holiday payment independently, displays source coverage and clears old cash on an accrual edit", async () => {
    api.listFinancialArrangementTemplates.mockResolvedValue(templates);
    const preview = calculated("Synthetic holiday");
    preview.cashFlows[0].date = "2027-01-04";
    preview.engineResult = {
      isCalculated: true, isPostable: false, events: [], exerciseCalculations: [], exerciseEligibility: [], blockers: [],
      evidence: {
        engineVersion: "test", mappingVersion: "", prepaymentVersion: "", kernelVersion: "", inputHash: "", outputHash: "",
        sourceTermsHash: "", sourceVersion: "", hasContractOverride: false, curves: [],
        calendars: [{ calendarId: "SYN", coverageStart: "2026-01-01", coverageEnd: "2028-01-03", sourceCoverageStart: "2026-01-01", sourceCoverageEnd: "2027-12-31" }],
        warnings: ["CalendarCoverageExceeded:SYN:2026-01-01:2028-01-03"]
      }
    };
    api.previewFinancialArrangement.mockResolvedValue(preview);
    await fillBullet();
    const submit = screen.getByRole("button", { name: "Preview cash flows" });
    fireEvent.change(screen.getByLabelText("Business-day convention"), { target: { value: "Following" } });
    fireEvent.click(submit);
    expect(await screen.findByRole("alert")).toHaveTextContent("Name the installed payment calendar");
    expect(api.previewFinancialArrangement).not.toHaveBeenCalled();
    fireEvent.change(screen.getByLabelText("Payment calendar IDs"), { target: { value: "SYN" } });
    fireEvent.change(screen.getByLabelText("Accrual boundaries"), { target: { value: "false" } });
    fireEvent.click(submit);
    expect(await screen.findByLabelText("Resolved payment calendars")).toHaveTextContent("source coverage 2026-01-01 to 2027-12-31");
    expect(screen.getByRole("alert")).toHaveTextContent("Holiday coverage is incomplete");
    expect(screen.getByLabelText("Arrangement contractual cash flows")).toHaveTextContent("2027-01-04");
    expect(screen.getByLabelText("Arrangement contractual cash flows")).toHaveTextContent("2026-01-01 to 2027-01-01");
    expect(api.previewFinancialArrangement.mock.calls[0][0].definition.conventions).toMatchObject({
      paymentCalendars: ["SYN"], businessDayConvention: "Following", accrualAdjusted: false, paymentLagBusinessDays: null
    });
    fireEvent.change(screen.getByLabelText("Accrual boundaries"), { target: { value: "true" } });
    expect(screen.queryByLabelText("Arrangement totals")).toBeNull();
    fireEvent.change(screen.getByLabelText("Payment lag (business days)"), { target: { value: "2" } });
    fireEvent.click(submit);
    await screen.findByLabelText("Arrangement totals");
    expect(api.previewFinancialArrangement.mock.calls[1][0].definition.conventions).toMatchObject({ accrualAdjusted: true, paymentLagBusinessDays: 2 });
  });

  it.each([
    ["SYN, syn", "0", "only once"], ["SYN,", "2", "Enter calendar IDs"], ["WEEKENDS", "1.5", "whole payment lag"],
    ["WEEKENDS", "3661", "whole payment lag"], ["", "1", "Name the installed payment calendar"]
  ])("blocks an invalid calendar or lag (%s, %s) before submission", async (ids, lag, problem) => {
    api.listFinancialArrangementTemplates.mockResolvedValue(templates);
    await fillBullet();
    fireEvent.change(screen.getByLabelText("Payment calendar IDs"), { target: { value: ids } });
    fireEvent.change(screen.getByLabelText("Payment lag (business days)"), { target: { value: lag } });
    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(problem);
    expect(api.previewFinancialArrangement).not.toHaveBeenCalled();
  });

  it("shows floating terms only for the floating template and keeps the fixing provenance", async () => {
    api.listFinancialArrangementTemplates.mockResolvedValue(templates);
    render(<FinancialArrangementBuilder />);
    await screen.findByRole("option", { name: "Floating-rate loan" });
    expect(screen.queryByLabelText("Reference index")).toBeNull();
    fireEvent.change(screen.getByLabelText("Template"), { target: { value: "floating-rate-loan" } });
    expect(screen.queryByLabelText("Fixed rate")).toBeNull();
    expect(screen.getByLabelText("Fixing source")).toBeInTheDocument();
  });

  it("authors a recurring fee only on an eligible template and explains the returned period charge", async () => {
    api.listFinancialArrangementTemplates.mockResolvedValue(templates);
    const preview = calculated("Amortizing offer");
    preview.cashFlows = [{
      date: "2027-01-01", component: "Fee", componentId: "servicing", amount: "1000",
      accrualStart: "2026-01-01", accrualEnd: "2027-01-01", openingBalance: "100000", closingBalance: null,
      rateBasis: "AnnualRateOnLoanAccrualPeriods",
      feeAccrual: { periodId: "first", annualRate: "1", rateUnit: "Percent", dayCount: "Thirty360", yearFraction: "1" }
    }];
    api.previewFinancialArrangement.mockResolvedValue(preview);
    await fillBullet();
    const election = /Charge an annual rate on opening principal/;
    expect(screen.queryByLabelText(election)).toBeNull();
    fireEvent.change(screen.getByLabelText("Template"), { target: { value: "fixed-rate-amortizing-loan" } });
    expect(screen.queryByLabelText("Fee identifier")).toBeNull();
    fireEvent.click(screen.getByLabelText(election));
    fireEvent.change(screen.getByLabelText("Fee identifier"), { target: { value: "servicing" } });
    fireEvent.change(screen.getByLabelText("Annual fee rate (Percent)"), { target: { value: "1" } });
    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));
    const table = await screen.findByRole("table", { name: "Arrangement contractual cash flows" });
    expect(api.previewFinancialArrangement.mock.calls[0][0].definition.fees).toEqual([
      { feeId: "servicing", kind: "AnnualOpeningBalance", basis: "AnnualRateOnLoanAccrualPeriods", amount: "1" }
    ]);
    expect(table).toHaveTextContent("Fee · servicing");
    expect(table).toHaveTextContent("Opening principal 100,000 · annual rate 1 (Percent)");
    expect(table).toHaveTextContent("2026-01-01 to 2027-01-01 · Thirty360 · year fraction 1");
    fireEvent.change(screen.getByLabelText("Template"), { target: { value: "fixed-rate-bullet" } });
    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));
    expect(api.previewFinancialArrangement.mock.calls[1][0].definition.fees).toBeNull();
  });

  it("requires a new successful calculation before exporting edited terms", async () => {
    api.listFinancialArrangementTemplates.mockResolvedValue(templates);
    api.previewFinancialArrangement.mockResolvedValue(calculated("Hypothetical arrangement"));
    await fillBullet();
    expect(screen.getByRole("button", { name: "Download arrangement evidence" })).toBeDisabled();
    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));
    await screen.findByLabelText("Arrangement totals");
    expect(screen.getByRole("button", { name: "Download arrangement evidence" })).toBeEnabled();
    fireEvent.change(screen.getByLabelText("Fixed rate"), { target: { value: "7" } });
    expect(screen.getByRole("button", { name: "Download arrangement evidence" })).toBeDisabled();
    expect(screen.queryByLabelText("Arrangement totals")).toBeNull();
  });

  it("compares two previewed alternatives with an optional analytical discount rate", async () => {
    api.listFinancialArrangementTemplates.mockResolvedValue(templates);
    api.previewFinancialArrangement.mockResolvedValueOnce(calculated("A")).mockResolvedValueOnce(calculated("B"));
    api.compareFinancialArrangements.mockResolvedValue({
      currency: "USD", asOfDate: "2026-01-01", discountRateFraction: "0.06", methodology: "Analytical only: not fair value.",
      rows: [{
        name: "B", templateId: "fixed-rate-amortizing-loan", definitionHash: "blocked", calculated: false,
        totals: null, presentValue: null, effectiveAnnualCost: null, totalPaymentsDelta: null, interestDelta: null,
        feesDelta: null, presentValueDelta: null,
        diagnostics: [{ code: "FeeOpeningBalanceUnavailable", severity: "Error", field: "fees", message: "Opening principal is unavailable." }]
      }], diagnostics: [], isFairValue: false
    });
    await fillBullet();
    for (let i = 0; i < 2; i++) {
      fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));
      await screen.findByLabelText("Arrangement totals");
      fireEvent.click(screen.getByRole("button", { name: /Add to comparison/ }));
    }
    fireEvent.change(screen.getByLabelText("Analytical discount rate"), { target: { value: "6" } });
    fireEvent.click(screen.getByRole("button", { name: "Compare" }));

    await waitFor(() => expect(api.compareFinancialArrangements).toHaveBeenCalled());
    expect(api.compareFinancialArrangements.mock.calls[0][0]).toMatchObject({ discountRate: "6", discountRateUnit: "Percent" });
    expect(api.compareFinancialArrangements.mock.calls[0][0].alternatives.map((a) => a.name)).toEqual(["A", "B"]);
    expect(await screen.findByText("Analytical only: not fair value.")).toBeInTheDocument();
    const table = screen.getByRole("table", { name: "Arrangement comparison rows" });
    expect(table).toHaveTextContent("Opening principal is unavailable.");
    expect(table).toHaveTextContent("Unavailable");
    expect(table).not.toHaveTextContent("baseline");
  });

  it("maps interest-only periods and percentage fees without inventing defaults", () => {
    const draft: ArrangementDraft = {
      templateId: "interest-only-then-amortizing-loan", name: " IO ", currency: "usd", startDate: "2026-01-01", maturityDate: "2030-01-01",
      principal: "100000", paymentMonths: "12", dayCount: "Thirty360", rateUnit: "Percent", fixedRate: "6", indexName: "", spread: "", floor: "", cap: "",
      fixingDate: "", fixingRate: "", fixingSource: "", repayment: "InterestOnlyThenEqualPrincipal", interestOnlyPeriods: "2", installments: [], upfrontFee: "1", firstCallDate: "", callPrice: "", chargeOpeningBalanceFee: false, openingBalanceFeeRate: "", openingBalanceFeeId: "", prepaymentPermitted: false, prepaymentFeeRate: "", perspective: "Borrower"
    };
    expect(toArrangementDefinition(draft, undefined)).toMatchObject({
      name: "IO", currency: "USD", repayment: { kind: "InterestOnlyThenEqualPrincipal", interestOnlyPeriods: 2 },
      fees: [{ feeId: "upfront", kind: "Upfront", basis: "PercentOfOriginalPrincipal", amount: "1" }], perspective: "Borrower", floating: null
    });
    expect(toArrangementDefinition({ ...draft, upfrontFee: "" }, undefined).fees).toBeNull();
  });

  it("includes a call provision only for a template that allows calls", () => {
    const draft: ArrangementDraft = {
      templateId: "fixed-rate-bullet", name: "Callable", currency: "USD", startDate: "2026-01-01", maturityDate: "2029-01-01",
      principal: "100000", paymentMonths: "12", dayCount: "Thirty360", rateUnit: "Percent", fixedRate: "6", indexName: "", spread: "", floor: "", cap: "",
      fixingDate: "", fixingRate: "", fixingSource: "", repayment: "Bullet", interestOnlyPeriods: "", installments: [], upfrontFee: "", firstCallDate: "2027-01-01", callPrice: " 102 ",
      chargeOpeningBalanceFee: false, openingBalanceFeeRate: "", openingBalanceFeeId: "", prepaymentPermitted: false, prepaymentFeeRate: "", perspective: "Lender"
    };
    expect(toArrangementDefinition(draft, templates[0]).calls).toEqual([{ firstCallDate: "2027-01-01", cleanPricePercentOfPar: "102" }]);
    expect(toArrangementDefinition(draft, templates[1]).calls).toBeNull();
    expect(toArrangementDefinition({ ...draft, callPrice: "" }, templates[0]).calls).toBeNull();
  });

  it("states a prepayment right only when chosen on a template that accepts one", () => {
    const draft: ArrangementDraft = {
      templateId: "fixed-rate-amortizing-loan", name: "Prepayable", currency: "USD", startDate: "2026-01-01", maturityDate: "2031-01-01",
      principal: "100000", paymentMonths: "12", dayCount: "Thirty360", rateUnit: "Percent", fixedRate: "6", indexName: "", spread: "", floor: "", cap: "",
      fixingDate: "", fixingRate: "", fixingSource: "", repayment: "EqualPrincipal", interestOnlyPeriods: "", installments: [], upfrontFee: "", firstCallDate: "", callPrice: "",
      chargeOpeningBalanceFee: false, openingBalanceFeeRate: "", openingBalanceFeeId: "", prepaymentPermitted: true, prepaymentFeeRate: " 2 ", perspective: "Lender"
    };
    expect(toArrangementDefinition(draft, templates[1]).prepayment).toEqual({ feeRate: "2" });
    expect(toArrangementDefinition({ ...draft, prepaymentFeeRate: "" }, templates[1]).prepayment).toEqual({ feeRate: null });
    // Absent, not null: a definition without a right keeps its portable JSON and hash.
    expect(toArrangementDefinition({ ...draft, prepaymentPermitted: false }, templates[1])).not.toHaveProperty("prepayment");
    expect(toArrangementDefinition(draft, templates[0])).not.toHaveProperty("prepayment");
  });

  it("maps explicit principal repayments exactly and states a schedule only for that structure", () => {
    const draft: ArrangementDraft = {
      templateId: "fixed-rate-amortizing-loan", name: "Sculpted", currency: "USD", startDate: "2026-01-01", maturityDate: "2029-01-01",
      principal: "100000", paymentMonths: "12", dayCount: "Thirty360", rateUnit: "Percent", fixedRate: "6", indexName: "", spread: "", floor: "", cap: "",
      fixingDate: "", fixingRate: "", fixingSource: "", repayment: "ExplicitSchedule", interestOnlyPeriods: "",
      installments: [{ paymentDate: "2027-01-01", amount: " 30000.125 " }, { paymentDate: "2028-01-01", amount: "20000" }],
      upfrontFee: "", firstCallDate: "", callPrice: "",
      chargeOpeningBalanceFee: false, openingBalanceFeeRate: "", openingBalanceFeeId: "", prepaymentPermitted: false, prepaymentFeeRate: "", perspective: "Lender"
    };
    expect(toArrangementDefinition(draft, templates[1]).repayment).toEqual({
      kind: "ExplicitSchedule", interestOnlyPeriods: null,
      schedule: [{ paymentDate: "2027-01-01", amount: "30000.125" }, { paymentDate: "2028-01-01", amount: "20000" }]
    });
    // Other structures never carry a schedule key, so their portable JSON and hash are unchanged.
    expect(toArrangementDefinition({ ...draft, repayment: "EqualPrincipal" }, templates[1]).repayment).not.toHaveProperty("schedule");
  });

  it("authors explicit repayments in the form and refuses incomplete rows before calling the server", async () => {
    api.listFinancialArrangementTemplates.mockResolvedValue(templates);
    api.previewFinancialArrangement.mockResolvedValue(calculated("Sculpted"));
    render(<FinancialArrangementBuilder />);
    await screen.findByRole("option", { name: "Amortizing loan" });
    fireEvent.change(screen.getByLabelText("Template"), { target: { value: "fixed-rate-amortizing-loan" } });
    fireEvent.change(screen.getByLabelText("Start date"), { target: { value: "2026-01-01" } });
    fireEvent.change(screen.getByLabelText("Maturity date"), { target: { value: "2029-01-01" } });
    fireEvent.change(screen.getByLabelText("Principal"), { target: { value: "100000" } });
    fireEvent.change(screen.getByLabelText("Fixed rate"), { target: { value: "6" } });
    fireEvent.change(screen.getByLabelText("Repayment"), { target: { value: "ExplicitSchedule" } });
    expect(screen.getByRole("group", { name: "Explicit principal repayments" })).toHaveTextContent("balloon at maturity");

    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Give every principal repayment a date and an amount");
    expect(api.previewFinancialArrangement).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole("button", { name: "Add repayment" }));
    fireEvent.change(screen.getByLabelText("Repayment 1 date"), { target: { value: "2027-01-01" } });
    fireEvent.change(screen.getByLabelText("Repayment 1 amount"), { target: { value: "3e4" } });
    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("plain decimal numbers");
    expect(api.previewFinancialArrangement).not.toHaveBeenCalled();

    fireEvent.change(screen.getByLabelText("Repayment 1 amount"), { target: { value: "30000" } });
    fireEvent.click(screen.getByRole("button", { name: "Add repayment" }));
    fireEvent.change(screen.getByLabelText("Repayment 2 date"), { target: { value: "2028-01-01" } });
    fireEvent.change(screen.getByLabelText("Repayment 2 amount"), { target: { value: "20000" } });
    fireEvent.click(screen.getByRole("button", { name: "Remove repayment 1" }));
    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));

    await waitFor(() => expect(api.previewFinancialArrangement).toHaveBeenCalledTimes(1));
    expect(api.previewFinancialArrangement.mock.calls[0][0].definition.repayment).toEqual({
      kind: "ExplicitSchedule", interestOnlyPeriods: null, schedule: [{ paymentDate: "2028-01-01", amount: "20000" }]
    });
  });
});
