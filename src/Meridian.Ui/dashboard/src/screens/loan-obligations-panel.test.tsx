import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";

import * as directLendingApi from "@/lib/api/direct-lending.api";
import { LoanObligationsPanel } from "@/screens/loan-obligations-panel";
import { buildLoanObligationsViewModel } from "@/screens/loan-obligations.view-model";
import type { LoanObligation, LoanObligationFulfillment } from "@/types/direct-lending.types";

vi.mock("@/lib/api/direct-lending.api", () => ({
  getLoanPortfolioSummary: vi.fn(),
  getLoanObligations: vi.fn()
}));

const api = vi.mocked(directLendingApi);
const LOAN = "f2000000-0000-0000-0000-000000000001";

afterEach(() => vi.resetAllMocks());

function obligation(overrides: Partial<LoanObligation> = {}): LoanObligation {
  return {
    projectedCashFlowId: "flow-1",
    flowSequenceNumber: 1,
    flowType: "Interest",
    component: "Interest",
    dueDate: "2026-09-30",
    currency: "USD",
    expectedAmount: 100,
    attributedAmount: 60,
    outstandingAmount: 40,
    fulfillmentStatus: "Partial",
    timingStatus: "PastDue",
    daysPastDue: 15,
    daysLate: null,
    priorExpectedAmount: null,
    receipts: [{ cashTransactionId: "cash-60", settlementDate: "2026-09-30", amount: 60, source: "Receipt", externalRef: "wire-60" }],
    ...overrides
  };
}

function fulfillment(overrides: Partial<LoanObligationFulfillment> = {}): LoanObligationFulfillment {
  return {
    loanId: LOAN,
    facilityName: "Synthetic facility",
    asOf: "2026-10-15",
    horizonDays: 90,
    status: "Current",
    statusDetail: "1 obligation(s) in the window; 1 past due with an amount outstanding.",
    attributionMethod: "oldest-due-first-by-component-and-currency/v1",
    basis: { projectionRunId: "run-2", loanTermsVersion: 2, termsHash: "h2", engineVersion: "engine", projectionAsOf: "2029-03-22", generatedAt: "2026-10-10T00:00:00Z" },
    priorBasis: null,
    obligations: [obligation()],
    retiredObligations: [],
    unattributedReceipts: [],
    totals: [{ component: "Interest", currency: "USD", obligationCount: 1, expectedAmount: 100, attributedAmount: 60, outstandingAmount: 40, pastDueOutstandingAmount: 40, excessAmount: 0 }],
    reconciliation: null,
    warnings: [],
    generatedAt: "2026-10-15T12:00:00Z",
    ...overrides
  };
}

describe("LoanObligationsPanel", () => {
  it("shows the expected, covered and outstanding amounts of a partly paid obligation", async () => {
    api.getLoanObligations.mockResolvedValue(fulfillment());

    render(<LoanObligationsPanel loanId={LOAN} facilityName="Synthetic facility" />);

    const table = await screen.findByRole("table", { name: "Due obligations for Synthetic facility" });
    const row = within(table).getByRole("row", { name: /Interest due 2026-09-30/ });
    expect(row).toHaveTextContent("$100.00");
    expect(row).toHaveTextContent("$60.00");
    expect(row).toHaveTextContent("$40.00");
    expect(row).toHaveTextContent("Partly covered, past due");
    expect(row).toHaveTextContent("15 days past due");
    expect(screen.getByText("1 past-due obligation outstanding")).toBeInTheDocument();
    expect(screen.getByText(/not a posting or a reconciliation result/)).toBeInTheDocument();
    expect(api.getLoanObligations).toHaveBeenCalledWith(LOAN, { asOf: expect.stringMatching(/^\d{4}-\d{2}-\d{2}$/), horizonDays: 90 }, expect.anything());
  });

  it("re-reads with the chosen look-ahead", async () => {
    api.getLoanObligations.mockResolvedValue(fulfillment());
    render(<LoanObligationsPanel loanId={LOAN} facilityName="Synthetic facility" />);
    await screen.findByRole("table", { name: "Due obligations for Synthetic facility" });

    await userEvent.selectOptions(screen.getByRole("combobox", { name: "Obligation look-ahead" }), "365");

    await waitFor(() => expect(api.getLoanObligations).toHaveBeenLastCalledWith(LOAN, expect.objectContaining({ horizonDays: 365 }), expect.anything()));
  });

  it("keeps a failed read distinct from an empty window", async () => {
    api.getLoanObligations.mockRejectedValue(new Error("Direct lending service is not registered."));

    render(<LoanObligationsPanel loanId={LOAN} facilityName="Synthetic facility" />);

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Due obligations could not be loaded");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("says obligations are unavailable when no projection completed, without showing zero", () => {
    render(<LoanObligationsPanel loanId={LOAN} facilityName="Synthetic facility" initial={fulfillment({
      status: "Unavailable",
      statusDetail: "No projection run is retained for this loan. Request a projection before obligations can be shown.",
      basis: null,
      obligations: [],
      totals: []
    })} />);

    expect(screen.getByText("Obligations unavailable")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    expect(screen.queryByText(/\$0\.00/)).not.toBeInTheDocument();
    expect(api.getLoanObligations).not.toHaveBeenCalled();
  });

  it("lists excess, duplicate and amended items explicitly", () => {
    render(<LoanObligationsPanel loanId={LOAN} facilityName="Synthetic facility" initial={fulfillment({
      priorBasis: { projectionRunId: "run-1", loanTermsVersion: 1, termsHash: "h1", engineVersion: "engine", projectionAsOf: "2029-03-22", generatedAt: "2026-06-01T00:00:00Z" },
      obligations: [obligation({ expectedAmount: 120, attributedAmount: 120, outstandingAmount: 0, fulfillmentStatus: "Fulfilled", daysLate: 0, priorExpectedAmount: 100 })],
      unattributedReceipts: [
        { cashTransactionId: "cash-x", settlementDate: "2026-09-30", currency: "USD", amount: 10, reason: "ExceedsExpected", detail: "Received beyond every obligation.", externalRef: "wire-110" },
        { cashTransactionId: "cash-d", settlementDate: "2026-09-30", currency: "USD", amount: 60, reason: "PossibleDuplicate", detail: "Same external reference.", externalRef: "wire-60" }
      ],
      retiredObligations: [{ projectedCashFlowId: "old", projectionRunId: "run-1", flowType: "Principal", dueDate: "2029-03-22", currency: "USD", expectedAmount: 1000 }]
    })} />);

    expect(screen.getByText(/Was \$100\.00 under the prior terms/)).toBeInTheDocument();
    const unattributed = screen.getByRole("list", { name: "Receipts not counted toward an obligation" });
    expect(unattributed).toHaveTextContent("Exceeds expected");
    expect(unattributed).toHaveTextContent("Possible duplicate");
    expect(screen.getByText(/Principal due 2029-03-22: \$1,000\.00 \(prior run run-1\)/)).toBeInTheDocument();
    expect(screen.getByText(/compared with Prior terms v1/)).toBeInTheDocument();
  });
});

describe("buildLoanObligationsViewModel", () => {
  it("never combines totals across currencies", () => {
    const view = buildLoanObligationsViewModel(fulfillment({
      totals: [
        { component: "Interest", currency: "USD", obligationCount: 1, expectedAmount: 100, attributedAmount: 0, outstandingAmount: 100, pastDueOutstandingAmount: 100, excessAmount: 0 },
        { component: "Interest", currency: "EUR", obligationCount: 1, expectedAmount: 60, attributedAmount: 0, outstandingAmount: 60, pastDueOutstandingAmount: 60, excessAmount: 0 }
      ]
    }));

    expect(view.totals.map((total) => total.label)).toEqual(["Interest (USD)", "Interest (EUR)"]);
    expect(view.totals[1].outstandingLabel).toContain("€60.00");
    expect(view.totals[0].outstandingLabel).toContain("$100.00");
  });

  it("marks a fulfilled but late obligation as a warning, not as on time", () => {
    const view = buildLoanObligationsViewModel(fulfillment({ obligations: [obligation({ attributedAmount: 100, outstandingAmount: 0, fulfillmentStatus: "Fulfilled", daysLate: 3, daysPastDue: 0 })] }));

    expect(view.rows[0].statusLabel).toBe("Covered, 3 days late");
    expect(view.rows[0].statusTone).toBe("warning");
    expect(view.pastDueCount).toBe(0);
  });
});
