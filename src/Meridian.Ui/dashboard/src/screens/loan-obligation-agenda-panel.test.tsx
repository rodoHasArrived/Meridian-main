import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";

import * as directLendingApi from "@/lib/api/direct-lending.api";
import { LoanObligationAgendaPanel } from "@/screens/loan-obligation-agenda-panel";
import { buildLoanObligationAgendaViewModel } from "@/screens/loan-obligation-agenda.view-model";
import { directLendingObligationAgendaEndpoint } from "@/lib/workstation-endpoints";
import type { LoanObligationAgenda, LoanObligationAgendaItem } from "@/types/direct-lending.types";

vi.mock("@/lib/api/direct-lending.api", () => ({
  getLoanPortfolioSummary: vi.fn(),
  getLoanObligations: vi.fn(),
  getLoanObligationAgenda: vi.fn()
}));

const api = vi.mocked(directLendingApi);
const ALPHA = "f3000000-0000-0000-0000-000000000001";
const BETA = "f3000000-0000-0000-0000-000000000002";
const DELTA = "f3000000-0000-0000-0000-000000000004";

afterEach(() => vi.resetAllMocks());

function item(overrides: Partial<LoanObligationAgendaItem> = {}): LoanObligationAgendaItem {
  return {
    loanId: ALPHA,
    facilityName: "Alpha facility",
    projectionRunId: "run-1",
    loanTermsVersion: 1,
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
    receiptCount: 1,
    attention: "PastDue",
    ...overrides
  };
}

function agenda(overrides: Partial<LoanObligationAgenda> = {}): LoanObligationAgenda {
  return {
    asOf: "2026-10-15",
    horizonDays: 90,
    dueSoonDays: 7,
    status: "Partial",
    statusDetail: "3 obligation(s) across 2 of 3 loan(s); 1 past due and 1 due within 7 day(s) with an amount outstanding.",
    attributionMethod: "oldest-due-first-by-component-and-currency/v1",
    items: [
      item(),
      item({ loanId: BETA, facilityName: "Beta facility", projectedCashFlowId: "flow-2", dueDate: "2026-10-20", currency: "EUR", expectedAmount: 60, attributedAmount: 0, outstandingAmount: 60, fulfillmentStatus: "Unfulfilled", timingStatus: "Upcoming", daysPastDue: 0, receiptCount: 0, attention: "DueSoon" }),
      item({ projectedCashFlowId: "flow-3", dueDate: "2026-12-31", attributedAmount: 100, outstandingAmount: 0, fulfillmentStatus: "Fulfilled", timingStatus: "Upcoming", daysPastDue: 0, attention: "Covered" })
    ],
    totals: [
      { component: "Interest", currency: "EUR", loanCount: 1, obligationCount: 1, expectedAmount: 60, attributedAmount: 0, outstandingAmount: 60, pastDueOutstandingAmount: 0, excessAmount: 0 },
      { component: "Interest", currency: "USD", loanCount: 1, obligationCount: 2, expectedAmount: 200, attributedAmount: 160, outstandingAmount: 40, pastDueOutstandingAmount: 40, excessAmount: 10 }
    ],
    loans: [
      { loanId: ALPHA, facilityName: "Alpha facility", loanStatus: "Active", viewStatus: "Current", statusDetail: "", obligationCount: 2, pastDueCount: 1, unattributedReceiptCount: 0, possibleDuplicateReceiptCount: 0, retiredObligationCount: 0, warnings: [] },
      { loanId: BETA, facilityName: "Beta facility", loanStatus: "Active", viewStatus: "Current", statusDetail: "", obligationCount: 1, pastDueCount: 0, unattributedReceiptCount: 0, possibleDuplicateReceiptCount: 0, retiredObligationCount: 0, warnings: [] },
      { loanId: DELTA, facilityName: "Delta facility", loanStatus: "Active", viewStatus: "Unavailable", statusDetail: "No projection run is retained for this loan.", obligationCount: 0, pastDueCount: 0, unattributedReceiptCount: 0, possibleDuplicateReceiptCount: 0, retiredObligationCount: 0, warnings: [] }
    ],
    warnings: ["1 loan(s) have no established obligations on this agenda: Delta facility. Their absence is not zero."],
    generatedAt: "2026-10-15T12:00:00Z",
    ...overrides
  };
}

describe("buildLoanObligationAgendaViewModel", () => {
  it("keeps each currency in its own total and never folds the excess into another obligation", () => {
    const view = buildLoanObligationAgendaViewModel(agenda());
    expect(view.totals.map((total) => total.label)).toEqual(["Interest (EUR)", "Interest (USD)"]);
    expect(view.totals[0].outstandingLabel).toBe("€60.00");
    expect(view.totals[1].outstandingLabel).toBe("$40.00");
    expect(view.totals[1].excessLabel).toBe("$10.00");
  });

  it("filters to what needs attention by default without treating a covered row as attention", () => {
    const attention = buildLoanObligationAgendaViewModel(agenda());
    expect(attention.counts).toEqual({ attention: 2, outstanding: 2, all: 3 });
    expect(attention.rows.map((row) => row.attentionLabel)).toEqual(["Past due", "Due soon"]);
    expect(buildLoanObligationAgendaViewModel(agenda(), "all").rows).toHaveLength(3);
  });

  it("reads an unavailable book as unavailable, not as nothing due", () => {
    const view = buildLoanObligationAgendaViewModel(agenda({ status: "Unavailable", items: [], totals: [] }));
    expect(view.statusTitle).toBe("Obligations unavailable");
    expect(view.emptyText).toBe("No facility's obligations could be established.");
  });

  it("builds the agenda route with only the supplied parameters", () => {
    expect(directLendingObligationAgendaEndpoint()).toBe("/api/loans/obligations/agenda");
    expect(directLendingObligationAgendaEndpoint({ asOf: "2026-10-15", horizonDays: 30 })).toBe("/api/loans/obligations/agenda?asOf=2026-10-15&horizonDays=30");
  });
});

describe("LoanObligationAgendaPanel", () => {
  it("limits an empty partial result to reviewed facilities", () => {
    const view = buildLoanObligationAgendaViewModel(agenda({ items: [], totals: [] }));
    expect(view.statusTone).toBe("warning");
    expect(view.statusTitle).toBe("No past-due amount outstanding in reviewed facilities");
    expect(view.emptyText).toContain("Coverage is incomplete");
    expect(view.announcement).toContain("Coverage is incomplete");
  });

  it("lists past-due and soon-due obligations across facilities and opens a facility from a row", async () => {
    api.getLoanObligationAgenda.mockImplementation(async (query) => agenda({ asOf: query!.asOf! }));
    const onSelectLoan = vi.fn();
    const user = userEvent.setup();

    render(<LoanObligationAgendaPanel onSelectLoan={onSelectLoan} />);

    const table = await screen.findByRole("table", { name: "Debt-service agenda" });
    const pastDue = within(table).getByRole("row", { name: /Alpha facility, Interest due 2026-09-30/ });
    expect(pastDue).toHaveTextContent("$100.00");
    expect(pastDue).toHaveTextContent("$60.00");
    expect(pastDue).toHaveTextContent("$40.00");
    expect(pastDue).toHaveTextContent("15 days past due");
    expect(within(table).getByRole("row", { name: /Beta facility, Interest due 2026-10-20/ })).toHaveTextContent("€60.00");
    expect(within(table).queryByRole("row", { name: /due 2026-12-31/ })).not.toBeInTheDocument();
    expect(screen.getByText("1 past-due obligation outstanding in reviewed facilities")).toBeInTheDocument();
    expect(screen.getByText(/not a posting or a reconciliation result/)).toBeInTheDocument();
    expect(api.getLoanObligationAgenda).toHaveBeenCalledWith({ asOf: expect.stringMatching(/^\d{4}-\d{2}-\d{2}$/), horizonDays: 90 }, expect.anything());

    await user.click(pastDue);
    expect(onSelectLoan).toHaveBeenCalledWith(ALPHA, api.getLoanObligationAgenda.mock.calls[0][0]);

    await user.click(screen.getByRole("button", { name: "All in window (3)" }));
    expect(within(table).getByRole("row", { name: /due 2026-12-31/ })).toHaveTextContent("Covered");

    const notices = screen.getByRole("list", { name: "Facilities whose obligations are incomplete on this agenda" });
    await user.click(within(notices).getByRole("button", { name: /Delta facility · no established obligations/ }));
    expect(onSelectLoan).toHaveBeenCalledWith(DELTA, api.getLoanObligationAgenda.mock.calls[0][0]);
  });

  it("shows a failed read as an error, not as an empty agenda", async () => {
    api.getLoanObligationAgenda.mockRejectedValue(new Error("Service unavailable"));

    render(<LoanObligationAgendaPanel onSelectLoan={vi.fn()} />);

    expect(await screen.findByRole("alert")).toHaveTextContent("Debt-service agenda could not be loaded");
    expect(screen.queryByRole("table", { name: "Debt-service agenda" })).not.toBeInTheDocument();
  });
});
