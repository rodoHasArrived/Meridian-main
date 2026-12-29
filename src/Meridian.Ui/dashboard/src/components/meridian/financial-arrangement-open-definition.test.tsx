import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { axe } from "jest-axe";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as arrangementApi from "@/lib/api/financial-arrangement.api";
import { FinancialArrangementBuilder } from "./financial-arrangement-builder";
import { readArrangementDefinition, toArrangementDefinition } from "./financial-arrangement-draft";
import type { FinancialArrangementDefinition, FinancialArrangementTemplate } from "@/types/financial-arrangement.types";

vi.mock("@/lib/api/financial-arrangement.api", () => ({
  listFinancialArrangementTemplates: vi.fn(),
  previewFinancialArrangement: vi.fn(),
  compareFinancialArrangements: vi.fn(),
  previewFinancialArrangementCallScenarios: vi.fn(),
  listFinancialArrangementFixingRequirements: vi.fn()
}));

const api = vi.mocked(arrangementApi);
afterEach(() => vi.resetAllMocks());

const base = { description: "", allowsCalls: false, allowsPrepayment: false, limitations: [] };
const templates: FinancialArrangementTemplate[] = [
  { ...base, templateId: "fixed-rate-bullet", title: "Bullet", floatingRate: false, repayments: ["Bullet"], calculableFees: ["Upfront"], allowsCalls: true, allowsPrepayment: true, allowsPuts: true, allowsCapitalizedInterest: true },
  { ...base, templateId: "fixed-rate-amortizing-loan", title: "Amortizing", floatingRate: false, repayments: ["EqualPrincipal", "ExplicitSchedule"], calculableFees: ["Upfront", "AnnualOpeningBalance"], allowsPrepayment: true },
  { ...base, templateId: "floating-rate-loan", title: "Floating", floatingRate: true, repayments: ["Bullet"], calculableFees: ["Upfront"], allowsPrepayment: true },
  { ...base, templateId: "fixed-rate-delayed-draw-loan", title: "Delayed draw", floatingRate: false, repayments: ["Bullet", "InterestOnlyThenEqualPrincipal"], calculableFees: ["Upfront", "Commitment", "PerDraw", "PerCancellation"], usesDelayedDraw: true }
];

const common = { currency: "USD", startDate: "2026-01-01", maturityDate: "2029-01-01", principal: "100000", paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent", fixedRate: "6", floating: null, fees: null, calls: null, perspective: "Lender", schemaVersion: 1 } as const;
const bullet: FinancialArrangementDefinition = { ...common, templateId: "fixed-rate-bullet", name: "Saved bullet", repayment: { kind: "Bullet", interestOnlyPeriods: null } };

const saved: Record<string, FinancialArrangementDefinition> = {
  "a joint payment calendar, a short first period and a business-day lag": { ...bullet, conventions: {
    paymentCalendars: ["SYN", "WEEKENDS"], businessDayConvention: "ModifiedFollowing", accrualAdjusted: true, paymentLagBusinessDays: 2,
    firstRegularDate: "2026-04-01", lastRegularDate: null, rollConvention: null, endOfMonthRule: null, direction: null, stubPolicy: null, couponRateUnit: null, couponCashBasis: null
  } },
  "a bullet with a call, a put and a prepayment right": { ...bullet, calls: [{ firstCallDate: "2027-01-01", cleanPricePercentOfPar: "102" }], puts: [{ firstPutDate: "2028-01-01", cleanPricePercentOfPar: "99.5" }], prepayment: { feeRate: "2" } },
  "an explicit schedule with an opening-balance fee": { ...common, templateId: "fixed-rate-amortizing-loan", name: "Sculpted",
    repayment: { kind: "ExplicitSchedule", interestOnlyPeriods: null, schedule: [{ paymentDate: "2027-01-01", amount: "20000.10" }, { paymentDate: "2028-01-01", amount: "30000" }] },
    fees: [{ feeId: "servicing", kind: "AnnualOpeningBalance", basis: "AnnualRateOnLoanAccrualPeriods", amount: "1" }] },
  "a floater with several fixings and spread steps": { ...common, templateId: "floating-rate-loan", name: "Floater", fixedRate: null, repayment: { kind: "Bullet", interestOnlyPeriods: null },
    floating: { indexName: "SYNTH", spread: "2", floor: "0", cap: null, floorCapBasis: "ReferenceRate",
      fixings: [{ resetDate: "2026-01-01", rate: "4", source: "feed" }, { resetDate: "2027-01-01", rate: "5", source: "feed" }],
      spreadSteps: [{ effectiveDate: "2027-01-01", spread: "2.5", reason: "Step-up" }, { effectiveDate: "2028-01-01", spread: "3", reason: "Second step-up" }] } },
  "a delayed draw with reductions and event fees": { ...common, templateId: "fixed-rate-delayed-draw-loan", name: "Facility", repayment: { kind: "InterestOnlyThenEqualPrincipal", interestOnlyPeriods: 1 },
    fees: [{ feeId: "commitment", kind: "Commitment", basis: "AnnualRateOnUndrawnCommitment", amount: "1" }, { feeId: "draw", kind: "PerDraw", basis: "PercentOfEventAmount", amount: "0.75" }, { feeId: "cancellation", kind: "PerCancellation", basis: "PercentOfEventAmount", amount: "0.5" }],
    delayedDraw: { commitmentTerminationDate: "2026-12-01", draws: [{ date: "2026-01-01", amount: "60000" }], reductions: [{ date: "2026-06-01", amount: "10000", reason: "Notice" }] } }
};

const template = (definition: FinancialArrangementDefinition) => templates.find((t) => t.templateId === definition.templateId)!;
const open = (value: unknown) => readArrangementDefinition(typeof value === "string" ? value : JSON.stringify(value), templates);

describe("readArrangementDefinition", () => {
  it.each(Object.entries(saved))("reopens %s without changing a term", (_, definition) => {
    const opened = open(definition);
    expect(opened.unmapped).toEqual([]);
    expect(toArrangementDefinition(opened.draft!, template(definition))).toEqual(definition);
  });

  it("keeps digits that a browser number would lose", () => {
    const text = JSON.stringify(bullet).replace('"100000"', "90071992547409931.123456789");
    expect(open(text).draft?.principal).toBe("90071992547409931.123456789");
  });

  it("accepts terms the server would default and fills them in", () => {
    const { perspective: _p, schemaVersion: _s, ...minimal } = bullet;
    expect(open(minimal).draft?.perspective).toBe("Lender");
  });

  it.each<[string, Partial<FinancialArrangementDefinition> & Record<string, unknown>, string]>([
    ["a fee its template does not calculate", { fees: [{ feeId: "exit", kind: "Exit", basis: "FixedAmount", amount: "10" }] }, "fees[0]"],
    ["a named prepayment fee", { prepayment: { feeRate: "1", feeId: "make-whole" } }, "prepayment.feeId"],
    ["an unknown term", { covenant: "x" }, "covenant"],
    ["an unlisted frequency", { paymentMonths: 2 }, "paymentMonths"],
    ["a custom roll", { conventions: { paymentCalendars: ["WEEKENDS"], rollConvention: "EndOfMonth" } as never }, "conventions.rollConvention"],
    ["a term its template refuses", { delayedDraw: { commitmentTerminationDate: "2027-01-01", draws: [] } }, "delayedDraw"]
  ])("names %s instead of dropping it, and keeps the whole definition", (_, change, path) => {
    const definition = { ...bullet, ...change };
    const opened = open(definition);
    expect(opened.draft).toBeNull();
    expect(opened.unmapped).toEqual([path]);
    expect(opened.definition).toEqual(definition);
  });

  it("names a number written with an exponent, which the form would refuse", () => {
    const text = JSON.stringify({ ...bullet, fees: [{ feeId: "upfront", kind: "Upfront", basis: "PercentOfOriginalPrincipal", amount: "1" }] }).replace('"amount":"1"', '"amount":1e0');
    expect(open(text).unmapped).toEqual(["fees[0].amount (written with an exponent)"]);
  });

  it.each([
    ["not json", "not valid JSON"],
    ["[]", "not an arrangement definition"],
    [JSON.stringify({ contentHash: "x" }), "evidence file"],
    [JSON.stringify({ ...bullet, schemaVersion: 2 }), "version 2"],
    [JSON.stringify({ ...bullet, templateId: "other" }), "not available"],
    [JSON.stringify(bullet).replace('"principal":"100000"', '"principal":"100000","principal":"1"'), "more than once"]
  ])("refuses %s", (text, message) => {
    expect(() => open(text)).toThrow(message);
  });
});

async function choose(definition: unknown) {
  api.listFinancialArrangementTemplates.mockResolvedValue(templates);
  render(<FinancialArrangementBuilder />);
  await screen.findByRole("option", { name: "Delayed draw" });
  fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Form terms" } });
  fireEvent.change(screen.getByLabelText("Open saved definition"), { target: { files: [new File([JSON.stringify(definition)], "saved.json")] } });
}

describe("opening a saved definition", () => {
  it("fills the form, and previewing sends the saved terms", async () => {
    const definition = saved["a floater with several fixings and spread steps"];
    api.previewFinancialArrangement.mockRejectedValue(new Error("not needed"));
    await choose(definition);
    expect(await screen.findByText(/Every saved term was copied into the form/)).toBeInTheDocument();
    expect(screen.getByLabelText("Fixing 2 rate")).toHaveValue("5");
    expect(screen.getByLabelText("Spread step 2 reason")).toHaveValue("Second step-up");
    expect((await axe(document.body)).violations).toEqual([]);
    fireEvent.click(screen.getByRole("button", { name: "Preview cash flows" }));
    await waitFor(() => expect(api.previewFinancialArrangement).toHaveBeenCalled());
    expect(api.previewFinancialArrangement.mock.calls[0][0].definition).toEqual(definition);
    await screen.findByRole("alert");
    fireEvent.change(screen.getByLabelText("Fixing 2 rate"), { target: { value: "" } });
    fireEvent.submit(screen.getByRole("form", { name: "Arrangement terms" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("every added fixing");
    expect(api.previewFinancialArrangement).toHaveBeenCalledTimes(1);
  });

  it("shows no result when the server ignored a saved term", async () => {
    const { rateRevision: _ignored, ...understood } = { ...bullet, rateRevision: [{ rate: "7" }] };
    api.previewFinancialArrangement.mockResolvedValue({
      definition: understood, definitionHash: "h", asOfDate: "2026-01-01", diagnostics: [], capabilities: [], cashFlows: [], totals: null, engineResult: null, assumptions: [],
      isHypothetical: true, isPostable: false, grantsTransactionAuthority: false, isValid: true, isCalculated: true
    });
    await choose({ ...bullet, rateRevision: [{ rate: "7" }] });
    fireEvent.click(await screen.findByRole("button", { name: "Preview as saved" }));
    expect(await screen.findByText(/no result is shown: rateRevision\./)).toBeInTheDocument();
    expect(screen.queryByLabelText("Arrangement preview")).toBeNull();
  });

  it("leaves the form alone when a term does not fit, and can still calculate the file as saved", async () => {
    const definition: FinancialArrangementDefinition = { ...bullet, prepayment: { feeRate: "1", feeId: "make-whole" } };
    api.previewFinancialArrangement.mockImplementation(({ definition: sent }) => Promise.resolve({
      definition: sent, definitionHash: "h", asOfDate: "2026-01-01", diagnostics: [], capabilities: [], cashFlows: [], totals: null, engineResult: null, assumptions: [],
      isHypothetical: true, isPostable: false, grantsTransactionAuthority: false, isValid: true, isCalculated: false
    }));
    await choose(definition);
    expect(await screen.findByRole("alert")).toHaveTextContent("prepayment.feeId");
    expect(screen.getByLabelText("Name")).toHaveValue("Form terms");
    fireEvent.click(screen.getByRole("button", { name: "Preview as saved" }));
    expect(await screen.findByText(/not the terms in the form/)).toBeInTheDocument();
    expect(api.previewFinancialArrangement.mock.calls[0][0].definition).toEqual(definition);
    // Editing the form withdraws the result, so its amounts are never read as the form's.
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Edited" } });
    expect(screen.queryByText(/not the terms in the form/)).toBeNull();
  });
});
