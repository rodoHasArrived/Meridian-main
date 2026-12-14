import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { BrokerageHouseholdAccount } from "@/types";
import { BrokerDiscovery, BrokerageAccountReview } from "./portfolio-screen.brokerage-review";

const identity = {
  fundAccountId: "11111111-1111-1111-1111-111111111111", providerId: "alpaca", externalAccountId: "PA-A",
  linkId: "generation-1", syncedAt: "2026-12-10T12:00:00Z"
};
const account: BrokerageHouseholdAccount = {
  ...identity, displayName: "Operating account", accountKind: "TaxableBrokerage", health: "Degraded",
  cash: 0, equity: null, buyingPower: 50, currency: "USD", positionCount: 1, cashTransactionCount: 3, warnings: []
};
const report = {
  ...identity, reportedAt: identity.syncedAt, tradingBlocked: true, optionsApprovedLevel: 2, restrictions: ["Close only"],
  completenessIssues: ["Equity missing."], cash: 0, buyingPower: 50, currency: "USD", isComplete: false
};
const cash = {
  ...identity, currency: null, netCashFlow: null, warnings: ["Review currencies independently."],
  currencyTotals: [
    { currency: "USD", totalInflows: "100", totalOutflows: "2.0001", netCashFlow: "97.9999",
      transactionCount: 2, externalCapital: "100", otherActivity: "-2.0001", unclassified: "0" },
    { currency: "EUR", totalInflows: "9007199254740993.01", totalOutflows: "0", netCashFlow: "9007199254740993.01",
      transactionCount: 1, externalCapital: "0", otherActivity: "0", unclassified: "9007199254740993.01" }
  ]
};
const performance = { ...identity, hasSufficientHistory: false, warnings: ["Balances and cash activity require a common currency."], points: [] };
const status = {
  ...identity, lastAttemptedSyncAt: identity.syncedAt, portfolioReceived: true, portfolioComplete: false,
  activityReceived: false, activityComplete: false, warnings: ["Activity was not returned."], health: "Degraded", environment: "paper"
};
const base = `/api/fund-accounts/${identity.fundAccountId}`;
const review = () => userEvent.click(screen.getByRole("button", { name: "Review sync and cash flow" }));

function serve(overrides: Record<string, unknown> = {}) {
  const routes: Record<string, unknown> = {
    [`${base}/brokerage-sync/status`]: status,
    "/api/portfolio/broker-reported-accounts": [report, { ...report, fundAccountId: "other", restrictions: ["Unrelated account"] }],
    [`${base}/cash-flow`]: cash,
    [`${base}/performance`]: performance,
    ...overrides
  };
  const request = vi.fn(async (path: string, options?: RequestInit) => {
    if ((options?.method ?? "GET") !== "GET" || !(path in routes)) throw new Error("Unexpected request");
    return routes[path] instanceof Response ? routes[path] : Response.json(routes[path]);
  });
  vi.stubGlobal("fetch", request);
  return request;
}

afterEach(() => { vi.unstubAllGlobals(); });

describe("Brokerage access and retained account evidence", () => {
  it("checks discovery only on request and distinguishes a failed read from zero visible matches", async () => {
    const request = serve({
      "/api/fund-accounts/brokerage-sync/discovery": {
        isComplete: false, unverifiedLinks: 1, providers: [
          { providerId: "alpaca", status: "Partial", accountCount: 1, portfolioSupported: true, activitySupported: true },
          { providerId: "ib", status: "Unavailable", accountCount: 0, portfolioSupported: true, activitySupported: false },
          { providerId: "other", status: "NoVisibleAccounts", accountCount: 0, portfolioSupported: false, activitySupported: false }
        ]
      }
    });
    render(<BrokerDiscovery />);
    expect(request).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole("button", { name: "Check broker access" }));
    expect(await screen.findByRole("status")).toHaveTextContent("Account discovery incomplete. Unable to verify 1 link.");
    expect(screen.getByLabelText("alpaca")).toHaveTextContent("Some links did not match");
    expect(screen.getByLabelText("ib")).toHaveTextContent("Not available");
    expect(screen.getByLabelText("ib")).toHaveTextContent("Not registered");
    expect(screen.getByLabelText("other")).toHaveTextContent("Matched accounts0");
    expect(request).toHaveBeenCalledTimes(1);
  });

  it("keeps restricted and absent balances explicit and preserves native decimals without adding mixed currencies", async () => {
    const request = serve();
    render(<BrokerageAccountReview account={account} />);
    expect(request).not.toHaveBeenCalled();
    await review();
    expect(await screen.findByLabelText("Latest sync attempt")).toHaveTextContent("Received, incomplete");
    expect(screen.getByLabelText("Latest sync attempt")).toHaveTextContent("Not received");
    expect(screen.getByRole("status")).toHaveTextContent("paper");
    const broker = within(screen.getByRole("group", { name: "Broker report for account PA-A" }));
    expect(broker.getByText("Cash").nextSibling).toHaveTextContent("0.00 USD");
    expect(broker.getByText("Equity").nextSibling).toHaveTextContent("Not reported");
    expect(broker.getByText("Trading").nextSibling).toHaveTextContent("Blocked");
    expect(broker.getByText("Transfers").nextSibling).toHaveTextContent("Not reported");
    expect(broker.getByText("Options level").nextSibling).toHaveTextContent("Not reported");
    expect(broker.getByText("Approved options level").nextSibling).toHaveTextContent("2");
    expect(screen.getByText(/Close only/)).toBeVisible();
    expect(screen.queryByText(/Unrelated account/)).toBeNull();
    expect(screen.getByLabelText("Cash flow in USD")).toHaveTextContent("97.9999 USD");
    expect(screen.getByLabelText("Cash flow in USD")).toHaveTextContent("-2.0001 USD");
    expect(screen.getByLabelText("Cash flow in EUR")).toHaveTextContent("9,007,199,254,740,993.01 EUR");
    expect(screen.getByText("Performance withheld.")).toBeVisible();
    expect(screen.getByText(/require a common currency/)).toBeVisible();
    expect(request).toHaveBeenCalledTimes(4);
  });

  it("uses the performance period and exact cash-adjusted change provided by the server", async () => {
    serve({
      [`${base}/brokerage-sync/status`]: { ...status, portfolioComplete: true, activityReceived: true, activityComplete: true, warnings: [] },
      [`${base}/cash-flow`]: { ...cash, currencyTotals: [cash.currencyTotals[0]], warnings: [] },
      [`${base}/performance`]: {
        ...identity, hasSufficientHistory: true, currency: "USD", points: [{ date: "2026-11-01" }, { date: "2026-12-09" }],
        beginningEquityExact: "1000", endingEquityExact: "1098", netCashFlowExact: "97.9999", cashAdjustedReturnExact: "0.0001", warnings: []
      }
    });
    render(<BrokerageAccountReview account={account} />);
    await review();
    expect(await screen.findByLabelText("Performance over retained balances")).toHaveTextContent("0.0001 USD");
    expect(screen.getByText(/2026-11-01 through 2026-12-09/)).toBeVisible();
  });

  it("keeps sync evidence readable when the current user lacks cash and performance access", async () => {
    serve({
      [`${base}/cash-flow`]: new Response(null, { status: 403 }),
      [`${base}/performance`]: new Response(null, { status: 403 })
    });
    render(<BrokerageAccountReview account={account} />);
    await review();
    expect(await screen.findByText("Cash flow requires additional access.")).toBeVisible();
    expect(screen.getByText("Performance requires additional access.")).toBeVisible();
    expect(screen.getByText("Activity was not returned.")).toBeVisible();
    expect(screen.queryByLabelText("Cash flow in USD")).toBeNull();
  });

  it.each([{ linkId: "generation-2" }, { externalAccountId: "pa-a" }, { fundAccountId: "different" }, { providerId: "ib" }, { syncedAt: "2026-12-09T12:00:00Z" }])(
    "withholds results for a mismatched identity or sync time %o", async change => {
      serve({ [`${base}/cash-flow`]: { ...cash, ...change } });
      render(<BrokerageAccountReview account={account} />);
      await review();
      expect(await screen.findByRole("alert")).toHaveTextContent("Refresh the portfolio");
      expect(screen.queryByLabelText("Cash flow in USD")).toBeNull();
    }
  );

  it.each([true, false])("shows earlier broker reports only when a missing portfolio was carried forward (stale %s)", async stale => {
    serve({
      [`${base}/brokerage-sync/status`]: { ...status, portfolioReceived: false, isStale: stale },
      "/api/portfolio/broker-reported-accounts": [{ ...report, syncedAt: "2026-12-09T11:00:00Z", reportedAt: "2026-12-09T10:50:00Z" }]
    });
    render(<BrokerageAccountReview account={account} />);
    await review();
    expect(await screen.findByLabelText("Cash flow in USD")).toBeVisible();
    if (stale) {
      expect(screen.getByText(/Earlier broker report retained/)).toBeVisible();
      expect(screen.getByText(/Close only/)).toBeVisible();
    } else {
      expect(screen.getByText(/No matching broker report/)).toBeVisible();
      expect(screen.queryByText(/Close only/)).toBeNull();
    }
  });

  it("aborts a pending review on account change", async () => {
    const request = vi.fn((_path: string, _options: RequestInit) => new Promise<Response>(() => {}));
    vi.stubGlobal("fetch", request);
    const { rerender } = render(<BrokerageAccountReview account={account} />);
    await review();
    expect(request).toHaveBeenCalledTimes(4);
    rerender(<BrokerageAccountReview account={{ ...account, externalAccountId: "PA-B" }} />);
    expect(request.mock.calls.every(([, options]) => options.signal?.aborted)).toBe(true);
    expect(screen.queryByText("Checking…")).toBeNull();
  });
});
