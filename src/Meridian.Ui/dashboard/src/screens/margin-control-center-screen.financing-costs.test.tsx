import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api";
import { FinancingCostPanel } from "@/screens/margin-control-center-screen.financing-costs";
import { renderWithRouter } from "@/test/render";
import type { FinancingCostCenter } from "@/types";

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api")>("@/lib/api");
  return { ...actual, getFinancingCosts: vi.fn() };
});

const center: FinancingCostCenter = {
  generatedAtUtc: "2026-08-01T09:00:00Z",
  fromDate: null,
  toDate: null,
  accountCount: 3,
  evidenceFileCount: 3,
  duplicateEventsSuppressed: 2,
  unattributedEventCount: 1,
  authorityNote: "Amounts are provider-reported financing events.",
  nextAction: "Compare charged financing by account.",
  currencyTotals: [
    { currency: "EUR", accountCount: 1, marginInterest: -300, borrowFees: null, creditInterest: null, borrowRebates: null, chargedNet: -300 },
    { currency: "USD", accountCount: 2, marginInterest: -1790.25, borrowFees: -84, creditInterest: 15, borrowRebates: 4.5, chargedNet: -1854.75 }
  ],
  accounts: [
    {
      providerId: "alpaca",
      accountId: "A1",
      fundAccountId: null,
      principalAsOf: "2026-07-31T21:00:00Z",
      principalCurrency: "USD",
      reportedMarginLoan: 100000,
      activityComplete: false,
      currencies: [
        { currency: "USD", marginInterest: -610, borrowFees: null, creditInterest: null, borrowRebates: 4.5, chargedNet: -605.5, chargedEventCount: 2, accruedNotCharged: null, accruedEventCount: 0, unclassifiedBasis: null, unclassifiedEventCount: 0, firstEventDate: "2026-07-31", lastEventDate: "2026-07-31" }
      ],
      borrowPositions: [],
      evidencePaths: ["reconciliation/statement-connector-imports/alpaca/canonical-evidence.json"],
      notes: ["Provider activity paging did not complete for at least one contributing statement; charges may be missing."]
    },
    {
      providerId: "ib-flex",
      accountId: "U1",
      fundAccountId: null,
      principalAsOf: "2026-07-31T21:00:00Z",
      principalCurrency: "USD",
      reportedMarginLoan: 250000,
      activityComplete: true,
      currencies: [
        { currency: "EUR", marginInterest: -300, borrowFees: null, creditInterest: null, borrowRebates: null, chargedNet: -300, chargedEventCount: 1, accruedNotCharged: null, accruedEventCount: 0, unclassifiedBasis: null, unclassifiedEventCount: 0, firstEventDate: "2026-07-03", lastEventDate: "2026-07-03" },
        { currency: "USD", marginInterest: -1180.25, borrowFees: -84, creditInterest: 15, borrowRebates: null, chargedNet: -1249.25, chargedEventCount: 4, accruedNotCharged: -76.5, accruedEventCount: 2, unclassifiedBasis: null, unclassifiedEventCount: 0, firstEventDate: "2026-07-03", lastEventDate: "2026-07-31" }
      ],
      borrowPositions: [
        { symbol: "GME", quantity: -500, status: "HardToBorrow", currency: "USD", borrowRate: 18.5, dailyCost: 4.21, collateral: 12500, recallDate: "2026-08-14" },
        { symbol: "AMC", quantity: -100, status: "Unknown", currency: "USD", borrowRate: null, dailyCost: null, collateral: null, recallDate: null }
      ],
      evidencePaths: ["reconciliation/statement-connector-imports/ib/canonical-evidence.json"],
      notes: ["Accrued interest is shown separately and is not part of the charged totals."]
    },
    {
      providerId: "ib-flex",
      accountId: "U2",
      fundAccountId: null,
      principalAsOf: "2026-07-31T21:00:00Z",
      principalCurrency: "USD",
      reportedMarginLoan: null,
      activityComplete: null,
      currencies: [],
      borrowPositions: [],
      evidencePaths: ["reconciliation/statement-connector-imports/ib/canonical-evidence.json"],
      notes: ["The provider did not report a margin loan balance in the latest statement."]
    }
  ]
};

describe("FinancingCostPanel", () => {
  beforeEach(() => {
    vi.mocked(api.getFinancingCosts).mockReset();
    vi.mocked(api.getFinancingCosts).mockResolvedValue(center);
  });

  it("shows each account's charged financing per currency without adding currencies together", async () => {
    const { container } = renderWithRouter(<FinancingCostPanel />);

    const accounts = await screen.findByRole("table", { name: "Financing costs by account and currency" });
    const ibUsd = within(accounts).getAllByRole("row").find((row) => row.textContent?.includes("U1") && row.textContent.includes("-$1,249.25"));
    expect(ibUsd).toBeDefined();
    expect(ibUsd).toHaveTextContent("-$1,180.25");
    expect(ibUsd).toHaveTextContent("-$1,249.25");
    expect(ibUsd).toHaveTextContent("-$76.50");
    expect(ibUsd).toHaveTextContent("$250,000.00");

    // The loan is in the account currency, which can differ from the event currency on the row,
    // so the table (and its export) carries the loan's own currency.
    const ibEur = within(accounts).getAllByRole("row").find((row) => row.textContent?.includes("U1") && row.textContent.includes("-€300.00"));
    expect(within(accounts).getByRole("columnheader", { name: /Loan currency/ })).toBeInTheDocument();
    expect(within(accounts).getByRole("columnheader", { name: /Event currency/ })).toBeInTheDocument();
    expect(ibEur).toHaveTextContent("EUR");
    expect(ibEur).toHaveTextContent("USD");

    const totals = screen.getByRole("table", { name: "Charged financing by currency" });
    expect(within(totals).getAllByRole("row")).toHaveLength(3);
    expect(totals).toHaveTextContent("-$1,854.75");
    expect(totals).toHaveTextContent("-€300.00");
    // -1,854.75 USD and -300 EUR are never summed into one figure.
    expect(container).not.toHaveTextContent("2,154.75");

    expect((await axe(container)).violations).toHaveLength(0);
  });

  it("says when a figure was not reported instead of showing zero", async () => {
    renderWithRouter(<FinancingCostPanel />);

    const accounts = await screen.findByRole("table", { name: "Financing costs by account and currency" });
    const u2 = within(accounts).getAllByRole("row").find((row) => row.textContent?.includes("U2"));
    expect(u2).toHaveTextContent("No financing events");
    expect(u2).toHaveTextContent("Not reported");
    expect(u2).not.toHaveTextContent("$0.00");

    const borrow = screen.getByRole("table", { name: "Borrow positions and provider-reported borrow cost" });
    // A positions table names where its rows come from.
    expect(borrow.closest("[data-position-source]")).toHaveTextContent("Source: each account's most recently retained broker statement.");
    const amc = within(borrow).getAllByRole("row").find((row) => row.textContent?.includes("AMC"));
    expect(amc).toHaveTextContent("Not reported");
    const gme = within(borrow).getAllByRole("row").find((row) => row.textContent?.includes("GME"));
    expect(gme).toHaveTextContent("18.5%");
    expect(gme).toHaveTextContent("$4.21");
    // Daily cost and collateral are money, so the table (and its export) names their currency.
    expect(within(borrow).getByRole("columnheader", { name: /Currency/ })).toBeInTheDocument();
    expect(gme).toHaveTextContent("USD");
  });

  it("surfaces data-quality signals: repeated events, unattributed events and per-account notes", async () => {
    renderWithRouter(<FinancingCostPanel />);

    expect(await screen.findByText("1 events not tied to an account")).toBeInTheDocument();
    expect(screen.getByText(/Repeated events counted once/)).toHaveTextContent("2");
    const notes = screen.getByRole("list", { name: "Financing cost notes" });
    expect(notes).toHaveTextContent("alpaca · A1");
    expect(notes).toHaveTextContent("paging did not complete");
    expect(notes).toHaveTextContent("Accrued interest is shown separately");
  });

  it("requests the chosen inclusive date range and refuses a reversed one", async () => {
    const user = userEvent.setup();
    renderWithRouter(<FinancingCostPanel />);
    await screen.findByRole("table", { name: "Financing costs by account and currency" });
    expect(api.getFinancingCosts).toHaveBeenLastCalledWith({ includeEvents: true, from: undefined, to: undefined }, expect.anything());

    expect(screen.getByText("Showing every retained event.")).toBeInTheDocument();
    vi.mocked(api.getFinancingCosts).mockResolvedValue({ ...center, fromDate: "2026-07-01", toDate: "2026-07-31" });

    await user.type(screen.getByLabelText("From"), "2026-07-01");
    await user.type(screen.getByLabelText("To"), "2026-07-31");
    await user.click(screen.getByRole("button", { name: "Apply dates" }));

    await waitFor(() =>
      expect(api.getFinancingCosts).toHaveBeenLastCalledWith({ includeEvents: true, from: "2026-07-01", to: "2026-07-31" }, expect.anything()));
    expect(screen.getByText("Showing events from 2026-07-01 to 2026-07-31.")).toBeInTheDocument();

    const calls = vi.mocked(api.getFinancingCosts).mock.calls.length;
    await user.clear(screen.getByLabelText("To"));
    await user.type(screen.getByLabelText("To"), "2026-06-01");
    expect(screen.getByRole("button", { name: "Apply dates" })).toBeDisabled();
    expect(vi.mocked(api.getFinancingCosts).mock.calls).toHaveLength(calls);
  });

  it("keeps the last loaded figures visible when a refresh fails", async () => {
    const user = userEvent.setup();
    renderWithRouter(<FinancingCostPanel />);
    await screen.findByRole("table", { name: "Financing costs by account and currency" });
    vi.mocked(api.getFinancingCosts).mockRejectedValueOnce(new Error("Statement connector services are not registered."));

    await user.type(screen.getByLabelText("From"), "2026-07-01");
    await user.click(screen.getByRole("button", { name: "Apply dates" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("not registered");
    expect(screen.getByRole("alert")).toHaveTextContent("last loaded figures remain visible");
    // The figures still on screen are the unfiltered ones, and the label must say so.
    expect(screen.getByText("Showing every retained event.")).toBeInTheDocument();
    expect(screen.queryByText(/Showing events from 2026-07-01/)).not.toBeInTheDocument();
    expect(screen.getByRole("table", { name: "Charged financing by currency" })).toHaveTextContent("-$1,854.75");
  });
  it("shows the borrow fee check with stated cost, charged fee and an unreported cost left blank", async () => {
    vi.mocked(api.getFinancingCosts).mockResolvedValue({
      ...center,
      accounts: [{
        ...center.accounts[0],
        borrowFeeChecks: [
          { symbol: "AMC", currency: "USD", status: "Differs", reportedDailyCost: 1, snapshotDate: "2026-07-31", latestDailyFee: 1.6, latestFeeDate: "2026-07-31", chargedFeeDays: 1, variance: 0.6, tolerance: 0.05 },
          { symbol: "NVDA", currency: "USD", status: "CostNotReported", reportedDailyCost: null, snapshotDate: "2026-07-31", latestDailyFee: null, latestFeeDate: null, chargedFeeDays: 0, variance: null, tolerance: 0.01 }
        ]
      }]
    });

    renderWithRouter(<FinancingCostPanel />);

    const table = await screen.findByRole("table", { name: /Borrow fee check/ });
    expect(within(table).getByText("Differs")).toBeInTheDocument();
    expect(within(table).getByText("Cost not reported")).toBeInTheDocument();
    expect(within(table).getByText("Not reported")).toBeInTheDocument();
    expect(within(table).getByText("None charged")).toBeInTheDocument();
  });
});
