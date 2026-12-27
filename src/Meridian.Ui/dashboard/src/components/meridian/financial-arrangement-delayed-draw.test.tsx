import { fireEvent, render, screen } from "@testing-library/react";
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

const templates: FinancialArrangementTemplate[] = [
  { templateId: "fixed-rate-bullet", title: "Bullet", description: "", floatingRate: false, repayments: ["Bullet"], calculableFees: ["Upfront"], allowsCalls: false, allowsPrepayment: false, limitations: [] },
  { templateId: "fixed-rate-delayed-draw-loan", title: "Delayed draw", description: "", floatingRate: false, repayments: ["Bullet", "ExplicitSchedule", "InterestOnlyThenEqualPrincipal"], calculableFees: ["Upfront", "Commitment"], allowsCalls: false, allowsPrepayment: false, usesDelayedDraw: true, limitations: [] }
];

const set = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

async function fillTerms() {
  api.listFinancialArrangementTemplates.mockResolvedValue(templates);
  render(<FinancialArrangementBuilder />);
  await screen.findByRole("option", { name: "Delayed draw" });
  expect(screen.queryByLabelText("Commitment termination date")).toBeNull();
  set("Template", "fixed-rate-delayed-draw-loan");
  set("Start date", "2026-01-01");
  set("Maturity date", "2027-01-01");
  set("Total commitment", "100000");
  set("Fixed rate", "6");
  set("Upfront fee (rate unit, of commitment)", "1");
}

describe("delayed-draw authoring", () => {
  it("sends exact draw terms with commitment-based fees and shows where the commitment goes", async () => {
    api.previewFinancialArrangement.mockImplementation(({ definition }) => Promise.resolve({
      definition, definitionHash: "hash", asOfDate: "2026-01-01", diagnostics: [], capabilities: [], assumptions: [], engineResult: null,
      cashFlows: [
        { date: "2026-07-01", component: "Drawdown", componentId: "main", amount: "-40000.10", accrualStart: null, accrualEnd: null, openingBalance: "0", closingBalance: "40000.10", rateBasis: "AssumedDraw" },
        { date: "2027-01-01", component: "Fee", componentId: "commitment", amount: "700", accrualStart: "2026-01-01", accrualEnd: "2026-12-01", openingBalance: null, closingBalance: null, rateBasis: "AnnualRateOnUndrawnCommitment",
          feeAccrual: { periodId: "p1", annualRate: "1", rateUnit: "Percent", dayCount: "Thirty360", yearFraction: "0.91666667", averageUndrawn: "76363.58" } }
      ],
      totals: { interest: "1200", capitalizedInterest: "0", principal: "40000.10", fees: "700", totalPayments: "41900.10", finalBalance: "0", weightedAverageLifeYears: "1", firstPaymentDate: "2027-01-01", lastPaymentDate: "2027-01-01", drawdowns: "40000.10" },
      commitment: { commitment: "100000", totalDrawn: "40000.10", expiredUndrawn: "59999.90", commitmentTerminationDate: "2026-12-01",
        periods: [{ periodId: "p1", accrualStart: "2026-01-01", accrualEnd: "2027-01-01", paymentDate: "2027-01-01", openingUndrawn: "100000", drawn: "40000.10", expired: "59999.90", closingUndrawn: "0" }] },
      isHypothetical: true, isPostable: false, grantsTransactionAuthority: false, isValid: true, isCalculated: true
    } as FinancialArrangementPreview));
    await fillTerms();
    set("Commitment termination date", "2026-12-01");
    set("Commitment fee rate", " 1 ");
    fireEvent.click(screen.getByRole("button", { name: "Add draw" }));
    set("Draw 1 date", "2026-07-01");
    set("Draw 1 amount", " 40000.10 ");
    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));

    expect(await screen.findByLabelText("Commitment summary")).toHaveTextContent("59,999.9");
    const { definition } = api.previewFinancialArrangement.mock.calls[0][0];
    expect(definition.delayedDraw).toEqual({ commitmentTerminationDate: "2026-12-01", draws: [{ date: "2026-07-01", amount: "40000.10" }] });
    expect("conventions" in definition).toBe(false);
    expect(definition.fees).toEqual([
      { feeId: "upfront", kind: "Upfront", basis: "PercentOfCommitment", amount: "1" },
      { feeId: "commitment", kind: "Commitment", basis: "AnnualRateOnUndrawnCommitment", amount: "1" }
    ]);
    expect(screen.getByRole("table", { name: "Arrangement contractual cash flows" })).toHaveTextContent("Average undrawn 76,363.58");
    expect(screen.getByRole("table", { name: "Commitment by accrual period" })).toHaveTextContent("Closing undrawn");
    expect((await axe(document.body)).violations).toEqual([]);
  });

  it("asks for a termination date and a draw instead of assuming the commitment is fully drawn", async () => {
    await fillTerms();
    fireEvent.submit(screen.getByRole("form", { name: "Arrangement terms" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("at least one draw");
    expect(api.previewFinancialArrangement).not.toHaveBeenCalled();
  });

  it("drops draw terms when another template is chosen, so its definition keeps its hash", async () => {
    api.previewFinancialArrangement.mockRejectedValue(new Error("not needed"));
    await fillTerms();
    set("Commitment termination date", "2026-12-01");
    fireEvent.click(screen.getByRole("button", { name: "Add draw" }));
    set("Template", "fixed-rate-bullet");
    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));

    await screen.findByRole("alert");
    const { definition } = api.previewFinancialArrangement.mock.calls[0][0];
    expect("delayedDraw" in definition).toBe(false);
    expect(definition.fees?.[0].basis).toBe("PercentOfOriginalPrincipal");
  });

  it("sends reductions, interest-only periods and a short first period, and shows what was cancelled", async () => {
    api.previewFinancialArrangement.mockImplementation(({ definition }) => Promise.resolve({
      definition, definitionHash: "hash", asOfDate: "2026-02-15", diagnostics: [], capabilities: [], assumptions: [], engineResult: null, cashFlows: [], totals: null,
      commitment: { commitment: "100000", totalDrawn: "60000", totalCancelled: "25000.5", expiredUndrawn: "14999.5", commitmentTerminationDate: "2026-12-01",
        periods: [
          { periodId: "p1", accrualStart: "2026-02-15", accrualEnd: "2026-04-01", paymentDate: "2026-04-01", openingUndrawn: "100000", drawn: "60000", expired: "0", closingUndrawn: "40000" },
          { periodId: "p2", accrualStart: "2026-04-01", accrualEnd: "2027-04-01", paymentDate: "2027-04-01", openingUndrawn: "40000", drawn: "0", cancelled: "25000.5", expired: "14999.5", closingUndrawn: "0" }
        ] },
      isHypothetical: true, isPostable: false, grantsTransactionAuthority: false, isValid: true, isCalculated: false
    } as FinancialArrangementPreview));
    await fillTerms();
    set("First regular payment date (optional, short first period)", "2026-04-01");
    set("Commitment termination date", "2026-12-01");
    fireEvent.click(screen.getByRole("button", { name: "Add draw" }));
    set("Draw 1 date", "2026-01-01");
    set("Draw 1 amount", "60000");
    fireEvent.click(screen.getByRole("button", { name: "Add commitment reduction" }));
    set("Reduction 1 date", "2026-09-01");
    set("Reduction 1 amount", " 25000.50 ");
    fireEvent.submit(screen.getByRole("form", { name: "Arrangement terms" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("a date, an amount and a reason");
    set("Reduction 1 reason", " Cancellation notice ");
    set("Repayment", "InterestOnlyThenEqualPrincipal");
    fireEvent.submit(screen.getByRole("form", { name: "Arrangement terms" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("how many interest-only periods");
    expect(api.previewFinancialArrangement).not.toHaveBeenCalled();
    set("Interest-only periods", "1");
    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));

    expect(await screen.findByLabelText("Commitment summary")).toHaveTextContent("25,000.5 cancelled");
    expect(screen.getByRole("table", { name: "Commitment by accrual period" })).toHaveTextContent("Cancelled");
    const { definition } = api.previewFinancialArrangement.mock.calls[0][0];
    expect(definition.delayedDraw?.reductions).toEqual([{ date: "2026-09-01", amount: "25000.50", reason: "Cancellation notice" }]);
    expect(definition.repayment).toEqual({ kind: "InterestOnlyThenEqualPrincipal", interestOnlyPeriods: 1 });
    expect(definition.conventions).toMatchObject({ firstRegularDate: "2026-04-01", paymentCalendars: [], businessDayConvention: null });
    expect((await axe(document.body)).violations).toEqual([]);
  });
});
