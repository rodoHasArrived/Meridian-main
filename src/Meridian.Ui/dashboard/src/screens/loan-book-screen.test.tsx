import { useState } from "react";
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import * as directLendingApi from "@/lib/api/direct-lending.api";
import { GlobalRefreshProvider } from "@/lib/global-refresh";
import { LoanBookScreen } from "@/screens/loan-book-screen";
import type { LoanPortfolioSummary } from "@/types/direct-lending.types";
import hostPortfolio from "@/test/fixtures/loan-portfolio.host.json";

vi.mock("@/lib/api/direct-lending.api", () => ({
  getLoanPortfolioSummary: vi.fn(),
  getLoanObligations: vi.fn(),
  getLoanObligationAgenda: vi.fn()
}));

const api = vi.mocked(directLendingApi);

beforeEach(() => {
  api.getLoanObligationAgenda.mockImplementation(async (query) => ({
    asOf: query!.asOf!, horizonDays: query!.horizonDays!, dueSoonDays: 7, status: "Current", statusDetail: "No loan is in the book.",
    attributionMethod: "oldest-due-first-by-component-and-currency/v1", items: [], totals: [], loans: [], warnings: [], generatedAt: "2026-10-15T12:00:00Z"
  }));
});

afterEach(() => {
  vi.resetAllMocks();
  window.history.replaceState(null, "", "/");
});

function HeaderRefreshHarness() {
  const [sequence, setSequence] = useState(0);
  return <GlobalRefreshProvider sequence={sequence}><button type="button" onClick={() => setSequence((value) => value + 1)}>Header refresh</button><LoanBookScreen /></GlobalRefreshProvider>;
}

// The scenario selector lists each facility by name as well, so table assertions exclude its
// <option> elements with `{ selector: ":not(option)" }`.
function summary(overrides: Partial<LoanPortfolioSummary> = {}): LoanPortfolioSummary {
  return {
    totalLoans: 2,
    activeLoans: 1,
    defaultedLoans: 1,
    nonPerformingLoans: 0,
    workoutLoans: 0,
    totalCommitment: 9_000_000,
    totalPrincipalOutstanding: 6_400_000,
    totalInterestAccruedUnpaid: 21_000,
    totalPenaltyAccruedUnpaid: 0,
    totalAvailableToDraw: 2_600_000,
    totalCollateralValue: 11_000_000,
    totalCurrency: "USD",
    loans: [
      {
        loanId: "11111111-1111-1111-1111-111111111111",
        facilityName: "Senior Term Facility A",
        borrowerId: "22222222-2222-2222-2222-222222222222",
        borrowerName: "Harbour Logistics",
        status: "Active",
        baseCurrency: "USD",
        commitmentAmount: 5_000_000,
        principalOutstanding: 3_250_000,
        interestAccruedUnpaid: 18_400,
        penaltyAccruedUnpaid: 0,
        availableToDraw: 1_750_000,
        originationDate: "2025-02-14",
        maturityDate: "2030-02-14",
        lastAccrualDate: "2026-08-25",
        lastPaymentDate: "2026-08-01"
      }
    ],
    ...overrides
  };
}

describe("LoanBookScreen", () => {
  it("opens a facility notice with the selected agenda date and horizon", async () => {
    const loan = summary().loans[0];
    api.getLoanPortfolioSummary.mockResolvedValue(summary());
    api.getLoanObligationAgenda.mockImplementation(async (query) => ({
      asOf: query!.asOf!, horizonDays: query!.horizonDays!, dueSoonDays: 7, status: "Unavailable", statusDetail: "Review facility",
      attributionMethod: "oldest-due-first-by-component-and-currency/v1", items: [], totals: [],
      loans: [{ loanId: loan.loanId, facilityName: loan.facilityName, loanStatus: "Active", viewStatus: "ReadFailed", statusDetail: "Retry",
        obligationCount: 0, pastDueCount: 0, unattributedReceiptCount: 0, possibleDuplicateReceiptCount: 0, retiredObligationCount: 0, warnings: [] }],
      warnings: [], generatedAt: "2026-10-15T12:00:00Z"
    }));
    render(<LoanBookScreen />);
    fireEvent.change(await screen.findByLabelText("Agenda as of"), { target: { value: "2025-01-03" } });
    fireEvent.change(screen.getByLabelText("Agenda look-ahead"), { target: { value: "30" } });
    await userEvent.click(await screen.findByRole("button", { name: /Senior Term Facility A .*could not be read/ }));
    await waitFor(() => expect(api.getLoanObligations).toHaveBeenCalledWith(
      loan.loanId, { asOf: "2025-01-03", horizonDays: 30 }, expect.anything()
    ));
  });

  it("filters the facility table by an exact server maturity bucket and preserves scope in the URL", async () => {
    const first = summary().loans[0];
    const second = { ...first, loanId: "33333333-3333-3333-3333-333333333333", facilityName: "Separate EUR facility", baseCurrency: "EUR" };
    window.history.replaceState(null, "", "/portfolio/loan-book?entity=retained-scope#facilities");
    render(<LoanBookScreen summary={summary({ loans: [first, second], maturityBuckets: [
      { currency: "USD", year: 2030, quarter: 1, principalOutstanding: "3250000", loanIds: [first.loanId] },
      { currency: "EUR", year: 2030, quarter: 2, principalOutstanding: "3250000", loanIds: [second.loanId] }
    ] })} />);
    await userEvent.click(screen.getByRole("button", { name: /2030 Q1 1 facility/ }));
    const table = screen.getByRole("table", { name: "Direct lending facilities" });
    expect(table).toHaveTextContent("Senior Term Facility A");
    expect(table).not.toHaveTextContent("Separate EUR facility");
    expect(new URLSearchParams(window.location.search).get("entity")).toBe("retained-scope");
    expect(new URLSearchParams(window.location.search).get("loanMaturity")).toBe("USD:2030:1");
    expect(window.location.hash).toBe("#facilities");
    await userEvent.click(screen.getByRole("button", { name: "Clear maturity filter" }));
    expect(table).toHaveTextContent("Separate EUR facility");
  });
  it("renders and refreshes the host-serialized numeric enums and currency buckets", async () => {
    api.getLoanPortfolioSummary.mockResolvedValue(hostPortfolio);
    render(<HeaderRefreshHarness />);
    expect(await screen.findByText("Harbour USD", { selector: ":not(option)" })).toBeInTheDocument();
    expect(screen.getByText("Harbour EUR", { selector: ":not(option)" })).toBeInTheDocument();
    expect(screen.getByText("Defaulted", { selector: "span.mds-badge" })).toHaveClass("mds-badge--danger");
    expect(screen.getByRole("group", { name: "Principal outstanding (USD): $100,000.00" })).toBeInTheDocument();
    expect(screen.getByRole("group", { name: "Principal outstanding (EUR): €200,000.00" })).toBeInTheDocument();
    expect(screen.getByText(/No FX conversion/)).toBeInTheDocument();
    const refreshed = structuredClone(hostPortfolio);
    refreshed.currencyTotals[1].totalCollateralValue = 600_000;
    api.getLoanPortfolioSummary.mockResolvedValue(refreshed);
    await userEvent.click(screen.getByRole("button", { name: "Header refresh" }));
    expect(await screen.findByRole("group", { name: "Collateral value (EUR): €600,000.00" })).toBeInTheDocument();
  });

  it("shows prepaid interest and unapplied cash columns with the host's values (PRD-115)", async () => {
    const base = summary();
    api.getLoanPortfolioSummary.mockResolvedValue({
      ...base,
      loans: [{ ...base.loans[0], prepaidInterest: 600, unappliedCash: 99_000 }]
    });

    render(<LoanBookScreen />);

    expect(await screen.findByRole("columnheader", { name: "Prepaid interest" })).toBeInTheDocument();
    expect(screen.getByRole("columnheader", { name: "Unapplied cash" })).toBeInTheDocument();
    expect(screen.getByText("$600.00")).toBeInTheDocument();
    expect(screen.getByText("$99,000.00")).toBeInTheDocument();
  });

  it("renders the loan book from the portfolio read", async () => {
    api.getLoanPortfolioSummary.mockResolvedValue(summary());

    render(<LoanBookScreen />);

    expect(await screen.findByText("Senior Term Facility A", { selector: ":not(option)" })).toBeInTheDocument();
    expect(screen.getByText("Harbour Logistics")).toBeInTheDocument();
    expect(screen.getByRole("group", { name: "Principal outstanding (USD): $6,400,000.00" })).toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Direct lending facilities" })).toBeInTheDocument();
  });

  it("separates a failed read from an empty loan book", async () => {
    api.getLoanPortfolioSummary.mockRejectedValue(new Error("Direct lending service is unavailable."));

    render(<LoanBookScreen />);

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Loan book could not be loaded");
    expect(alert).toHaveTextContent("Direct lending service is unavailable.");
    expect(screen.getByRole("button", { name: "Retry loading the loan book" })).toBeEnabled();
    // An outage must not render as a portfolio with zero facilities.
    expect(screen.queryByRole("table", { name: "Direct lending facilities" })).not.toBeInTheDocument();
  });

  it("renders an empty loan book as empty rather than as a failure", () => {
    render(<LoanBookScreen summary={summary({ loans: [], totalLoans: 0, activeLoans: 0, defaultedLoans: 0 })} />);

    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(screen.getByText(/No direct-lending facilities are recorded/)).toBeInTheDocument();
    expect(api.getLoanPortfolioSummary).not.toHaveBeenCalled();
  });

  it("re-reads the portfolio when refreshed", async () => {
    api.getLoanPortfolioSummary.mockResolvedValue(summary());

    render(<HeaderRefreshHarness />);
    await screen.findByText("Senior Term Facility A", { selector: ":not(option)" });
    expect(screen.queryByRole("button", { name: /Refresh the loan book|Retry/ })).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "Header refresh" }));

    await waitFor(() => expect(api.getLoanPortfolioSummary).toHaveBeenCalledTimes(2));
  });

  it("names scenario facilities without their identifiers unless two share a name", () => {
    const [loan] = summary().loans;
    const { unmount } = render(<LoanBookScreen summary={summary()} />);
    const options = () => within(screen.getByRole("combobox", { name: "Scenario facility" }))
      .getAllByRole("option").map((option) => option.textContent);

    expect(options()).toEqual(["Select a facility", "Senior Term Facility A"]);
    unmount();

    const twinId = "33333333-3333-3333-3333-333333333333";
    render(<LoanBookScreen summary={summary({ loans: [loan, { ...loan, loanId: twinId }] })} />);
    expect(options()).toEqual([
      "Select a facility",
      `Senior Term Facility A · ${loan.loanId}`,
      `Senior Term Facility A · ${twinId}`
    ]);
  });

  it("announces the loan book state to assistive technology", async () => {
    api.getLoanPortfolioSummary.mockResolvedValue(summary());

    render(<LoanBookScreen />);

    await waitFor(() =>
      expect(screen.getByText("Loan book loaded with 1 facility, 1 needing attention.")).toBeInTheDocument()
    );
  });
});
