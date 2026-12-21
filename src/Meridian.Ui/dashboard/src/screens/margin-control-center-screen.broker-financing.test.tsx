import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { describe, expect, it, vi } from "vitest";
import { BrokerFinancingPanel } from "@/screens/margin-control-center-screen.broker-financing";
import { renderWithRouter } from "@/test/render";
import type { BrokerFinancingAccount, BrokerFinancingCapacity } from "@/types/provider-ownership.types";

const account = (overrides: Partial<BrokerFinancingAccount> = {}): BrokerFinancingAccount => ({
  fundAccountId: "11111111-1111-4111-8111-111111111111", providerId: "alpaca", externalAccountId: "PA-1", connectionId: "alpaca-live",
  environment: "Live", reportedAt: "2026-12-21T14:58:00Z", freshness: "Current", currency: "USD", marginRegime: "RegulationT",
  borrowed: 12500, equity: 250000, cash: -12500, settledCash: -14000, unsettledCash: 1500, initialMargin: 90000,
  maintenanceMargin: 60000, maintenanceHeadroom: 190000, headroomBasis: "ExcessLiquidityFromSync",
  headroomShareOfEquity: 0.76, borrowedShareOfEquity: 0.05, buyingPower: 400000, regTBuyingPower: 320000,
  specialMemorandumAccount: 160000, isComplete: true, countedInTotals: true, notes: [], ...overrides
});

const capacity: BrokerFinancingCapacity = {
  generatedAt: "2026-12-21T15:00:00Z",
  staleAfterMinutes: 30,
  accountsNotReported: 1,
  notes: [
    "1 account has no retained broker report with a currency and is in no total. Unknown borrowing is not zero.",
    "1 account is below the maintenance requirement on the reported figures."
  ],
  currencies: [
    {
      environment: "Live", currency: "USD", accountCount: 2, staleAccountCount: 1, borrowed: 67500, accountsWithoutBorrowed: 0,
      equity: 290000, accountsWithoutEquity: 0, settledCash: -14000, accountsWithoutSettledCash: 1,
      smallestMaintenanceHeadroom: -6500, accountsWithoutHeadroom: 1, accountsBelowMaintenance: 1,
      oldestObservationAt: "2026-12-21T13:10:00Z", latestObservationAt: "2026-12-21T14:58:00Z"
    }
  ],
  accounts: [
    account(),
    account({
      fundAccountId: "22222222-2222-4222-8222-222222222222", providerId: "ibkr", externalAccountId: "U200", connectionId: "ib-live",
      reportedAt: "2026-12-21T13:10:00Z", freshness: "Stale", borrowed: 55000, equity: 40000, cash: -55000, settledCash: null,
      unsettledCash: null, initialMargin: null, maintenanceMargin: 46500, maintenanceHeadroom: -6500,
      headroomBasis: "EquityLessMaintenanceMargin", headroomShareOfEquity: -0.1625, borrowedShareOfEquity: 1.375, buyingPower: 0,
      notes: ["This report is older than the staleness limit; sync the account for present figures.", "The reported figures put this account below its maintenance requirement."]
    }),
    account({
      fundAccountId: "33333333-3333-4333-8333-333333333333", providerId: "robinhood", externalAccountId: "RH-9", connectionId: null,
      environment: "Unknown", reportedAt: null, freshness: "NotReported", currency: null, marginRegime: null, borrowed: null,
      equity: null, cash: null, settledCash: null, unsettledCash: null, initialMargin: null, maintenanceMargin: null,
      maintenanceHeadroom: null, headroomBasis: "NotAvailable", headroomShareOfEquity: null, borrowedShareOfEquity: null,
      buyingPower: null, regTBuyingPower: null, specialMemorandumAccount: null, isComplete: false,
      notes: ["No account report is retained for this link."]
    })
  ]
};

function rowFor(table: HTMLElement, text: string): HTMLElement {
  const row = within(table).getAllByRole("row").find(candidate => candidate.textContent?.includes(text));
  if (!row) throw new Error(`No row containing ${text}`);
  return row;
}

describe("broker borrowing and margin room", () => {
  it("totals borrowing per environment and currency and says how many accounts reported each figure", async () => {
    const load = vi.fn().mockResolvedValue(capacity);
    renderWithRouter(<BrokerFinancingPanel api={{ load }} />);

    const totals = await screen.findByRole("table", { name: "Broker borrowing by environment and currency" });
    const row = rowFor(totals, "USD");
    expect(row).toHaveTextContent("Live");
    expect(row).toHaveTextContent("2 · 1 stale");
    expect(row).toHaveTextContent("67,500.00 USD");
    expect(row).toHaveTextContent("-14,000.00 USD · 1 of 2 accounts");
    expect(row).toHaveTextContent("-6,500.00 USD · 1 of 2 accounts");
    expect(screen.getByLabelText("What to know about these figures")).toHaveTextContent("Unknown borrowing is not zero.");
    expect(screen.getByText(/older than 30 minutes, or dated in the future, is marked stale/)).toBeInTheDocument();
  });

  it("shows each account's borrowing beside its headroom, and where the headroom came from", async () => {
    const load = vi.fn().mockResolvedValue(capacity);
    renderWithRouter(<BrokerFinancingPanel api={{ load }} />);

    const accounts = await screen.findByRole("table", { name: "Broker borrowing and margin room by account" });
    const alpaca = rowFor(accounts, "PA-1");
    expect(alpaca).toHaveTextContent("12,500.00 USD");
    expect(alpaca).toHaveTextContent("190,000.00 USD");
    expect(alpaca).toHaveTextContent("excess liquidity from the account sync");
    expect(alpaca).toHaveTextContent("76.0%");
    expect(alpaca).toHaveTextContent("5.0%");
    expect(alpaca).toHaveTextContent("400,000.00 USD");
    expect(alpaca).toHaveTextContent("Current");

    const ib = rowFor(accounts, "U200");
    expect(ib).toHaveTextContent("Stale");
    expect(ib).toHaveTextContent("-6,500.00 USD");
    expect(ib).toHaveTextContent("equity less maintenance, calculated here");
    expect(ib).toHaveTextContent("137.5%");
    expect(ib).toHaveTextContent("The reported figures put this account below its maintenance requirement.");
  });

  it("says not reported for an account with no report, never zero", async () => {
    const load = vi.fn().mockResolvedValue(capacity);
    renderWithRouter(<BrokerFinancingPanel api={{ load }} />);

    const accounts = await screen.findByRole("table", { name: "Broker borrowing and margin room by account" });
    const row = rowFor(accounts, "RH-9");
    expect(row).toHaveTextContent("Never");
    expect(row).toHaveTextContent("No report");
    expect(row).toHaveTextContent("Not reported");
    expect(row).not.toHaveTextContent("0.00");
    expect(row).toHaveTextContent("No account report is retained for this link.");
  });

  it("offers a retry after a failed load and shows the figures once it succeeds", async () => {
    const load = vi.fn().mockRejectedValueOnce(new Error("Gateway timeout")).mockResolvedValueOnce(capacity);
    renderWithRouter(<BrokerFinancingPanel api={{ load }} />);
    expect(await screen.findByRole("alert")).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "Retry loading broker borrowing" }));

    expect(await screen.findByRole("table", { name: "Broker borrowing by environment and currency" })).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByRole("alert")).not.toBeInTheDocument());
  });

  it("shows only the failure when nothing was loaded", async () => {
    const load = vi.fn().mockRejectedValue(new Error("Forbidden"));
    renderWithRouter(<BrokerFinancingPanel api={{ load }} />);

    expect(await screen.findByRole("alert")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("has no accessibility violations", async () => {
    const load = vi.fn().mockResolvedValue(capacity);
    const { container } = renderWithRouter(<BrokerFinancingPanel api={{ load }} />);
    await screen.findByRole("table", { name: "Broker borrowing and margin room by account" });

    expect((await axe(container)).violations).toHaveLength(0);
  });
});
