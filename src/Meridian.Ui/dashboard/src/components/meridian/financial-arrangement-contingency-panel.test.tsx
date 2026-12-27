import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import * as arrangementApi from "@/lib/api/financial-arrangement.api";
import { FinancialArrangementContingencyPanel } from "./financial-arrangement-contingency-panel";
import type {
  ArrangementCallScenario,
  FinancialArrangementDefinition,
  FinancialArrangementFixingInventory
} from "@/types/financial-arrangement.types";

vi.mock("@/lib/api/financial-arrangement.api", () => ({
  previewFinancialArrangementCallScenarios: vi.fn(),
  listFinancialArrangementFixingRequirements: vi.fn()
}));

const api = vi.mocked(arrangementApi);
afterEach(() => vi.resetAllMocks());

const callable: FinancialArrangementDefinition = {
  templateId: "fixed-rate-bullet", name: "Callable", currency: "USD", startDate: "2026-01-01", maturityDate: "2029-01-01", principal: "100000",
  paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent", repayment: { kind: "Bullet" }, fixedRate: "6",
  calls: [{ firstCallDate: "2027-01-01", cleanPricePercentOfPar: "102" }]
};

const floater: FinancialArrangementDefinition = {
  templateId: "floating-rate-loan", name: "Floater", currency: "USD", startDate: "2026-01-01", maturityDate: "2026-07-01", principal: "100000",
  paymentMonths: 3, dayCount: "Actual360", rateUnit: "Percent", repayment: { kind: "Bullet" },
  floating: { indexName: "SYNTH-SOFR", spread: "1", fixings: [{ resetDate: "2026-01-01", rate: "4", source: "synthetic-fixing-feed" }] }
};

const scenario = (id: string, date: string | null, total: string, premium: string | undefined, rate: string): ArrangementCallScenario => ({
  scenarioId: id, exerciseDate: date, callEntryStartDate: date ? "2027-01-01" : null, callPricePercentOfPar: date ? "102" : null, cashFlows: [],
  totals: { interest: "6000", capitalizedInterest: "0", principal: "100000", fees: "0", totalPayments: total, finalBalance: "0", weightedAverageLifeYears: "1",
    firstPaymentDate: "2027-01-01", lastPaymentDate: "2027-01-01", redemptionPremium: premium },
  presentValue: null, effectiveAnnualRate: rate, interestDeltaVsMaturity: date ? "-12000" : null, totalPaymentsDeltaVsMaturity: date ? "-10000" : null,
  engineOutputHash: "hash", isHypothetical: true, isConfirmedRedemption: false
});

describe("FinancialArrangementContingencyPanel", () => {
  it("renders nothing for an arrangement without calls or floating terms", () => {
    const { container } = render(<FinancialArrangementContingencyPanel definition={{ ...callable, calls: null }} discountRateUnit="Percent" />);
    expect(container).toBeEmptyDOMElement();
  });

  it("shows the to-maturity case beside each hypothetical call with exact decimal strings", async () => {
    api.previewFinancialArrangementCallScenarios.mockResolvedValue({
      definitionHash: "h", asOfDate: "2026-01-01", discountRateFraction: null, methodology: "Analytical only: no option value.",
      toMaturity: scenario("to-maturity", null, "118000", undefined, "0.05995"),
      calls: [scenario("call:2027-01-01", "2027-01-01", "108000", "2000", "0.08")],
      lowestEffectiveRateScenarioId: "to-maturity", diagnostics: [],
      isHypothetical: true, isOptionValue: false, isFairValue: false, grantsTransactionAuthority: false
    });
    const { container } = render(<FinancialArrangementContingencyPanel definition={callable} discountRateUnit="Percent" />);

    fireEvent.change(screen.getByLabelText("Scenario discount rate"), { target: { value: "5" } });
    fireEvent.click(screen.getByRole("button", { name: "Project hypothetical calls" }));

    const table = await screen.findByRole("table", { name: "Call scenario rows" });
    expect(api.previewFinancialArrangementCallScenarios).toHaveBeenCalledWith(
      { definition: callable, discountRate: "5", discountRateUnit: "Percent" }, expect.anything());
    expect(within(table).getByText("To maturity (contractual)")).toBeInTheDocument();
    expect(within(table).getByText("lowest rate")).toBeInTheDocument();
    expect(within(table).getByText("Hypothetical call 2027-01-01 at 102% of par")).toBeInTheDocument();
    expect(within(table).getByText("2,000")).toBeInTheDocument();
    expect(within(table).getByText("-10,000")).toBeInTheDocument();
    expect(screen.getByText(/no redemption is recorded or confirmed/)).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("lists observed and missing fixings without substituting zero", async () => {
    const inventory: FinancialArrangementFixingInventory = {
      definitionHash: "h", asOfDate: "2026-04-01", indexName: "SYNTH-SOFR", methodology: "Zero is never substituted.",
      requirements: [
        { periodId: "main:2026-01-01/2026-04-01", accrualStart: "2026-01-01", accrualEnd: "2026-04-01", paymentDate: "2026-04-01", resetDate: "2026-01-01",
          status: "Observed", observedRate: "4", source: "synthetic-fixing-feed", allInRateFraction: "0.05", boundApplied: null, paymentInView: true, reason: "Observed." },
        { periodId: "main:2026-04-01/2026-07-01", accrualStart: "2026-04-01", accrualEnd: "2026-07-01", paymentDate: "2026-07-01", resetDate: "2026-04-01",
          status: "ForwardCurveRequired", observedRate: null, source: null, allInRateFraction: null, boundApplied: null, paymentInView: true, reason: "Pin a curve." }
      ],
      unusedFixings: [], diagnostics: [], observedCount: 1, missingObservationCount: 0, forwardCurveRequiredCount: 1, complete: false
    };
    api.listFinancialArrangementFixingRequirements.mockResolvedValue(inventory);
    render(<FinancialArrangementContingencyPanel definition={floater} discountRateUnit="Percent" />);

    expect(screen.queryByRole("button", { name: "Project hypothetical calls" })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "List required fixings" }));

    const table = await screen.findByRole("table", { name: "Fixing requirement rows" });
    expect(within(table).getByText("4 (synthetic-fixing-feed)")).toBeInTheDocument();
    expect(within(table).getByText("0.05")).toBeInTheDocument();
    expect(within(table).getByText("ForwardCurveRequired")).toBeInTheDocument();
    expect(screen.getByText(/incomplete: the projection is blocked/)).toBeInTheDocument();
  });

  it("refuses a malformed discount rate before calling the API", () => {
    render(<FinancialArrangementContingencyPanel definition={callable} discountRateUnit="Percent" />);
    fireEvent.change(screen.getByLabelText("Scenario discount rate"), { target: { value: "5e2" } });
    fireEvent.click(screen.getByRole("button", { name: "Project hypothetical calls" }));
    expect(screen.getByRole("alert")).toHaveTextContent("plain decimal");
    expect(api.previewFinancialArrangementCallScenarios).not.toHaveBeenCalled();
  });

  it("offers calculated call scenarios to evidence with their discount inputs and withdraws them on edit", async () => {
    api.previewFinancialArrangementCallScenarios.mockResolvedValue({
      definitionHash: "h", asOfDate: "2026-01-01", discountRateFraction: "0.05", methodology: "m",
      toMaturity: scenario("to-maturity", null, "118000", undefined, "0.05995"),
      calls: [scenario("call:2027-01-01", "2027-01-01", "108000", "2000", "0.08")],
      lowestEffectiveRateScenarioId: null, diagnostics: [],
      isHypothetical: true, isOptionValue: false, isFairValue: false, grantsTransactionAuthority: false
    });
    const onRetainableCallsChange = vi.fn();
    render(<FinancialArrangementContingencyPanel definition={callable} discountRateUnit="Percent" onRetainableCallsChange={onRetainableCallsChange} />);
    fireEvent.change(screen.getByLabelText("Scenario discount rate"), { target: { value: "5" } });
    fireEvent.click(screen.getByRole("button", { name: "Project hypothetical calls" }));
    await screen.findByRole("table", { name: "Call scenario rows" });

    // The selection is published from a passive effect, which can flush after the table is in the DOM.
    await waitFor(() => expect(onRetainableCallsChange).toHaveBeenLastCalledWith({ discountRate: "5", discountRateUnit: "Percent" }));
    fireEvent.change(screen.getByLabelText("Scenario discount rate"), { target: { value: "6" } });
    expect(onRetainableCallsChange).toHaveBeenLastCalledWith(null);
  });

  it("keeps a pending fixings request when the discount rate is edited", async () => {
    let resolveFixings!: (inventory: FinancialArrangementFixingInventory) => void;
    api.listFinancialArrangementFixingRequirements.mockReturnValue(new Promise((resolve) => { resolveFixings = resolve; }));
    const callableFloater: FinancialArrangementDefinition = { ...floater, calls: callable.calls };
    render(<FinancialArrangementContingencyPanel definition={callableFloater} discountRateUnit="Percent" />);

    fireEvent.click(screen.getByRole("button", { name: "List required fixings" }));
    fireEvent.change(screen.getByLabelText("Scenario discount rate"), { target: { value: "5" } });
    const [, options] = api.listFinancialArrangementFixingRequirements.mock.calls[0];
    expect(options?.signal?.aborted).toBe(false);

    await act(async () => {
      resolveFixings({
        definitionHash: "h", asOfDate: "2026-04-01", indexName: "SYNTH-SOFR", methodology: "Zero is never substituted.",
        requirements: [
          { periodId: "main:2026-01-01/2026-04-01", accrualStart: "2026-01-01", accrualEnd: "2026-04-01", paymentDate: "2026-04-01", resetDate: "2026-01-01",
            status: "Observed", observedRate: "4", source: "synthetic-fixing-feed", allInRateFraction: "0.05", boundApplied: null, paymentInView: true, reason: "Observed." }
        ],
        unusedFixings: [], diagnostics: [], observedCount: 1, missingObservationCount: 0, forwardCurveRequiredCount: 0, complete: true
      });
    });

    const table = await screen.findByRole("table", { name: "Fixing requirement rows" });
    expect(within(table).getByText("4 (synthetic-fixing-feed)")).toBeInTheDocument();
  });
});
