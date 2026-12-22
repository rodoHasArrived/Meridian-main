import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { axe } from "jest-axe";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as arrangementApi from "@/lib/api/financial-arrangement.api";
import { FinancialArrangementBuilder } from "./financial-arrangement-builder";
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

const template: FinancialArrangementTemplate = {
  templateId: "fixed-rate-amortizing-loan", title: "Amortizing loan", description: "", floatingRate: false, repayments: ["ExplicitSchedule", "EqualPrincipal"],
  calculableFees: ["Upfront", "Commitment"], allowsCalls: false, allowsPrepayment: false, allowsDrawdowns: true, limitations: []
};

const fee = (accrualStart: string, accrualEnd: string, undrawnCommitment: string, amount: string) => ({
  date: "2027-01-01", component: "Fee" as const, componentId: "commitment", amount, accrualStart, accrualEnd, openingBalance: null, closingBalance: null,
  rateBasis: "Commitment:AnnualRateOnUndrawnCommitment",
  feeAccrual: { periodId: "main:2026-01-01/2027-01-01", annualRate: "1", rateUnit: "Percent" as const, dayCount: "Thirty360", yearFraction: "0.5", undrawnCommitment }
});

const preview: FinancialArrangementPreview = {
  definition: { templateId: template.templateId, name: "Delayed draw", currency: "USD", startDate: "2026-01-01", maturityDate: "2027-01-01", principal: "100000", paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent", repayment: { kind: "Bullet" }, fixedRate: "6" },
  definitionHash: "hash-draw", asOfDate: "2026-01-01", diagnostics: [], capabilities: [],
  cashFlows: [
    { date: "2026-07-01", component: "Drawdown", componentId: "main", amount: "-50000", accrualStart: null, accrualEnd: null, openingBalance: "100000", closingBalance: "150000", rateBasis: "PlannedDraw" },
    fee("2026-01-01", "2026-07-01", "100000", "500"), fee("2026-07-01", "2027-01-01", "50000", "250")
  ],
  totals: { interest: "7500", capitalizedInterest: "0", principal: "150000", fees: "750", totalPayments: "158250", finalBalance: "0", weightedAverageLifeYears: "1", firstPaymentDate: "2026-07-01", lastPaymentDate: "2027-01-01", drawdowns: "50000" },
  engineResult: null, assumptions: [], isHypothetical: true, isPostable: false, grantsTransactionAuthority: false, isValid: true, isCalculated: true
};

const enter = (label: string | RegExp, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

describe("FinancialArrangementBuilder delayed draws", () => {
  it("authors a commitment, its fee and planned draws, and explains each undrawn charge", async () => {
    api.listFinancialArrangementTemplates.mockResolvedValue([template]);
    api.previewFinancialArrangement.mockResolvedValue(preview);
    render(<FinancialArrangementBuilder />);
    await screen.findByRole("option", { name: "Amortizing loan" });
    enter("Start date", "2026-01-01");
    enter("Maturity date", "2027-01-01");
    enter("Principal", "100000");
    enter("Fixed rate", "6");
    fireEvent.click(screen.getByRole("button", { name: "Add repayment" }));
    enter("Repayment 1 date", "2027-01-01");
    enter("Repayment 1 amount", "150000");

    fireEvent.click(screen.getByRole("checkbox", { name: /commits more than the start-date principal/ }));
    enter(/^Total commitment/, "200000");
    fireEvent.click(screen.getByRole("button", { name: "Add planned draw" }));
    // jsdom skips native required-field checks on a scripted submit, so the form's own refusal is exercised here.
    fireEvent.submit(screen.getByRole("form", { name: "Arrangement terms" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("State the total commitment");
    expect(api.previewFinancialArrangement).not.toHaveBeenCalled();

    enter("Availability end date", "2027-01-01");
    enter(/^Annual fee on undrawn commitment/, " 1 ");
    enter("Draw 1 date", "2026-07-01");
    enter("Draw 1 amount", "50000.125");
    expect((await axe(document.body)).violations).toEqual([]);
    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));

    await waitFor(() => expect(api.previewFinancialArrangement).toHaveBeenCalledTimes(1));
    const { definition } = api.previewFinancialArrangement.mock.calls[0][0];
    expect(definition.drawdowns).toEqual({ commitmentAmount: "200000", availabilityEndDate: "2027-01-01", draws: [{ date: "2026-07-01", amount: "50000.125" }] });
    expect(definition.fees).toEqual([{ feeId: "commitment", kind: "Commitment", basis: "AnnualRateOnLoanAccrualPeriods", amount: "1" }]);

    const table = await screen.findByRole("table", { name: "Arrangement contractual cash flows" });
    expect(table).toHaveTextContent("Undrawn commitment 100,000 · annual rate 1 (Percent)");
    expect(table).toHaveTextContent("Undrawn commitment 50,000 · annual rate 1 (Percent)");
    expect(screen.getByLabelText("Arrangement totals")).toHaveTextContent("planned draws 50,000 (not payments)");
  });

  it("withdraws the terms when the repayment cannot carry them and never states them unasked", async () => {
    api.listFinancialArrangementTemplates.mockResolvedValue([template]);
    api.previewFinancialArrangement.mockResolvedValue(preview);
    render(<FinancialArrangementBuilder />);
    await screen.findByRole("option", { name: "Amortizing loan" });
    fireEvent.click(screen.getByRole("checkbox", { name: /commits more than the start-date principal/ }));
    enter("Repayment", "EqualPrincipal");
    expect(screen.queryByRole("group", { name: "Delayed draws" })).toBeNull();
    fireEvent.submit(screen.getByRole("form", { name: "Arrangement terms" }));

    await waitFor(() => expect(api.previewFinancialArrangement).toHaveBeenCalledTimes(1));
    const { definition } = api.previewFinancialArrangement.mock.calls[0][0];
    expect(definition).not.toHaveProperty("drawdowns");
    expect(definition.fees).toBeNull();
  });
});
