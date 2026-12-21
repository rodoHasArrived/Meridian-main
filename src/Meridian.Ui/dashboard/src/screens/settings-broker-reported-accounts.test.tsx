import { render, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { BrokerReportedAccounts, belongsToConnection } from "./settings-broker-reported-accounts";
import type { BrokerReportedAccountState } from "@/types/provider-ownership.types";

const state = (overrides: Partial<BrokerReportedAccountState> = {}): BrokerReportedAccountState => ({
  fundAccountId: "11111111-1111-1111-1111-111111111111", providerId: "alpaca", externalAccountId: "PA-1", connectionId: "broker-a",
  syncedAt: "2026-12-07T14:30:00Z", reportedAt: "2026-12-07T14:29:00Z", status: "active", marginRegime: "RegulationT",
  tradingBlocked: false, accountBlocked: false, transfersBlocked: false, shortingEnabled: true,
  optionsApprovedLevel: 2, optionsTradingLevel: 1, restrictions: [], currency: "USD",
  cash: -12500, equity: 250000, buyingPower: 400000, marginDebit: 12500, maintenanceMargin: 60000, excessLiquidity: 190000,
  isComplete: true, completenessIssues: [], ...overrides
});

const props = { displayName: "Alpaca", connectionId: "broker-a", providerFamilyId: "alpaca", externalAccountId: "PA-1" };

describe("broker-reported accounts", () => {
  it("shows what the broker reported, with margin debit separate from buying power", async () => {
    const load = vi.fn().mockResolvedValue([state(), state({ fundAccountId: "2", connectionId: "another", externalAccountId: "PA-9" })]);
    render(<BrokerReportedAccounts {...props} api={{ load }} />);

    const report = await screen.findByRole("group", { name: "Broker report for account PA-1" });
    expect(report).toHaveTextContent("reported 2026-12-07 14:29 UTC");
    expect(within(report).getByText("Short selling").nextSibling).toHaveTextContent("Enabled");
    expect(within(report).getByText("Trading").nextSibling).toHaveTextContent("Not blocked");
    expect(within(report).getByText("Options level").nextSibling).toHaveTextContent("1");
    expect(within(report).getByText("Margin debit").nextSibling).toHaveTextContent("12,500");
    expect(within(report).getByText("Buying power").nextSibling).toHaveTextContent("400,000");
    expect(screen.queryByRole("group", { name: "Broker report for account PA-9" })).not.toBeInTheDocument();
  });

  it("shows settled cash and margin figures the broker reported, and not reported for the ones it left out", async () => {
    const load = vi.fn().mockResolvedValue([state({ settledCash: 31250.75, initialMargin: 90000, regTBuyingPower: 320000 })]);
    render(<BrokerReportedAccounts {...props} api={{ load }} />);

    const report = await screen.findByRole("group", { name: "Broker report for account PA-1" });
    expect(within(report).getByText("Settled cash").nextSibling).toHaveTextContent("31,250.75");
    expect(within(report).getByText("Initial margin").nextSibling).toHaveTextContent("90,000");
    expect(within(report).getByText("Reg T buying power").nextSibling).toHaveTextContent("320,000");
    expect(within(report).getByText("Unsettled cash").nextSibling).toHaveTextContent("Not reported");
    expect(within(report).getByText("SMA").nextSibling).toHaveTextContent("Not reported");
  });

  it("says not reported for what the broker left out, never no or zero", async () => {
    const load = vi.fn().mockResolvedValue([state({
      providerId: "ibkr", tradingBlocked: null, accountBlocked: null, transfersBlocked: null, shortingEnabled: null,
      optionsApprovedLevel: null, optionsTradingLevel: null, maintenanceMargin: null, marginRegime: null,
      isComplete: false, completenessIssues: ["Positions are valued at average cost; Interactive Brokers position callbacks carry no market price."]
    })]);
    render(<BrokerReportedAccounts {...props} api={{ load }} />);

    const report = await screen.findByRole("group", { name: "Broker report for account PA-1" });
    for (const label of ["Trading", "Account", "Transfers", "Short selling", "Options level", "Maintenance margin", "Margin type"])
      expect(within(report).getByText(label).nextSibling).toHaveTextContent("Not reported");
    expect(within(report).getByLabelText("Gaps in the report for account PA-1")).toHaveTextContent("valued at average cost");
    expect(report).toHaveTextContent("The broker did not certify this read as complete.");
  });

  it("keeps sub-cent amounts visible and never defaults an absent currency to dollars", async () => {
    const load = vi.fn().mockResolvedValue([
      state({ cash: 0.0001 }), state({ fundAccountId: "second", externalAccountId: "PA-2", cash: 500, currency: null })
    ]);
    render(<BrokerReportedAccounts {...props} api={{ load }} />);
    const first = await screen.findByRole("group", { name: "Broker report for account PA-1" });
    expect(within(first).getByText("Cash").nextSibling).toHaveTextContent("0.0001 USD");
    const second = screen.getByRole("group", { name: "Broker report for account PA-2" });
    expect(within(second).getByText("Cash").nextSibling).toHaveTextContent("Not available");
  });

  it("shows no figures when the last sync retained no account report", async () => {
    const load = vi.fn().mockResolvedValue([state({ reportedAt: null, cash: null, equity: null, buyingPower: null, marginDebit: null, status: null,
      completenessIssues: ["Broker cash (TotalCashValue) was not reported; the cash figure is a placeholder, not a balance."] })]);
    render(<BrokerReportedAccounts {...props} api={{ load }} />);

    const report = await screen.findByRole("group", { name: "Broker report for account PA-1" });
    expect(report).toHaveTextContent("no account report retained (last sync attempt 2026-12-07 14:30 UTC)");
    expect(within(report).queryByText("Cash")).not.toBeInTheDocument();
    expect(report).toHaveTextContent("Broker cash (TotalCashValue) was not reported");
  });

  it("renders a non-UTC broker timestamp in UTC", async () => {
    const load = vi.fn().mockResolvedValue([state({ reportedAt: "2026-12-07T09:29:00-05:00" })]);
    render(<BrokerReportedAccounts {...props} api={{ load }} />);

    expect(await screen.findByRole("group", { name: "Broker report for account PA-1" })).toHaveTextContent("reported 2026-12-07 14:29 UTC");
  });

  it("lists reported restrictions", async () => {
    const load = vi.fn().mockResolvedValue([state({ restrictions: ["pattern_day_trader", "options_closing_only"] })]);
    render(<BrokerReportedAccounts {...props} api={{ load }} />);

    expect(await screen.findByText("Restrictions reported: pattern_day_trader, options_closing_only")).toBeInTheDocument();
  });

  it("says nothing has synced when no linked account matches", async () => {
    const load = vi.fn().mockResolvedValue([state({ connectionId: "another" })]);
    render(<BrokerReportedAccounts {...props} api={{ load }} />);

    expect(await screen.findByText(/No broker report is available to you/)).toBeInTheDocument();
  });

  it("reports an unavailable source without showing stale or empty figures", async () => {
    const load = vi.fn().mockRejectedValue(new Error("Forbidden"));
    render(<BrokerReportedAccounts {...props} api={{ load }} />);

    const banner = await screen.findByText("Broker reports unavailable");
    expect(banner.closest("[role=status]")).toHaveTextContent("Forbidden");
    expect(screen.queryByRole("group")).not.toBeInTheDocument();
    expect(screen.queryByText(/No broker report is available/)).not.toBeInTheDocument();
  });

  it("matches a link by connection when it names one, and by broker and account only when it names none", () => {
    expect(belongsToConnection(state({ connectionId: "BROKER-A" }), props)).toBe(true);
    // A link that names another connection is not adopted because the account number happens to match.
    expect(belongsToConnection(state({ connectionId: "other" }), props)).toBe(false);
    expect(belongsToConnection(state({ connectionId: null }), props)).toBe(true);
    expect(belongsToConnection(state({ connectionId: null, providerId: "ibkr" }), props)).toBe(false);
    expect(belongsToConnection(state({ connectionId: null, externalAccountId: "PA-2" }), props)).toBe(false);
    expect(belongsToConnection(state({ connectionId: null, externalAccountId: "pa-1" }), props)).toBe(false);
    expect(belongsToConnection(state({ connectionId: null }), { ...props, externalAccountId: null })).toBe(false);
  });
});
