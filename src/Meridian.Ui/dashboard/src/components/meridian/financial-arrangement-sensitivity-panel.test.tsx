import { act, fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import * as sensitivityApi from "@/lib/api/financial-arrangement-sensitivity.api";
import { FinancialArrangementSensitivityPanel } from "./financial-arrangement-sensitivity-panel";
import type { ArrangementCallScenario, FinancialArrangementDefinition } from "@/types/financial-arrangement.types";
import type { ArrangementRateShiftScenario, FinancialArrangementRateShiftGrid } from "@/types/financial-arrangement-sensitivity.types";

vi.mock("@/lib/api/financial-arrangement-sensitivity.api", () => ({
  previewFinancialArrangementPutScenarios: vi.fn(),
  previewFinancialArrangementRateShifts: vi.fn()
}));
vi.mock("@/lib/api/security-curves.api", () => ({ listSecurityCurves: vi.fn().mockResolvedValue([]), listCurveVersionHeaders: vi.fn().mockResolvedValue([]) }));

const api = vi.mocked(sensitivityApi);
afterEach(() => vi.clearAllMocks());

const puttable: FinancialArrangementDefinition = {
  templateId: "fixed-rate-bullet", name: "Puttable", currency: "USD", startDate: "2026-01-01", maturityDate: "2029-01-01", principal: "100000",
  paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent", repayment: { kind: "Bullet" }, fixedRate: "6",
  puts: [{ firstPutDate: "2027-01-01", cleanPricePercentOfPar: "100" }]
};

const floater: FinancialArrangementDefinition = {
  templateId: "floating-rate-loan", name: "Floater", currency: "USD", startDate: "2026-01-01", maturityDate: "2026-07-01", principal: "360000",
  paymentMonths: 3, dayCount: "Actual360", rateUnit: "Percent", repayment: { kind: "Bullet" },
  floating: { indexName: "SYNTH-SOFR", spread: "1", floor: "4", cap: "7", fixings: [{ resetDate: "2026-01-01", rate: "4", source: "synthetic-fixing-feed" }] }
};

const totals = (interest: string, total: string, premium?: string) => ({
  interest, capitalizedInterest: "0", principal: "100000", fees: "0", totalPayments: total, finalBalance: "0", weightedAverageLifeYears: "1",
  firstPaymentDate: "2027-01-01", lastPaymentDate: "2029-01-01", redemptionPremium: premium
});

const base: ArrangementCallScenario = {
  scenarioId: "to-maturity", exerciseDate: null, callEntryStartDate: null, callPricePercentOfPar: null, cashFlows: [], totals: totals("18000", "118000"),
  presentValue: null, effectiveAnnualRate: "0.06", interestDeltaVsMaturity: null, totalPaymentsDeltaVsMaturity: null, engineOutputHash: "h",
  isHypothetical: true, isConfirmedRedemption: false
};

const shift = (scenario: ArrangementRateShiftScenario["scenario"], bps: number, interest: string, delta: string, effect: string, floor = 0, cap = 0,
  periods: ArrangementRateShiftScenario["periods"] = []): ArrangementRateShiftScenario => ({
  scenario, shiftBasisPoints: bps, calculated: true, totals: { ...totals(interest, interest), principal: "360000" }, interestDeltaVsBase: delta,
  totalPaymentsDeltaVsBase: delta, boundEffect: effect, floorBindingPeriods: floor, capBindingPeriods: cap, periods, engineOutputHash: "h", diagnostics: []
});

describe("FinancialArrangementSensitivityPanel", () => {
  it("renders nothing without puts or floating terms", () => {
    const { container } = render(<FinancialArrangementSensitivityPanel definition={{ ...puttable, puts: null }} discountRateUnit="Percent" />);
    expect(container).toBeEmptyDOMElement();
  });

  it("shows each hypothetical put beside the contractual case", async () => {
    api.previewFinancialArrangementPutScenarios.mockResolvedValue({
      definitionHash: "h", asOfDate: "2026-01-01", discountRateFraction: null, methodology: "Analytical only: no option value.",
      toMaturity: base,
      puts: [{
        scenarioId: "put:2027-01-01", exerciseDate: "2027-01-01", putEntryStartDate: "2027-01-01", putPricePercentOfPar: "98", cashFlows: [],
        totals: totals("6000", "104000", "-2000"), presentValue: null, effectiveAnnualRate: "0.04", interestDeltaVsMaturity: "-12000",
        totalPaymentsDeltaVsMaturity: "-14000", engineOutputHash: "h2", isHypothetical: true, isConfirmedRedemption: false
      }],
      diagnostics: [], isHypothetical: true, isOptionValue: false, isFairValue: false, grantsTransactionAuthority: false
    });
    const { container } = render(<FinancialArrangementSensitivityPanel definition={puttable} discountRateUnit="Percent" />);

    expect(screen.queryByRole("button", { name: "Shift the projected reference rate" })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Project hypothetical puts" }));

    const table = await screen.findByRole("table", { name: "Put scenario rows" });
    expect(api.previewFinancialArrangementPutScenarios).toHaveBeenCalledWith(
      { definition: puttable, discountRate: null, discountRateUnit: null }, expect.anything());
    expect(within(table).getByText("To maturity (contractual)")).toBeInTheDocument();
    expect(within(table).getByText("Hypothetical put 2027-01-01 at 98% of par")).toBeInTheDocument();
    expect(within(table).getByText("-2,000")).toBeInTheDocument();
    expect(within(table).getByText("-14,000")).toBeInTheDocument();
    expect(screen.getByText(/no redemption is recorded or confirmed/)).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("shows every shift and attributes floor and cap effects by period", async () => {
    const grid: FinancialArrangementRateShiftGrid = {
      definitionHash: "h", asOfDate: "2026-01-01", indexName: "SYNTH-SOFR", methodology: "Deterministic what-if only.",
      curveProjectedPeriods: 1, observedFixingPeriods: 1,
      scenarios: [
        shift("Down300", -300, "8140", "-910", "1820", 1, 0, [{
          paymentDate: "2026-07-01", accrualStart: "2026-04-01", accrualEnd: "2026-07-01", openingBalance: "360000", rateBasis: "ForwardCurve:SYNTH-SOFR:Down300",
          interest: "3640", unboundedInterest: "1820", interestDeltaVsBase: "-910", bound: "Floor", boundEffect: "1820"
        }]),
        shift("Base", 0, "9050", "0", "0"),
        shift("Up300", 300, "10870", "1820", "-910", 0, 1)
      ],
      diagnostics: [], isHypothetical: true, isFairValue: false, isRiskMeasure: false, grantsTransactionAuthority: false
    };
    api.previewFinancialArrangementRateShifts.mockResolvedValue(grid);
    render(<FinancialArrangementSensitivityPanel definition={floater} discountRateUnit="Percent" />);

    expect(screen.queryByRole("button", { name: "Project hypothetical puts" })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Shift the projected reference rate" }));

    const rows = await screen.findByRole("table", { name: "Rate shift rows" });
    expect(api.previewFinancialArrangementRateShifts).toHaveBeenCalledWith({ definition: floater, curvePins: null }, expect.anything());
    expect(within(rows).getByText("-300 bp")).toBeInTheDocument();
    expect(within(rows).getByText("Base (no shift)")).toBeInTheDocument();
    expect(within(rows).getByText("floor 0 · cap 1")).toBeInTheDocument();
    const attribution = screen.getByRole("table", { name: "Floor and cap attribution" });
    expect(within(attribution).getByText("Floor")).toBeInTheDocument();
    // Without floor/cap 1,820 and the floor effect 1,820 (3,640 − 1,820).
    expect(within(attribution).getAllByText("1,820")).toHaveLength(2);
    expect(within(attribution).getByText("3,640")).toBeInTheDocument();
    expect(screen.getByText(/not a risk measure/)).toBeInTheDocument();
  });

  it("refuses a malformed discount rate and an incomplete curve pin before calling the API", async () => {
    const { unmount } = render(<FinancialArrangementSensitivityPanel definition={puttable} discountRateUnit="Percent" />);
    fireEvent.change(screen.getByLabelText("Put scenario discount rate"), { target: { value: "5e2" } });
    fireEvent.click(screen.getByRole("button", { name: "Project hypothetical puts" }));
    expect(screen.getByRole("alert")).toHaveTextContent("plain decimal");
    expect(api.previewFinancialArrangementPutScenarios).not.toHaveBeenCalled();
    unmount();

    render(<FinancialArrangementSensitivityPanel definition={floater} discountRateUnit="Percent" />);
    fireEvent.click(screen.getByRole("button", { name: "Add curve pin" }));
    // Let the pin row finish loading its (empty) curve list before asserting.
    await act(async () => { await Promise.resolve(); });
    fireEvent.click(screen.getByRole("button", { name: "Shift the projected reference rate" }));
    expect(screen.getByRole("alert")).toHaveTextContent("Complete each curve pin");
    expect(api.previewFinancialArrangementRateShifts).not.toHaveBeenCalled();
  });
});
