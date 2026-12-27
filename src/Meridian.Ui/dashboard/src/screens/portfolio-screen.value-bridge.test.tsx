import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { BrokerageHouseholdAccount, BrokerageValueBridge } from "@/types";
import { BrokerageAccountReview } from "./portfolio-screen.brokerage-review";

const account = {
  fundAccountId: "11111111-1111-1111-1111-111111111111", providerId: "alpaca", externalAccountId: "PA-A", linkId: "generation-1",
  syncedAt: "2026-12-10T12:00:00Z", displayName: "Operating account", currency: "USD", warnings: []
} as unknown as BrokerageHouseholdAccount;
const row = (transactionId: string, category: string, amount: string) =>
  ({ transactionId, transactionType: category.toUpperCase(), category, amount, postedAt: "2026-07-30T20:00:00Z", symbol: "ACME", description: null });
const bridge: BrokerageValueBridge = {
  fundAccountId: account.fundAccountId, providerId: "alpaca", externalAccountId: "PA-A", linkId: "generation-1", syncedAt: account.syncedAt,
  from: null, to: null, isAvailable: true, openingDate: "2026-07-29", closingDate: "2026-07-31", currency: "USD",
  openingValue: "120000", closingValue: "9007199254860993.01",
  lines: [
    { kind: "DepositsLessWithdrawals", label: "Deposits less withdrawals", amount: "9007199254740993.01", entries: [row("dep-1", "Deposit", "9007199254740993.01")] },
    { kind: "DividendsAndInterest", label: "Dividends and interest received", amount: "0", entries: [] },
    { kind: "FeesAndInterestCharged", label: "Fees and interest charged", amount: "-7.75", entries: [row("fee-1", "Fee", "-7.75")] },
    { kind: "OtherCash", label: "Other or unclassified cash", amount: "0", entries: [] },
    { kind: "Remainder", label: "Price movement and unrecorded activity", amount: "7.75", entries: [row("buy-1", "Trade", "-30000"),
      { ...row("fill-1", "Trade", "0"), amount: null, description: "Buy 10 at 3000, commission 5" }] }
  ],
  reasons: [], notes: ["Buying or selling swaps cash for holdings."], nearestOpeningDates: [], nearestClosingDates: []
};
const route = `/api/fund-accounts/${account.fundAccountId}/value-bridge`;

function serve(respond: (path: string) => unknown) {
  const request = vi.fn(async (path: string) => {
    const body = respond(path);
    return body instanceof Response ? body : Response.json(body);
  });
  vi.stubGlobal("fetch", request);
  return request;
}
const explain = () => userEvent.click(screen.getByRole("button", { name: "Explain the change in value" }));

afterEach(() => vi.unstubAllGlobals());

describe("Broker account value bridge", () => {
  it("lists opening, each step and closing exactly, and opens the rows behind a step", async () => {
    const request = serve(() => bridge);
    const { container } = render(<BrokerageAccountReview account={account} />);
    expect(request).not.toHaveBeenCalled();
    await explain();

    const table = await screen.findByRole("table", { name: "Why the value changed, USD" });
    expect(within(table).getAllByRole("rowheader").map(cell => cell.textContent)).toEqual([
      "Value on 2026-07-29", "Deposits less withdrawals", "Dividends and interest received", "Fees and interest charged",
      "Other or unclassified cash", "Price movement and unrecorded activity", "Value on 2026-07-31"]);
    expect(within(table).getByRole("row", { name: /Value on 2026-07-31/ })).toHaveTextContent("9,007,199,254,860,993.01 USD");
    expect(within(table).getByRole("row", { name: /Fees and interest charged/ })).toHaveTextContent("7.75 USD");

    const toggle = screen.getByRole("button", { name: "Show activity for Deposits less withdrawals" });
    expect(toggle).toHaveAttribute("aria-expanded", "false");
    toggle.focus();
    await userEvent.keyboard("{Enter}");
    expect(within(screen.getByRole("table", { name: "Activity for Deposits less withdrawals" })).getByText("dep-1")).toBeVisible();

    await userEvent.click(screen.getByRole("button", { name: "Show activity for Price movement and unrecorded activity" }));
    expect(screen.getByText(/not part of the amount/)).toBeVisible();
    expect(screen.getByRole("table", { name: "Activity for Price movement and unrecorded activity" })).toHaveTextContent("buy-1");
    const fill = screen.getByRole("row", { name: /fill-1/ });
    expect(fill).toHaveTextContent("Buy 10 at 3000, commission 5");
    expect(fill).toHaveTextContent("Not given as cash");
    expect(screen.getByRole("button", { name: /activity for Price movement/ })).toHaveTextContent("2 trade rows");
    expect((await axe(container)).violations).toEqual([]);
  });

  it("names the nearest recorded dates and reads again from the one chosen", async () => {
    const reason = "No balance is recorded for 2026-07-30. The nearest recorded dates are 2026-07-29 and 2026-07-31.";
    const request = serve(path => path.includes("from=2026-07-29") ? { ...bridge, from: "2026-07-29" }
      : { ...bridge, isAvailable: false, currency: null, openingValue: null, closingValue: null, lines: [], notes: [], reasons: [reason], nearestOpeningDates: ["2026-07-29", "2026-07-31"] });
    render(<BrokerageAccountReview account={account} />);
    await explain();
    expect(await screen.findByText(reason)).toBeVisible();
    expect(screen.queryByRole("table")).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "Start from 2026-07-29" }));
    await explain();
    expect(await screen.findByRole("table", { name: "Why the value changed, USD" })).toBeVisible();
    expect(request.mock.calls.map(call => call[0])).toEqual([route, `${route}?from=2026-07-29`]);
  });

  it.each([{ externalAccountId: "PA-B" }, { syncedAt: "2026-12-09T12:00:00Z" }, { linkId: "generation-2" }])(
    "shows nothing when the answer belongs to another account or sync %o", async change => {
      serve(() => ({ ...bridge, ...change }));
      render(<BrokerageAccountReview account={account} />);
      await explain();
      expect(await screen.findByRole("alert")).toHaveTextContent("Refresh the portfolio");
      expect(screen.queryByRole("table")).toBeNull();
    });

  it("says when more access is needed", async () => {
    serve(() => new Response(null, { status: 403 }));
    render(<BrokerageAccountReview account={account} />);
    await explain();
    expect(await screen.findByRole("alert")).toHaveTextContent("requires additional access");
  });
});
