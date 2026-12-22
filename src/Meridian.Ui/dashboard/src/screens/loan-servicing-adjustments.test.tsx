import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

import * as api from "@/lib/api/loan-servicing.api";
import { ApiError } from "@/lib/api-errors";
import { LoanServicingAdjustments } from "@/screens/loan-servicing-adjustments";
import { adjustmentsFor } from "@/screens/loan-servicing.view-model";
import type { LoanContractDetail, LoanServicingState } from "@/types/loan-servicing.types";

vi.mock("@/lib/api/loan-servicing.api");
const servicing = vi.mocked(api);
const loanId = "11111111-1111-1111-1111-111111111111";
const balances = { principalOutstanding: 200_000, interestAccruedUnpaid: 0, commitmentFeeAccruedUnpaid: 0, feesAccruedUnpaid: 0, penaltyAccruedUnpaid: 0, prepaidInterest: 0, unappliedCash: 0 };
const press = { collateralId: "c1", collateralType: 1, description: "Printing press", estimatedValue: 500, currency: 0, appraisalDate: "2026-03-01" };

function state(overrides: Partial<LoanServicingState> = {}): LoanServicingState {
  return { loanId, status: 2, currentCommitment: 1_000_000, totalDrawn: 200_000, availableToDraw: 800_000, balances, lastAccrualDate: null, lastPaymentDate: null, servicingRevision: 2, isPikToggled: false, collateral: [], ...overrides };
}

const onRecorded = vi.fn();
const choose = async (label: string, loan = state()) => {
  const user = userEvent.setup();
  render(<LoanServicingAdjustments loanId={loanId} currency="USD" state={loan} onRecorded={onRecorded} />);
  await user.selectOptions(screen.getByLabelText("Other servicing actions"), label);
  return { user, form: await screen.findByRole("form", { name: label }) };
};

beforeEach(() => vi.resetAllMocks());

describe("LoanServicingAdjustments", () => {
  it("offers only actions that apply to the loan", () => {
    expect(adjustmentsFor(state({ status: 0, balances: { ...balances, principalOutstanding: 0 } }))).toEqual(["addCollateral"]);
    expect(adjustmentsFor(state({ status: 5 }))).toEqual(["status"]);
    // The server accepts use of held cash only on an Active loan.
    expect(adjustmentsFor(state({ status: 6, balances: { ...balances, unappliedCash: 5 } }))).not.toContain("refundCash");
    expect(adjustmentsFor(state())).toEqual(["fee", "addCollateral", "pik", "status", "restructure", "writeOff"]);
    expect(adjustmentsFor(state({ balances: { ...balances, unappliedCash: 5 }, collateral: [press] })))
      .toEqual(["fee", "applyCash", "refundCash", "addCollateral", "revalueCollateral", "removeCollateral", "pik", "status", "restructure", "writeOff"]);
  });

  it("charges a fee and reports the balance the server returned", async () => {
    servicing.assessLoanFee.mockResolvedValue(state({ balances: { ...balances, feesAccruedUnpaid: 275 } }));
    const { user, form } = await choose("Charge a fee");
    await user.type(within(form).getByLabelText("Fee type"), "Late fee");
    await user.type(within(form).getByLabelText("Amount"), "25");
    await user.click(within(form).getByRole("button", { name: "Charge fee" }));
    await waitFor(() => expect(onRecorded).toHaveBeenCalledWith("Late fee of $25.00 charged. Unpaid fees are $275.00."));
    expect(servicing.assessLoanFee).toHaveBeenCalledWith(loanId, expect.objectContaining({ feeType: "Late fee", amount: 25, note: null }), expect.any(String));
  });

  it("changes only the chosen term in a restructure", async () => {
    const currentTerms = { originationDate: "2026-01-01", maturityDate: "2029-01-01", commitmentAmount: 1_000_000, baseCurrency: 0, fixedAnnualRate: 0.08, covenantsJson: "{\"leverage\":4}", prepaymentPenaltyRate: 0.02 };
    servicing.getLoan.mockResolvedValue({ loanId, currentTermsVersion: 3, currentTerms } as unknown as LoanContractDetail);
    servicing.restructureLoan.mockResolvedValue({} as LoanContractDetail);
    const { user, form } = await choose("Restructure the loan");
    fireEvent.change(within(form).getByLabelText("New maturity date"), { target: { value: "2031-01-01" } });
    await user.type(within(form).getByLabelText("Reason"), "Agreed extension");
    await user.click(within(form).getByRole("button", { name: "Restructure" }));
    await waitFor(() => expect(servicing.restructureLoan).toHaveBeenCalledOnce());
    // Terms this screen never shows must survive, or a restructure would silently drop a covenant.
    expect(servicing.restructureLoan.mock.calls[0]![1]).toMatchObject({ restructuringType: 0, haircutAmount: null, expectedTermsVersion: 3, newTerms: { ...currentTerms, maturityDate: "2031-01-01" } });
  });

  it("forgives principal without sending new terms", async () => {
    servicing.getLoan.mockResolvedValue({ loanId, currentTerms: { maturityDate: "2029-01-01", spreadBps: 300 } } as unknown as LoanContractDetail);
    servicing.restructureLoan.mockResolvedValue({} as LoanContractDetail);
    const { user, form } = await choose("Restructure the loan");
    // A floating loan accrues at its last reset, so a new spread would change nothing.
    expect(within(form).queryByRole("option", { name: "Reduce the interest rate" })).not.toBeInTheDocument();
    await user.selectOptions(within(form).getByLabelText("Change"), "Reduce principal");
    await user.type(within(form).getByLabelText(/Principal forgiven/), "5000");
    await user.type(within(form).getByLabelText("Reason"), "Settlement");
    await user.click(within(form).getByRole("button", { name: "Restructure" }));
    await waitFor(() => expect(servicing.restructureLoan.mock.calls[0]![1]).toMatchObject({ restructuringType: 2, newTerms: null, haircutAmount: 5_000 }));
  });

  it("shows the server's refusal to close a loan that still owes money", async () => {
    servicing.changeLoanStatus.mockRejectedValue(new ApiError({ path: "/api/loans", status: 409, detail: "The loan cannot be closed while any balance is outstanding or cash is held for the borrower." }));
    const { user, form } = await choose("Change loan status");
    expect(within(form).queryByRole("option", { name: "Active" })).not.toBeInTheDocument();
    expect(within(form).queryByRole("option", { name: "Draft" })).not.toBeInTheDocument();
    await user.selectOptions(within(form).getByLabelText("New status"), "Closed");
    await user.type(within(form).getByLabelText("Reason"), "Paid off");
    await user.click(within(form).getByRole("button", { name: "Change status" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("cannot be closed while any balance is outstanding or cash is held for the borrower. Nothing was recorded.");
    expect(within(form).getByLabelText("Reason")).toHaveValue("Paid off");
    expect(onRecorded).not.toHaveBeenCalled();
  });

  it("does not claim a value was recorded for collateral that is gone", async () => {
    servicing.revalueLoanCollateral.mockResolvedValue(state({ collateral: [] }));
    const { user, form } = await choose("Revalue collateral", state({ collateral: [press] }));
    await user.type(within(form).getByLabelText("New appraised value"), "400");
    await user.click(within(form).getByRole("button", { name: "Record value" }));
    await waitFor(() => expect(onRecorded).toHaveBeenCalledWith("That collateral is no longer on the loan, so no value was recorded."));
  });

  it("finishes a write-off whose response was lost with the same command id", async () => {
    servicing.writeOffLoan.mockRejectedValueOnce(new TypeError("Failed to fetch")).mockResolvedValueOnce(state({ balances: { ...balances, principalOutstanding: 190_000 } }));
    const { user, form } = await choose("Write off principal");
    await user.type(within(form).getByLabelText("Amount"), "10000");
    await user.type(within(form).getByLabelText("Reason"), "Insolvency");
    await user.click(within(form).getByRole("button", { name: "Write off" }));
    await screen.findByText(/The outcome is unknown/);
    await user.click(within(form).getByRole("button", { name: "Write off" }));
    await waitFor(() => expect(onRecorded).toHaveBeenCalledWith("Write-off recorded. Principal outstanding is $190,000.00."));
    expect(servicing.writeOffLoan.mock.calls[1]![2]).toBe(servicing.writeOffLoan.mock.calls[0]![2]);
  });
});
