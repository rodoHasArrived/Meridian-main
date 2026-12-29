import { apiPostJson } from "@/lib/api";
import { ArrangementStudyReplay } from "./financial-arrangement-study";
vi.mock("@/lib/api", () => ({ apiPostJson: vi.fn(), apiPostBlob: vi.fn(), apiGetJson: async () => [] }));
import { act, fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axe } from "jest-axe";
import * as revisionsApi from "@/lib/api/financial-arrangement-revisions.api";
import { FinancialArrangementRevisionPanel } from "./financial-arrangement-revision-panel";
import type { ArrangementCashFlowTotals, FinancialArrangementDefinition, FinancialArrangementPreview } from "@/types/financial-arrangement.types";
import type { FinancialArrangementRevisionHistory } from "@/types/financial-arrangement-revisions.types";

vi.mock("@/lib/api/financial-arrangement-revisions.api", () => ({
  reconstructFinancialArrangementRevisions: vi.fn()
}));

const api = vi.mocked(revisionsApi);
afterEach(() => vi.resetAllMocks());

const bullet: FinancialArrangementDefinition = {
  templateId: "fixed-rate-bullet", name: "Synthetic bullet", currency: "USD", startDate: "2026-01-01", maturityDate: "2029-01-01",
  principal: "100000", paymentMonths: 12, dayCount: "Thirty360", rateUnit: "Percent", repayment: { kind: "Bullet" }, fixedRate: "5"
};

const totals = (interest: string, total: string): ArrangementCashFlowTotals => ({
  interest, capitalizedInterest: "0", principal: "100000", fees: "0", totalPayments: total, finalBalance: "0",
  weightedAverageLifeYears: "3", firstPaymentDate: "2027-01-01", lastPaymentDate: "2029-01-01"
});

// Hand-worked (see the C# regression): 5% → 6% from 2027-01-01 adds 1,000 to each of the last two coupons.
const repricedTerms = { definition: { ...bullet, rateRevisions: [] }, totals: totals("17000", "117000") } as unknown as FinancialArrangementPreview;
const history: FinancialArrangementRevisionHistory = {
  revisions: [
    { revisionNumber: 0, revisionId: "original", recordedOn: "2025-12-15", effectiveDate: null, reason: null, definition: bullet, definitionHash: "h0",
      totals: totals("15000", "115000"), changesFromPrior: [], effectiveBeforeRecorded: false },
    { revisionNumber: 1, revisionId: "rev-1", recordedOn: "2026-11-30", effectiveDate: "2027-01-01", reason: "Synthetic repricing", definition: bullet, definitionHash: "h1",
      totals: totals("17000", "117000"), effectiveBeforeRecorded: false,
      changesFromPrior: [
        { date: "2028-01-01", component: "Interest", original: "5000", amended: "6000", delta: "1000" },
        { date: "2029-01-01", component: "Interest", original: "5000", amended: "6000", delta: "1000" }
      ] }
  ],
  asRecordedOn: null,
  revisionInForce: 1,
  termsInForce: repricedTerms,
  governingRevisions: [
    { date: "2027-01-01", component: "Interest", componentId: "main", amount: "5000", revisionNumber: 0, revisionId: "original" },
    { date: "2028-01-01", component: "Interest", componentId: "main", amount: "6000", revisionNumber: 1, revisionId: "rev-1" }
  ],
  diagnostics: [],
  methodology: "Revision 0 is the original definition.",
  accountingImpact: "NotDetermined: an amendment preview is not an accounting adjustment.",
  isHypothetical: true, isApplied: false, isPostable: false, grantsTransactionAuthority: false, isComplete: true
};

function fillRevision() {
  fireEvent.change(screen.getByLabelText("Original recorded on"), { target: { value: "2025-12-15" } });
  fireEvent.change(screen.getByLabelText("Revision 1 recorded on"), { target: { value: "2026-11-30" } });
  fireEvent.change(screen.getByLabelText("Revision 1 effective date"), { target: { value: "2027-01-01" } });
  fireEvent.change(screen.getByLabelText("Revision 1 new rate"), { target: { value: "6" } });
  fireEvent.change(screen.getByLabelText("Revision 1 reason"), { target: { value: "Synthetic repricing" } });
}

describe("FinancialArrangementRevisionPanel", () => {
  it("binds funding to the original submitted history and discards it after an amendment edit", async () => {
    api.reconstructFinancialArrangementRevisions.mockResolvedValue(history);
    const original = { ...bullet, perspective: "Borrower" as const };
    vi.mocked(apiPostJson).mockResolvedValue({ content: { coverage: {
      isComplete: true, diagnostics: [], ladder: { isComplete: true }, currencies: [], methodology: "Gross payments"
    } } });
    render(<FinancialArrangementRevisionPanel definition={original} />);
    fillRevision();
    fireEvent.click(screen.getByRole("button", { name: "Reconstruct revision history" }));
    fireEvent.change(await screen.findByLabelText("USD opening cash"), { target: { value: "115000.00000001" } });
    fireEvent.click(screen.getByRole("button", { name: "Check coverage" }));
    expect(await screen.findByText("Save funding study")).toBeEnabled();
    expect(apiPostJson).toHaveBeenCalledWith("/api/financial-arrangements/study/export", {
      history: api.reconstructFinancialArrangementRevisions.mock.calls[0][0],
      funding: [{ currency: "USD", date: "2026-01-01", amount: "115000.00000001" }]
    }, expect.objectContaining({ allowDevelopmentFallback: false }));
    fireEvent.change(screen.getByLabelText("Revision 1 new rate"), { target: { value: "7" } });
    expect(screen.queryByText("Save funding study")).toBeNull();
    expect(screen.queryByText("Save revision history")).toBeNull();
  });

  it("sends the unmodified file and withdraws an accepted replay when a changed file is refused", async () => {
    const raw = '{"example":9007199254740993.125}';
    const load = () => {
      const file = new File([raw], "study.json");
      Object.defineProperty(file, "text", { value: async () => raw });
      fireEvent.change(screen.getByLabelText("Replay a revision or funding study"), { target: { files: [file] } });
    };
    vi.mocked(apiPostJson).mockResolvedValueOnce({ content: { history, coverage: null }, contentHash: "verified" })
      .mockRejectedValueOnce(new Error("Invalid study"));
    render(<ArrangementStudyReplay />);
    load();
    expect(await screen.findByText(/rev-1 \(in force\)/)).toHaveTextContent("117,000 USD");
    expect(apiPostJson).toHaveBeenCalledWith("/api/financial-arrangements/study/replay", { packageJson: raw }, expect.anything());
    load();
    expect(await screen.findByRole("alert")).toBeVisible();
    expect(screen.queryByText(/rev-1 \(in force\)/)).toBeNull();
  });

  it("refuses an amendment without a reason before calling the API", () => {
    render(<FinancialArrangementRevisionPanel definition={bullet} />);
    fillRevision();
    fireEvent.change(screen.getByLabelText("Revision 1 reason"), { target: { value: " " } });
    fireEvent.click(screen.getByRole("button", { name: "Reconstruct revision history" }));
    expect(screen.getByRole("alert")).toHaveTextContent("record why the terms change");
    expect(api.reconstructFinancialArrangementRevisions).not.toHaveBeenCalled();
  });

  it("refuses a rate that is not a plain decimal rather than guessing its unit", () => {
    render(<FinancialArrangementRevisionPanel definition={bullet} />);
    fillRevision();
    fireEvent.change(screen.getByLabelText("Revision 1 new rate"), { target: { value: "6%" } });
    fireEvent.click(screen.getByRole("button", { name: "Reconstruct revision history" }));
    expect(screen.getByRole("alert")).toHaveTextContent("plain decimal number in Percent");
    expect(api.reconstructFinancialArrangementRevisions).not.toHaveBeenCalled();
  });

  it("sends exact strings and shows each revision and which revision set each cash line", async () => {
    api.reconstructFinancialArrangementRevisions.mockResolvedValue(history);
    const { container } = render(<FinancialArrangementRevisionPanel definition={bullet} />);
    fillRevision();
    fireEvent.click(screen.getByRole("button", { name: "Reconstruct revision history" }));

    const revisions = await screen.findByRole("table", { name: "Arrangement revisions" });
    expect(api.reconstructFinancialArrangementRevisions).toHaveBeenCalledWith(
      {
        original: bullet,
        originalRecordedOn: "2025-12-15",
        amendments: [{ revisionId: "rev-1", recordedOn: "2026-11-30",
          amendment: { effectiveDate: "2027-01-01", reason: "Synthetic repricing", newRate: "6", newMaturityDate: null } }],
        asRecordedOn: null
      },
      expect.anything());
    expect(within(revisions).getByText("115,000")).toBeInTheDocument();
    expect(within(revisions).getByText("1 · rev-1 (in force)")).toBeInTheDocument();
    expect(screen.getByLabelText("Terms in force")).toHaveTextContent("Latest recorded terms: revision 1 (rev-1)");
    const lines = screen.getByRole("table", { name: "Cash lines by governing revision" });
    expect(within(lines).getByText("0 · original")).toBeInTheDocument();
    expect(within(lines).getByText("6,000")).toBeInTheDocument();
    expect(screen.getByText(/not applied · not postable/)).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("withdraws a shown history when an input changes", async () => {
    api.reconstructFinancialArrangementRevisions.mockResolvedValue(history);
    render(<FinancialArrangementRevisionPanel definition={bullet} />);
    fillRevision();
    fireEvent.click(screen.getByRole("button", { name: "Reconstruct revision history" }));
    await screen.findByRole("table", { name: "Arrangement revisions" });

    act(() => { fireEvent.change(screen.getByLabelText("Terms as recorded on"), { target: { value: "2026-06-30" } }); });
    expect(screen.queryByRole("table", { name: "Arrangement revisions" })).not.toBeInTheDocument();
  });

  it("sends a new spread with its as-of date for a floating arrangement, and no fixed rate", async () => {
    api.reconstructFinancialArrangementRevisions.mockResolvedValue(history);
    render(<FinancialArrangementRevisionPanel definition={{ ...bullet, fixedRate: null, floating: { indexName: "SYNTH", spread: "2" } }} />);
    expect(screen.queryByLabelText("Revision 1 new rate")).toBeNull();
    expect(screen.queryByLabelText("Revision 1 cancelled commitment")).toBeNull();
    for (const [label, value] of [["Original recorded on", "2025-12-15"], ["Revision history as-of date", "2026-07-01"], ["Revision 1 recorded on", "2026-06-15"],
      ["Revision 1 effective date", "2026-07-01"], ["Revision 1 new spread", " 1 "], ["Revision 1 reason", "Repriced"]])
      fireEvent.change(screen.getByLabelText(label), { target: { value } });
    fireEvent.click(screen.getByRole("button", { name: "Add curve pin" }));
    fireEvent.click(screen.getByRole("button", { name: "Reconstruct revision history" }));
    expect(await screen.findByText(/Complete each curve pin/)).toBeInTheDocument();
    expect(api.reconstructFinancialArrangementRevisions).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: /Remove/ }));
    fireEvent.click(screen.getByRole("button", { name: "Reconstruct revision history" }));
    await screen.findByLabelText("Revision history result");
    const request = api.reconstructFinancialArrangementRevisions.mock.calls[0][0];
    expect(request.asOfDate).toBe("2026-07-01");
    expect("curvePins" in request).toBe(false);
    expect(request.amendments?.[0].amendment).toEqual({ effectiveDate: "2026-07-01", reason: "Repriced", newRate: null, newMaturityDate: null, newSpread: "1" });
  });

  it("sends a cancellation of undrawn commitment for a delayed-draw arrangement", async () => {
    api.reconstructFinancialArrangementRevisions.mockResolvedValue(history);
    render(<FinancialArrangementRevisionPanel definition={{ ...bullet, delayedDraw: { commitmentTerminationDate: "2027-07-01", draws: [{ date: "2026-01-01", amount: "40000" }] } }} />);
    for (const [label, value] of [["Original recorded on", "2025-12-15"], ["Revision 1 recorded on", "2026-09-20"], ["Revision 1 effective date", "2026-10-01"],
      ["Revision 1 cancelled commitment", "20000.50"], ["Revision 1 reason", "Notice"]])
      fireEvent.change(screen.getByLabelText(label), { target: { value } });
    fireEvent.click(screen.getByRole("button", { name: "Reconstruct revision history" }));
    await screen.findByLabelText("Revision history result");
    expect(api.reconstructFinancialArrangementRevisions.mock.calls[0][0].amendments?.[0].amendment)
      .toEqual({ effectiveDate: "2026-10-01", reason: "Notice", newRate: null, newMaturityDate: null, cancelCommitment: "20000.50" });
  });

  it("sends fee, floor, cap and repayment changes, and never guesses how principal is repaid", async () => {
    api.reconstructFinancialArrangementRevisions.mockResolvedValue(history);
    const loan: FinancialArrangementDefinition = {
      ...bullet, fixedRate: null, floating: { indexName: "SYNTH", spread: "2" }, repayment: { kind: "EqualPrincipal" },
      fees: [{ feeId: "upfront", kind: "Upfront", basis: "FixedAmount", amount: "5" }, { feeId: "agency", kind: "PeriodicFixed", basis: "FixedAmount", amount: "100" }]
    };
    render(<FinancialArrangementRevisionPanel definition={loan} />);
    const set = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });
    for (const [label, value] of [["Original recorded on", "2025-12-15"], ["Revision 1 recorded on", "2026-12-01"], ["Revision 1 effective date", "2027-01-01"], ["Revision 1 reason", "Amend and extend"], ["Revision 1 new maturity", "2031-01-01"]]) set(label, value);
    const run = () => fireEvent.click(screen.getByRole("button", { name: "Reconstruct revision history" }));
    run();
    expect(await screen.findByText(/how remaining principal is repaid/)).toBeInTheDocument();
    set("Revision 1 remaining principal", "StateInstallments");
    set("Revision 1 installments", "2028-01-01 10000.50\nsoon 5");
    run();
    expect(await screen.findByText(/one installment per line/)).toBeInTheDocument();
    expect(api.reconstructFinancialArrangementRevisions).not.toHaveBeenCalled();
    set("Revision 1 installments", "2028-01-01 10000.50\n");
    expect(screen.queryByRole("option", { name: "upfront" })).toBeNull();
    set("Revision 1 fee", "agency");
    set("Revision 1 new fee", "150");
    fireEvent.click(screen.getByLabelText("Revision 1 replace floor and cap"));
    set("Revision 1 new floor", "1");
    run();
    await screen.findByLabelText("Revision history result");
    expect(api.reconstructFinancialArrangementRevisions.mock.calls[0][0].amendments?.[0].amendment).toEqual({
      effectiveDate: "2027-01-01", reason: "Amend and extend", newRate: null, newMaturityDate: "2031-01-01", newFee: { feeId: "agency", amount: "150" }, newBounds: { floor: "1", cap: null },
      reamortization: { election: "StateInstallments", installments: [{ paymentDate: "2028-01-01", amount: "10000.50" }] }
    });
  });
});
