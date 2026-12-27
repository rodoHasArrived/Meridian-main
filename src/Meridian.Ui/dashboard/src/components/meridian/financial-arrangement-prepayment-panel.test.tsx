import { act, fireEvent, render, screen, within, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import * as arrangementApi from "@/lib/api/financial-arrangement.api";
import { FinancialArrangementPrepaymentPanel } from "./financial-arrangement-prepayment-panel";
import type {
  ArrangementCashFlowTotals,
  FinancialArrangementDefinition,
  FinancialArrangementPrepaymentScenario
} from "@/types/financial-arrangement.types";

vi.mock("@/lib/api/financial-arrangement.api", () => ({
  previewFinancialArrangementPrepaymentScenario: vi.fn()
}));

const api = vi.mocked(arrangementApi);
afterEach(() => vi.resetAllMocks());

const loan: FinancialArrangementDefinition = {
  templateId: "fixed-rate-amortizing-loan", name: "Prepayable", currency: "USD", startDate: "2026-01-01", maturityDate: "2031-01-01",
  principal: "100000", paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent", repayment: { kind: "EqualPrincipal" }, fixedRate: "6",
  prepayment: { feeRate: "2" }
};

const totals = (interest: string, fees: string, total: string, last: string, wal: string): ArrangementCashFlowTotals => ({
  interest, capitalizedInterest: "0", principal: "100000", fees, totalPayments: total, finalBalance: "0",
  weightedAverageLifeYears: wal, firstPaymentDate: "2027-01-01", lastPaymentDate: last
});

// Hand-worked: prepaying 30,000 after year one with installments preserved (see the C# regression).
const result: FinancialArrangementPrepaymentScenario = {
  definitionHash: "h", asOfDate: "2026-01-01", application: "PreserveInstallments", discountRateFraction: null,
  methodology: "Analytical only: never a confirmed prepayment.",
  contractual: { cashFlows: [], totals: totals("18000", "0", "118000", "2031-01-01", "3.00164384"), presentValue: null, effectiveAnnualRate: null, engineOutputHash: "a" },
  prepaid: { cashFlows: [], totals: totals("11400", "600", "112000", "2030-01-01", "1.90082192"), presentValue: null, effectiveAnnualRate: null, engineOutputHash: "b" },
  applied: [{ date: "2027-01-01", amount: "30000", balanceBefore: "80000", balanceAfter: "50000", fee: "600", repaysInFull: false }],
  deltas: [{ date: "2031-01-01", component: "Interest", original: "1200", amended: "0", delta: "-1200" }],
  interestDelta: "-6600", feesDelta: "600", totalPaymentsDelta: "-6000", presentValueDelta: null, weightedAverageLifeDeltaYears: "-1.10082192",
  contractualFinalPaymentDate: "2031-01-01", prepaidFinalPaymentDate: "2030-01-01", diagnostics: [],
  isHypothetical: true, isConfirmedPrepayment: false, isFairValue: false, isPostable: false, grantsTransactionAuthority: false, isCalculated: true
};

function fill(date: string, amount: string) {
  fireEvent.change(screen.getByLabelText("Prepayment date"), { target: { value: date } });
  fireEvent.change(screen.getByLabelText("Prepaid principal"), { target: { value: amount } });
}

describe("FinancialArrangementPrepaymentPanel", () => {
  it("renders nothing when the definition states no prepayment right", () => {
    const { container } = render(<FinancialArrangementPrepaymentPanel definition={{ ...loan, prepayment: null }} discountRateUnit="Percent" />);
    expect(container).toBeEmptyDOMElement();
  });

  it("requires the installment election before calling the API", () => {
    render(<FinancialArrangementPrepaymentPanel definition={loan} discountRateUnit="Percent" />);
    fill("2027-01-01", "30000");
    fireEvent.click(screen.getByRole("button", { name: "Project hypothetical prepayment" }));
    expect(screen.getByRole("alert")).toHaveTextContent("never assumed");
    expect(api.previewFinancialArrangementPrepaymentScenario).not.toHaveBeenCalled();
  });

  it("shows the contractual schedule beside the prepaid case with exact decimal strings", async () => {
    api.previewFinancialArrangementPrepaymentScenario.mockResolvedValue(result);
    const { container } = render(<FinancialArrangementPrepaymentPanel definition={loan} discountRateUnit="Percent" />);
    fill("2027-01-01", "30000");
    fireEvent.change(screen.getByLabelText("Prepayment application"), { target: { value: "PreserveInstallments" } });
    fireEvent.click(screen.getByRole("button", { name: "Project hypothetical prepayment" }));

    const table = await screen.findByRole("table", { name: "Prepayment scenario rows" });
    expect(api.previewFinancialArrangementPrepaymentScenario).toHaveBeenCalledWith(
      { definition: loan, prepayments: [{ date: "2027-01-01", amount: "30000" }], application: "PreserveInstallments", discountRate: null, discountRateUnit: null },
      expect.anything());
    expect(within(table).getByText("Contractual schedule")).toBeInTheDocument();
    expect(within(table).getByText("118,000")).toBeInTheDocument();
    expect(within(table).getByText("112,000")).toBeInTheDocument();
    expect(within(table).getByText("2030-01-01")).toBeInTheDocument();
    expect(screen.getByLabelText("Prepayment deltas")).toHaveTextContent("Δ interest -6,600");
    expect(screen.getByLabelText("Applied prepayments")).toHaveTextContent("prepaid 30,000 of 80,000 available");
    expect(screen.getByText(/not a confirmed prepayment/)).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("shows refusals without a projection table", async () => {
    api.previewFinancialArrangementPrepaymentScenario.mockResolvedValue({
      ...result, prepaid: null, applied: [], deltas: [], isCalculated: false,
      diagnostics: [{ code: "PrepaymentExceedsBalance", severity: "Error", field: "prepayments", message: "On 2027-01-01 the balance after scheduled principal is 80000." }]
    });
    render(<FinancialArrangementPrepaymentPanel definition={loan} discountRateUnit="Percent" />);
    fill("2027-01-01", "90000");
    fireEvent.change(screen.getByLabelText("Prepayment application"), { target: { value: "PreserveInstallments" } });
    fireEvent.click(screen.getByRole("button", { name: "Project hypothetical prepayment" }));

    expect(await screen.findByText(/balance after scheduled principal is 80000/)).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Prepayment scenario rows" })).not.toBeInTheDocument();
  });

  it("discards a pending response when an input changes before it arrives", async () => {
    let resolve: (value: FinancialArrangementPrepaymentScenario) => void = () => {};
    let signal: AbortSignal | undefined;
    api.previewFinancialArrangementPrepaymentScenario.mockImplementation((_request, options) => {
      signal = options?.signal;
      return new Promise((r) => { resolve = r; });
    });
    render(<FinancialArrangementPrepaymentPanel definition={loan} discountRateUnit="Percent" />);
    fill("2027-01-01", "30000");
    fireEvent.change(screen.getByLabelText("Prepayment application"), { target: { value: "PreserveInstallments" } });
    fireEvent.click(screen.getByRole("button", { name: "Project hypothetical prepayment" }));

    fireEvent.change(screen.getByLabelText("Prepayment application"), { target: { value: "RecastInstallments" } });
    expect(signal?.aborted).toBe(true);
    await act(async () => { resolve(result); });

    expect(screen.queryByRole("table", { name: "Prepayment scenario rows" })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Project hypothetical prepayment" })).toBeEnabled();
  });

  it("reports the exact inputs of a calculated scenario for evidence and clears them when an input changes", async () => {
    api.previewFinancialArrangementPrepaymentScenario.mockResolvedValue(result);
    const onRetainableChange = vi.fn();
    render(<FinancialArrangementPrepaymentPanel definition={loan} discountRateUnit="Percent" onRetainableChange={onRetainableChange} />);
    expect(onRetainableChange).toHaveBeenLastCalledWith(null);
    fill("2027-01-01", "30000");
    fireEvent.change(screen.getByLabelText("Prepayment application"), { target: { value: "PreserveInstallments" } });
    fireEvent.click(screen.getByRole("button", { name: "Project hypothetical prepayment" }));
    await screen.findByRole("table", { name: "Prepayment scenario rows" });

    // Published from a passive effect, which can flush after the table appears.
    await waitFor(() => expect(onRetainableChange).toHaveBeenLastCalledWith({
      prepayments: [{ date: "2027-01-01", amount: "30000" }], application: "PreserveInstallments", discountRate: null, discountRateUnit: null
    }));
    fireEvent.change(screen.getByLabelText("Prepaid principal"), { target: { value: "40000" } });
    expect(onRetainableChange).toHaveBeenLastCalledWith(null);
  });

  it("never offers a refused scenario for evidence", async () => {
    api.previewFinancialArrangementPrepaymentScenario.mockResolvedValue({
      ...result, prepaid: null, isCalculated: false,
      diagnostics: [{ code: "PrepaymentExceedsBalance", severity: "Error", field: "prepayments", message: "exceeds" }]
    });
    const onRetainableChange = vi.fn();
    render(<FinancialArrangementPrepaymentPanel definition={loan} discountRateUnit="Percent" onRetainableChange={onRetainableChange} />);
    fill("2027-01-01", "90000");
    fireEvent.change(screen.getByLabelText("Prepayment application"), { target: { value: "PreserveInstallments" } });
    fireEvent.click(screen.getByRole("button", { name: "Project hypothetical prepayment" }));
    await screen.findByText(/PrepaymentExceedsBalance/);
    expect(onRetainableChange).not.toHaveBeenCalledWith(expect.objectContaining({ prepayments: expect.anything() }));
  });
});
