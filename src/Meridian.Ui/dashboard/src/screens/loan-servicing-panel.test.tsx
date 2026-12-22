import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

import * as authApi from "@/lib/api/auth.api";
import * as api from "@/lib/api/loan-servicing.api";
import { ApiError } from "@/lib/api-errors";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import { LoanServicingPanel } from "@/screens/loan-servicing-panel";
import type { LoanPaymentPreview, LoanServicingState } from "@/types/loan-servicing.types";

vi.mock("@/lib/api/loan-servicing.api");
vi.mock("@/lib/api/auth.api");

const servicing = vi.mocked(api);
const loanId = "11111111-1111-1111-1111-111111111111";
const balances = { principalOutstanding: 200_000, interestAccruedUnpaid: 44.44, commitmentFeeAccruedUnpaid: 0, feesAccruedUnpaid: 0, penaltyAccruedUnpaid: 0, prepaidInterest: 0, unappliedCash: 0 };

// Enums are numbers on the wire: 2 is Active, 0 is Draft.
function state(overrides: Partial<LoanServicingState> = {}): LoanServicingState {
  return { loanId, status: 2, currentCommitment: 1_000_000, totalDrawn: 200_000, availableToDraw: 800_000, balances, lastAccrualDate: "2026-03-24", lastPaymentDate: null, servicingRevision: 2, ...overrides };
}

function preview(overrides: Partial<LoanPaymentPreview> = {}): LoanPaymentPreview {
  return {
    loanId, currency: 0, servicingRevision: 2, amount: 1_044.44, effectiveDate: "2026-03-25", externalRef: "wire-1",
    resolution: { breakdown: { toInterest: 44.44, toCommitmentFee: 0, toFees: 0, toPenalty: 0, toPrincipal: 1_000 }, resolutionBasis: "WaterfallAuto", ruleVersion: "waterfall-v1", unappliedAmount: 0, excessToPrincipal: 0, excessToPrepaidInterest: 0, excessRuleNote: null, prepaymentPenaltyCharged: 0 },
    balancesBefore: balances,
    balancesAfter: { ...balances, principalOutstanding: 199_000, interestAccruedUnpaid: 0 },
    availableToDrawAfter: 801_000, warnings: [], ...overrides
  };
}

const onChanged = vi.fn();
const open = async () => {
  render(<LoanServicingPanel loanId={loanId} facilityName="Senior Facility" currency="USD" onChanged={onChanged} />);
  await screen.findByLabelText("Current balances");
};

async function reviewPayment(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole("button", { name: "Record payment" }));
  const form = screen.getByRole("form", { name: "Record payment" });
  await user.type(within(form).getByLabelText("Amount received"), "1044.44");
  await user.type(within(form).getByLabelText("Bank reference"), "wire-1");
  await user.click(within(form).getByRole("button", { name: "Review allocation" }));
  return screen.findByRole("region", { name: "Payment allocation" });
}

beforeEach(() => {
  vi.resetAllMocks();
  servicing.getLoanServicingState.mockResolvedValue(state());
  servicing.getLoanCashTransactions.mockResolvedValue([]);
  servicing.getLoanPaymentAllocations.mockResolvedValue([]);
  servicing.getLoanJournals.mockResolvedValue([]);
  servicing.getLoanReconciliationRuns.mockResolvedValue([]);
  servicing.getLoanProjections.mockResolvedValue([]);
  servicing.getLoanReconciliationExceptions.mockResolvedValue([]);
  vi.mocked(authApi.getSignedInOperator).mockResolvedValue({ username: "ops", identity: "ops", canManageDirectLending: true });
});

describe("LoanServicingPanel", () => {
  it("shows the server's allocation before recording a payment, then the retained receipt", async () => {
    const user = userEvent.setup();
    servicing.previewLoanPayment.mockResolvedValue(preview());
    servicing.recordLoanPayment.mockResolvedValue(state({ balances: preview().balancesAfter }));
    await open();
    const allocation = await reviewPayment(user);
    expect(allocation).toHaveTextContent("Interest");
    expect(allocation).toHaveTextContent("$44.44");
    expect(allocation).toHaveTextContent("$200,000.00 → $199,000.00");
    expect(servicing.recordLoanPayment).not.toHaveBeenCalled();

    servicing.getLoanCashTransactions.mockResolvedValue([{ cashTransactionId: "c1", transactionType: "MixedPayment", effectiveDate: "2026-03-25", settlementDate: "2026-03-25", amount: 1_044.44, currency: 0, externalRef: "wire-1", recordedAt: "2026-03-25T10:00:00Z", isVoided: false }]);
    servicing.getLoanPaymentAllocations.mockResolvedValue([
      { allocationId: "a2", cashTransactionId: "c1", allocationSequenceNumber: 2, targetType: "PrincipalOutstanding", allocatedAmount: 1_000 },
      { allocationId: "a1", cashTransactionId: "c1", allocationSequenceNumber: 1, targetType: "InterestAccrued", allocatedAmount: 44.44 }
    ]);
    await user.click(within(allocation).getByRole("button", { name: "Record payment" }));

    expect(await screen.findByText("Interest $44.44 · Principal $1,000.00")).toBeInTheDocument();
    expect(screen.getByText(/Payment of \$1,044\.44 recorded\. Principal outstanding is \$199,000\.00/)).toBeInTheDocument();
    expect(servicing.recordLoanPayment).toHaveBeenCalledWith(loanId, expect.objectContaining({ amount: 1_044.44, externalRef: "wire-1", breakdown: null }), expect.any(String));
    expect(onChanged).toHaveBeenCalledOnce();
  });

  it("withdraws a reviewed allocation when an input changes", async () => {
    const user = userEvent.setup();
    servicing.previewLoanPayment.mockResolvedValue(preview());
    await open();
    await reviewPayment(user);
    await user.type(screen.getByLabelText("Amount received"), "0");
    expect(screen.queryByRole("region", { name: "Payment allocation" })).not.toBeInTheDocument();
  });

  it("asks for another review when the loan changed after the first one", async () => {
    const user = userEvent.setup();
    const changed = preview({ servicingRevision: 3, resolution: { ...preview().resolution, breakdown: { ...preview().resolution.breakdown, toInterest: 88.88, toPrincipal: 955.56 } } });
    servicing.previewLoanPayment.mockResolvedValueOnce(preview()).mockResolvedValue(changed);
    servicing.recordLoanPayment.mockResolvedValue(state());
    await open();
    const allocation = await reviewPayment(user);
    await user.click(within(allocation).getByRole("button", { name: "Record payment" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Nothing was recorded. Review the updated allocation");
    expect(servicing.recordLoanPayment).not.toHaveBeenCalled();
    expect(allocation).toHaveTextContent("$88.88");
    await user.click(within(allocation).getByRole("button", { name: "Record payment" }));
    await waitFor(() => expect(servicing.recordLoanPayment).toHaveBeenCalledOnce());
  });

  it("finishes a payment whose response was lost with the same command id", async () => {
    const user = userEvent.setup();
    servicing.previewLoanPayment.mockResolvedValue(preview());
    servicing.recordLoanPayment.mockRejectedValueOnce(new TypeError("Failed to fetch")).mockResolvedValueOnce(state());
    await open();
    const allocation = await reviewPayment(user);
    await user.click(within(allocation).getByRole("button", { name: "Record payment" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The outcome is unknown");
    expect(screen.getByLabelText("Bank reference")).toHaveValue("wire-1");
    await user.click(within(allocation).getByRole("button", { name: "Record payment" }));
    await waitFor(() => expect(servicing.recordLoanPayment).toHaveBeenCalledTimes(2));
    expect(servicing.recordLoanPayment.mock.calls[1]![2]).toBe(servicing.recordLoanPayment.mock.calls[0]![2]);
    expect(servicing.previewLoanPayment).toHaveBeenCalledTimes(2);
  });

  it("keeps the retry identity when a later attempt is refused, and through a failed refresh", async () => {
    const user = userEvent.setup();
    servicing.bookLoanDrawdown
      .mockRejectedValueOnce(new TypeError("Failed to fetch"))
      .mockRejectedValueOnce(new ApiError({ path: "/api/loans", status: 429, detail: "Too many requests." }))
      .mockResolvedValueOnce(state());
    const view = render(<GlobalRefreshProvider sequence={0}><LoanServicingPanel loanId={loanId} facilityName="Senior Facility" currency="USD" onChanged={onChanged} /></GlobalRefreshProvider>);
    await screen.findByLabelText("Current balances");
    await user.click(screen.getByRole("button", { name: "Book drawdown" }));
    const form = screen.getByRole("form", { name: "Book drawdown" });
    const submit = within(form).getByRole("button", { name: "Book drawdown" });
    await user.type(within(form).getByLabelText("Amount"), "500");
    await user.click(submit);
    await screen.findByText(/Failed to fetch The outcome is unknown/);
    await user.click(submit);
    expect(await screen.findByText(/Too many requests\. The outcome is unknown/)).toBeInTheDocument();

    servicing.getLoanServicingState.mockRejectedValueOnce(new Error("offline"));
    view.rerender(<GlobalRefreshProvider sequence={1}><LoanServicingPanel loanId={loanId} facilityName="Senior Facility" currency="USD" onChanged={onChanged} /></GlobalRefreshProvider>);
    expect(await screen.findByText(/offline The figures below were loaded earlier/)).toBeInTheDocument();
    await user.click(submit);
    await waitFor(() => expect(servicing.bookLoanDrawdown).toHaveBeenCalledTimes(3));
    expect(new Set(servicing.bookLoanDrawdown.mock.calls.map((call) => call[2])).size).toBe(1);
  });

  it("does not call a payment uncertain when only its final check failed", async () => {
    const user = userEvent.setup();
    servicing.previewLoanPayment.mockResolvedValueOnce(preview()).mockRejectedValueOnce(new TypeError("Failed to fetch"));
    await open();
    const allocation = await reviewPayment(user);
    await user.click(within(allocation).getByRole("button", { name: "Record payment" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The allocation could not be confirmed, so nothing was recorded.");
    expect(servicing.recordLoanPayment).not.toHaveBeenCalled();
  });

  it("says when projected cash predates later servicing and updates it on request", async () => {
    const user = userEvent.setup();
    const projection = { projectionRunId: "p1", servicingRevision: 0, projectionAsOf: "2026-03-22", generatedAt: "2026-03-22T10:00:00Z" };
    servicing.getLoanProjections.mockResolvedValueOnce([projection]).mockResolvedValue([{ ...projection, projectionRunId: "p2", servicingRevision: 2, generatedAt: "2026-03-26T10:00:00Z" }, projection]);
    servicing.updateLoanProjection.mockResolvedValue(projection);
    await open();
    await user.click(await screen.findByRole("button", { name: "Update projected cash" }));
    await waitFor(() => expect(screen.queryByText("Projected cash is out of date")).not.toBeInTheDocument());
    expect(servicing.updateLoanProjection).toHaveBeenCalledOnce();
  });

  it("keeps the entered drawdown and shows the server's refusal", async () => {
    const user = userEvent.setup();
    servicing.bookLoanDrawdown.mockRejectedValue(new ApiError({ path: "/api/loans", status: 400, detail: "Drawdown exceeds available commitment." }));
    await open();
    await user.click(screen.getByRole("button", { name: "Book drawdown" }));
    const form = screen.getByRole("form", { name: "Book drawdown" });
    await user.type(within(form).getByLabelText("Amount"), "900000");
    await user.click(within(form).getByRole("button", { name: "Book drawdown" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Drawdown exceeds available commitment. Nothing was recorded.");
    expect(within(form).getByLabelText("Amount")).toHaveValue(900_000);
    expect(onChanged).not.toHaveBeenCalled();
  });

  it("offers only activation on a draft, and no commands without the manage permission", async () => {
    servicing.getLoanServicingState.mockResolvedValue(state({ status: 0 }));
    await open();
    expect(within(screen.getByRole("group", { name: "Servicing actions" })).getAllByRole("button").map((button) => button.textContent)).toEqual(["Activate facility"]);
  });

  it("explains a missing permission instead of offering commands", async () => {
    vi.mocked(authApi.getSignedInOperator).mockResolvedValue({ username: "viewer", identity: "viewer", canManageDirectLending: false });
    await open();
    expect(await screen.findByText(/needs the Manage direct lending permission/)).toBeInTheDocument();
    expect(screen.queryByRole("group", { name: "Servicing actions" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Run reconciliation" })).not.toBeInTheDocument();
  });

  it("does not present unreadable cash or journals as empty", async () => {
    servicing.getLoanPaymentAllocations.mockRejectedValue(new Error("offline"));
    servicing.getLoanJournals.mockRejectedValue(new Error("offline"));
    await open();
    expect(screen.getByText(/Cash and allocations could not be read/)).toBeInTheDocument();
    expect(screen.getByText(/Servicing journals could not be read/)).toBeInTheDocument();
    expect(screen.queryByText("No cash has been recorded on this facility.")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Retry loading the servicing record" })).toBeInTheDocument();
  });

  it("marks a draft journal posted and offers nothing on a posted one", async () => {
    const user = userEvent.setup();
    const journal = { journalEntryId: "j1", accountingDate: "2026-03-25", entryType: "loan.mixed-payment-applied", ledgerBasis: "Primary", description: "Mixed payment", recordedAt: "2026-03-25T10:00:00Z", postedAt: null, status: 0,
      lines: [{ journalLineId: "l1", lineNumber: 1, accountCode: "Cash", debitAmount: 100, creditAmount: 0, currency: 0 }, { journalLineId: "l2", lineNumber: 2, accountCode: "Loan principal", debitAmount: 0, creditAmount: 100, currency: 0 }] };
    servicing.getLoanJournals.mockResolvedValueOnce([journal]).mockResolvedValue([{ ...journal, status: 1, postedAt: "2026-03-25T11:00:00Z" }]);
    servicing.postLoanJournal.mockResolvedValue({ ...journal, status: 1 });
    await open();
    await user.click(screen.getByRole("button", { name: /Mark Mixed payment journal/ }));
    expect(servicing.postLoanJournal).toHaveBeenCalledWith("j1");
    await waitFor(() => expect(screen.queryByRole("button", { name: /Mark Mixed payment journal/ })).not.toBeInTheDocument());
  });

  it("runs a reconciliation and records why a difference is accepted", async () => {
    const user = userEvent.setup();
    const run = { reconciliationRunId: "r1", requestedAt: "2026-03-26T10:00:00Z", completedAt: null, status: "Completed", asOfDate: "2026-03-26" };
    const exception = { exceptionId: "e1", reconciliationResultId: "x1", exceptionType: "MissingCash", severity: "High", status: "Open", assignedTo: null, resolutionNote: null, createdAt: "2026-03-26T10:00:00Z", resolvedAt: null };
    const otherLoan = { ...exception, exceptionId: "e2", reconciliationResultId: "another-loan" };
    await open();
    expect(await screen.findByText("This facility has not been reconciled.")).toBeInTheDocument();
    servicing.reconcileLoan.mockResolvedValue(run);
    servicing.getLoanReconciliationRuns.mockResolvedValue([run]);
    servicing.getLoanReconciliationResults.mockResolvedValue([{ reconciliationResultId: "x1", matchStatus: "MissingCash", expectedAmount: 500, actualAmount: null, varianceAmount: 500, expectedDate: "2026-03-20", actualDate: null, notes: ["Due projected flow did not match eligible cash."], currency: "USD" }]);
    servicing.getLoanReconciliationExceptions.mockResolvedValue([exception, otherLoan]);
    await user.click(screen.getByRole("button", { name: "Run reconciliation" }));
    expect(await screen.findByText(/0 matched, 1 different, 1 awaiting an explanation/)).toBeInTheDocument();

    servicing.resolveLoanReconciliationException.mockResolvedValue(exception);
    servicing.getLoanReconciliationExceptions.mockResolvedValue([{ ...exception, status: "Resolved", assignedTo: "ops", resolutionNote: "Paid next day", resolvedAt: "2026-03-26T11:00:00Z" }]);
    await user.type(screen.getByLabelText("Why this difference is accepted"), "Paid next day");
    await user.click(screen.getByRole("button", { name: "Record explanation" }));
    expect(await screen.findByText("Explained by ops: Paid next day")).toBeInTheDocument();
    expect(servicing.resolveLoanReconciliationException).toHaveBeenCalledWith("e1", "Paid next day");
  });
});
