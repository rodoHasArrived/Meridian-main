import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import * as obligationsApi from "@/lib/api/financial-arrangement-obligations.api";
import { FinancialArrangementObligationPanel } from "./financial-arrangement-obligation-panel";
import type { FinancialArrangementDefinition } from "@/types/financial-arrangement.types";
import type {
  FinancialArrangementObligationLadder,
  FinancialArrangementPeriodComparison
} from "@/types/financial-arrangement-obligations.types";

vi.mock("@/lib/api/financial-arrangement-obligations.api", () => ({
  analyzeArrangementCoverage: vi.fn(), compareFinancialArrangementPeriods: vi.fn(), buildFinancialArrangementObligationLadder: vi.fn()
}));
const api = vi.mocked(obligationsApi);

const bullet: FinancialArrangementDefinition = {
  templateId: "fixed-rate-bullet", name: "Bullet", currency: "USD", startDate: "2026-01-01", maturityDate: "2028-01-01",
  principal: "100000", paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent", repayment: { kind: "Bullet" }, fixedRate: "6"
};
const amortizing: FinancialArrangementDefinition = {
  ...bullet, templateId: "fixed-rate-amortizing-loan", name: "Amortizing", repayment: { kind: "EqualPrincipal" }
};

// Hand-worked: bullet 6,000 / 106,000; equal principal 56,000 / 53,000 → deltas +50,000 then −53,000, cumulative −3,000.
const periods: FinancialArrangementPeriodComparison = {
  summary: {
    currency: "USD", asOfDate: "2026-01-01", discountRateFraction: null, methodology: "summary", diagnostics: [], isFairValue: false,
    rows: [
      { name: "Bullet", templateId: "fixed-rate-bullet", definitionHash: "a", calculated: true, totals: null, presentValue: null, effectiveAnnualCost: null,
        totalPaymentsDelta: null, interestDelta: null, feesDelta: null, presentValueDelta: null, diagnostics: [] },
      { name: "Amortizing", templateId: "fixed-rate-amortizing-loan", definitionHash: "b", calculated: true, totals: null, presentValue: null,
        effectiveAnnualCost: null, totalPaymentsDelta: "-3000", interestDelta: "-3000", feesDelta: "0", presentValueDelta: null, diagnostics: [] }
    ]
  },
  periods: [
    { date: "2027-01-01", amounts: [{ interest: "6000", principal: "0", fees: "0", net: "6000" }, { interest: "6000", principal: "50000", fees: "0", net: "56000" }],
      deltas: [null, { interest: "0", principal: "50000", fees: "0", net: "50000" }], cumulativeNetDelta: [null, "50000"] },
    { date: "2028-01-01", amounts: [{ interest: "6000", principal: "100000", fees: "0", net: "106000" }, { interest: "3000", principal: "50000", fees: "0", net: "53000" }],
      deltas: [null, { interest: "-3000", principal: "-50000", fees: "0", net: "-53000" }], cumulativeNetDelta: [null, "-3000"] }
  ],
  reconciliations: [{
    alternativeIndex: 1, name: "Amortizing", interestDelta: "-3000", principalDelta: "0", feesDelta: "0", netDelta: "-3000", totalsPaymentsDelta: "-3000",
    reconciles: true, firstDivergenceDate: "2027-01-01", cumulativeSignChanges: ["2028-01-01"], largestCumulativeExcess: "50000",
    largestCumulativeExcessDate: "2027-01-01", largestCumulativeShortfall: "-3000", largestCumulativeShortfallDate: "2028-01-01"
  }],
  methodology: "Period methodology.", diagnostics: [], isHypothetical: true, isFairValue: false, isComplete: true
};

const ladder: FinancialArrangementObligationLadder = {
  asOfDate: "2026-01-01", bucket: "Quarter",
  rows: [
    { currency: "USD", bucketStart: "2026-01-01", bucketEnd: "2026-03-31", certainty: "Contractual", advances: "-100000", interest: "0", principal: "0", fees: "0",
      receipts: "0", payments: "100000", lineCount: 1, net: "-100000" },
    { currency: "USD", bucketStart: "2026-07-01", bucketEnd: "2026-09-30", certainty: "ProjectedFromCurve", advances: "0", interest: "1263.88888889", principal: "0",
      fees: "0", receipts: "1263.88888889", payments: "0", lineCount: 1, net: "1263.88888889" }
  ],
  currencyTotals: [{ currency: "USD", contractualNet: "1250", projectedNet: "1263.88888889", receipts: "101263.88888889", payments: "100000", net: "2513.88888889" }],
  sources: [
    { index: 0, name: "Floater", definitionHash: "f", currency: "USD", perspective: "Lender", included: true, advanceAmount: "-100000", netCash: "2513.88888889",
      reconciles: true, excludedContingencies: [], diagnostics: [] },
    { index: 1, name: "Unfixed floater", definitionHash: "g", currency: "USD", perspective: "Lender", included: false, advanceAmount: null, netCash: null,
      reconciles: false, excludedContingencies: ["Issuer call from 2027-01-01 at 102% of par: retained, not exercised."],
      diagnostics: [{ code: "ForwardCurveMissing", severity: "Error", field: "calculation", message: "A reset needs a pinned forward curve." }] }
  ],
  methodology: "Ladder methodology.", isHypothetical: true, isSettledCash: false, isFairValue: false, grantsTransactionAuthority: false, isComplete: false,
  diagnostics: [{ code: "ArrangementExcluded", severity: "Warning", field: "arrangements", message: "At least one arrangement is excluded." }]
};

beforeEach(() => vi.resetAllMocks());

describe("arrangement obligations panel", () => {
  it("checks simultaneous borrower obligations with exact cash text and clears stale deficits on edit", async () => {
    const borrower = { ...bullet, perspective: "Borrower" as const };
    const complete: FinancialArrangementObligationLadder = {
      ...ladder, isComplete: true, diagnostics: [], sources: [{ ...ladder.sources[0]!, perspective: "Borrower" }]
    };
    api.buildFinancialArrangementObligationLadder.mockResolvedValue(complete);
    api.analyzeArrangementCoverage.mockResolvedValue({
      ladder: complete, isComplete: true, methodology: "Gross cash", diagnostics: [],
      currencies: [{ currency: "USD", firstShortfall: "2027-01-01", peakShortfallDate: "2027-01-01",
        additionalOpeningCash: "0.00000001", days: [
          { date: "2027-01-01", funding: "0", principal: "0", fees: "0", interest: "6000",
            contractual: "6000", projectedFromCurve: "0", projectedFromAssumedDraws: "0", headroom: "-0.00000001", extraCashIfFundingMissed: null }
        ] }]
    });
    const { container } = render(<FinancialArrangementObligationPanel alternatives={[borrower]} />);
    fireEvent.click(screen.getByRole("button", { name: "Build obligation ladder" }));
    const opening = await screen.findByLabelText("USD opening cash");
    const check = screen.getByRole("button", { name: "Check coverage" });
    expect(check).toBeDisabled();
    fireEvent.change(opening, { target: { value: "5999.99999999" } });
    fireEvent.click(screen.getByRole("button", { name: "Add USD funding" }));
    fireEvent.change(screen.getByLabelText("USD funding 1"), { target: { value: "110000" } });
    fireEvent.change(screen.getByLabelText("USD funding 1 date"), { target: { value: "2028-01-01" } });
    fireEvent.click(check);
    expect(await screen.findByText(/First shortfall 2027-01-01/)).toBeVisible();
    expect(api.analyzeArrangementCoverage).toHaveBeenCalledWith(
      { arrangements: [borrower], asOfDate: "2026-01-01", bucket: "Month" },
      [{ currency: "USD", date: "2026-01-01", amount: "5999.99999999" },
        { currency: "USD", date: "2028-01-01", amount: "110000" }], expect.anything());
    expect((await axe(container)).violations).toEqual([]);
    fireEvent.change(opening, { target: { value: "6000" } });
    expect(screen.queryByText(/First shortfall/)).toBeNull();
  });

  it("explains differences by payment date with a reconciliation to totals", async () => {
    api.compareFinancialArrangementPeriods.mockResolvedValue(periods);
    const { container } = render(<FinancialArrangementObligationPanel alternatives={[bullet, amortizing]} discountRate="5" rateUnit="Percent" />);

    fireEvent.click(screen.getByRole("button", { name: "Explain by period" }));

    expect(await screen.findByRole("table", { name: "Payments by date" })).toBeInTheDocument();
    expect(api.compareFinancialArrangementPeriods).toHaveBeenCalledWith(
      { alternatives: [bullet, amortizing], discountRate: "5", discountRateUnit: "Percent" }, expect.objectContaining({ signal: expect.any(AbortSignal) }));
    expect(screen.getByText("-53,000")).toBeInTheDocument();
    const reconciliation = screen.getByRole("list", { name: "Period reconciliation" });
    expect(reconciliation).toHaveTextContent("period differences add back to the totals");
    expect(reconciliation).toHaveTextContent("Running difference changes sign on 2028-01-01.");
    expect(reconciliation).toHaveTextContent("Pays up to 50,000 more by 2027-01-01.");
    expect(reconciliation).toHaveTextContent("Pays up to 3,000 less by 2028-01-01.");
    expect(reconciliation).not.toHaveTextContent("-3,000 less");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("disables the period explanation for a single arrangement but still builds a ladder", async () => {
    api.buildFinancialArrangementObligationLadder.mockResolvedValue(ladder);
    const { container } = render(<FinancialArrangementObligationPanel alternatives={[bullet]} />);

    expect(screen.getByRole("button", { name: "Explain by period" })).toBeDisabled();
    expect(screen.getByLabelText("Ladder as of")).toHaveValue("2026-01-01");
    fireEvent.change(screen.getByLabelText("Ladder bucket"), { target: { value: "Quarter" } });
    fireEvent.click(screen.getByRole("button", { name: "Build obligation ladder" }));

    await waitFor(() => expect(api.buildFinancialArrangementObligationLadder).toHaveBeenCalledWith(
      { arrangements: [bullet], asOfDate: "2026-01-01", bucket: "Quarter" }, expect.objectContaining({ signal: expect.any(AbortSignal) })));
    expect(await screen.findByText(/not settled cash/)).toHaveTextContent("incomplete: see excluded arrangements");
    expect(screen.getByText("Projected (forward curve)")).toBeInTheDocument();
    expect(screen.getByRole("list", { name: "Ladder totals by currency" })).toHaveTextContent("USD: net 2,513.88888889 (contractual 1,250, projected 1,263.88888889)");
    const sources = screen.getByRole("list", { name: "Ladder sources" });
    expect(sources).toHaveTextContent("Unfixed floater (USD, Lender): excluded · A reset needs a pinned forward curve.");
    expect(sources).toHaveTextContent("retained, not exercised");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("drops a pending ladder when its as-of date changes so an earlier result never reappears", async () => {
    let resolve!: (value: FinancialArrangementObligationLadder) => void;
    api.buildFinancialArrangementObligationLadder.mockImplementationOnce(() => new Promise((done) => { resolve = done; }));
    render(<FinancialArrangementObligationPanel alternatives={[bullet]} />);

    fireEvent.click(screen.getByRole("button", { name: "Build obligation ladder" }));
    await waitFor(() => expect(screen.getByRole("button", { name: "Building…" })).toBeInTheDocument());
    const signal = api.buildFinancialArrangementObligationLadder.mock.calls[0][1]?.signal;
    fireEvent.change(screen.getByLabelText("Ladder as of"), { target: { value: "2026-06-01" } });

    expect(signal?.aborted).toBe(true);
    expect(screen.getByRole("button", { name: "Build obligation ladder" })).toBeEnabled();
    resolve(ladder);
    await Promise.resolve();
    expect(screen.queryByRole("table", { name: "Obligations by bucket" })).not.toBeInTheDocument();
  });

  it("clears a stale result when the arrangements change and reports a failure", async () => {
    api.compareFinancialArrangementPeriods.mockResolvedValueOnce(periods).mockRejectedValueOnce(new Error("boom"));
    const { rerender } = render(<FinancialArrangementObligationPanel alternatives={[bullet, amortizing]} />);
    fireEvent.click(screen.getByRole("button", { name: "Explain by period" }));
    expect(await screen.findByRole("table", { name: "Payments by date" })).toBeInTheDocument();

    rerender(<FinancialArrangementObligationPanel alternatives={[amortizing, bullet]} />);
    await waitFor(() => expect(screen.queryByRole("table", { name: "Payments by date" })).not.toBeInTheDocument());

    fireEvent.click(screen.getByRole("button", { name: "Explain by period" }));
    expect(await screen.findByRole("alert")).toBeInTheDocument();
  });
});
