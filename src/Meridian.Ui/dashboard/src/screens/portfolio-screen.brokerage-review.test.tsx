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
  hasDuplicateLink: false,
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
const windowBounds = { fromInclusive: "2026-11-01T00:00:00+00:00", untilExclusive: "2026-12-10T00:00:00+00:00" };
const coverage = { ...windowBounds, status: "Covered", coveredIntervals: [windowBounds], missingIntervals: [] };
const measured = {
  ...identity, hasSufficientHistory: true, currency: "USD", points: [{ date: "2026-11-01" }, { date: "2026-12-09" }],
  beginningEquityExact: "1000", endingEquityExact: "1098", netCashFlowExact: "97.9999", cashAdjustedReturnExact: "0.0001", warnings: []
};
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

afterEach(() => { vi.unstubAllGlobals(); vi.useRealTimers(); });

describe("Brokerage access and retained account evidence", () => {
  it("checks multipliers only on request and keeps the exact reported numbers within the selected link", async () => {
    const request = serve({
      [`${base}/brokerage-sync/contract-multipliers`]: {
        ...identity, positionsScanned: 5, contractsCompared: 2, contractsSkipped: 1, retrievedAt: identity.syncedAt,
        differences: [{ securityId: "option-id", securityVersion: 7, symbol: "XYZ", assetClass: "Option", quantity: "10",
          marketPrice: "2.50", marketValue: "2500.00", currency: "USD", storedMultiplier: "10", impliedMultiplier: "100.00000000000000001" }]
      }
    });
    const view = render(<BrokerageAccountReview account={account} />);
    expect(request).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole("button", { name: "Check contract multipliers" }));
    expect(await screen.findByText("100.00000000000000001")).toBeVisible();
    expect(screen.getByText("2500.00 USD")).toBeVisible();
    expect(screen.getByText(/2 contracts compared · 1 skipped/)).toBeVisible();
    expect(request).toHaveBeenCalledTimes(1);
    view.rerender(<BrokerageAccountReview account={{ ...account, linkId: "relinked" }} />);
    expect(screen.queryByText("100.00000000000000001")).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "Check contract multipliers" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(/account link or broker snapshot changed/i);
    expect(screen.queryByText("2500.00 USD")).toBeNull();
  });

  it("distinguishes missing comparable positions from a clean comparison", async () => {
    serve({ [`${base}/brokerage-sync/contract-multipliers`]: {
      ...identity, positionsScanned: 5, contractsCompared: 0, contractsSkipped: 2, retrievedAt: identity.syncedAt, differences: []
    } });
    render(<BrokerageAccountReview account={account} />);
    await userEvent.click(screen.getByRole("button", { name: "Check contract multipliers" }));
    expect(await screen.findByText(/No contracts had enough comparable evidence/)).toBeVisible();
    expect(screen.queryByText(/No differences/)).toBeNull();
  });

  it("shows the observation date without offering cash flow or return calculations for comparisons", () => {
    const comparisonAsOf = "2026-06-03T15:00:00Z";
    render(<BrokerageAccountReview account={{ ...account, comparisonAsOf, providerId: "snaptrade" }} />);
    expect(screen.getByText(/Cash flow and performance history are unavailable/)).toBeVisible();
    expect(screen.getByText(/Comparison as of/).querySelector("time")).toHaveAttribute("datetime", comparisonAsOf);
    expect(screen.getAllByRole("button").map(button => button.textContent)).toEqual(["Review this balance"]);
    expect(screen.queryByText(/Cash flow and performance dates/)).not.toBeInTheDocument();
  });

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

  it("shows two logins at one broker as separate rows", async () => {
    const row = { providerId: "alpaca", portfolioSupported: true, activitySupported: true };
    serve({
      "/api/fund-accounts/brokerage-sync/discovery": {
        isComplete: false, unverifiedLinks: 0, providers: [
          { ...row, connectionId: "fund-1", status: "Success", accountCount: 1 },
          { ...row, connectionId: "fund-2", status: "Unavailable", accountCount: 0 }
        ]
      }
    });
    render(<BrokerDiscovery />);
    await userEvent.click(screen.getByRole("button", { name: "Check broker access" }));
    expect(await screen.findByLabelText("alpaca · fund-1")).toHaveTextContent("Matched accounts1");
    expect(screen.getByLabelText("alpaca · fund-2")).toHaveTextContent("Not available");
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
      [`${base}/performance`]: { ...measured, coverage }
    });
    render(<BrokerageAccountReview account={account} />);
    await review();
    expect(await screen.findByLabelText("Performance over retained balances")).toHaveTextContent("0.0001 USD");
    expect(screen.getByLabelText("Performance coverage")).toHaveTextContent("2026-11-01 00:00:00 UTC to 2026-12-10 00:00:00 UTC");
    expect(screen.getByText(/2026-11-01 through 2026-12-09/)).toHaveTextContent("can differ from investment return");
  });

  it("keeps cash evidence visible across gaps and suppresses a return even when the latest activity read succeeded", async () => {
    const gap = { fromInclusive: "2026-12-02T12:01:03.0123456Z", untilExclusive: "2026-12-03T00:00:00Z" };
    const gaps = {
      ...coverage, status: "Gaps", missingIntervals: [gap],
      coveredIntervals: [{ ...windowBounds, untilExclusive: gap.fromInclusive }, { ...windowBounds, fromInclusive: gap.untilExclusive }]
    };
    serve({
      [`${base}/brokerage-sync/status`]: { ...status, activityReceived: true, activityComplete: true, warnings: [] },
      [`${base}/cash-flow`]: { ...cash, coverage: { ...gaps, fromInclusive: null, untilExclusive: null } },
      [`${base}/performance`]: { ...measured, coverage: gaps, warnings: ["Choose a shorter period."] }
    });
    render(<BrokerageAccountReview account={account} />);
    await review();
    expect(await screen.findByLabelText("Latest sync attempt")).toHaveTextContent("Received, complete");
    expect(screen.getByLabelText("Cash flow coverage")).toHaveTextContent("Covered interval 2");
    expect(screen.getByLabelText("Performance coverage")).toHaveTextContent("Missing interval2026-12-02 12:01:03.0123456 UTC to 2026-12-03 00:00:00 UTC");
    expect(screen.getByLabelText("Cash flow in USD")).toHaveTextContent("97.9999 USD");
    expect(screen.getByText("Choose a shorter period.")).toBeVisible();
    expect(screen.getByText("Performance withheld.")).toBeVisible();
    expect(screen.queryByLabelText("Performance over retained balances")).toBeNull();
  });

  it.each([
    [undefined, "Coverage unverified"], ["Unverified", "Coverage unverified"], ["Incomplete", "Activity read incomplete"],
    ["Unsupported", "Cash activity unsupported"], ["NoWindow", "No bounded window"]
  ])("does not accept legacy or unsupported return evidence (%s)", async (state, label) => {
    serve({ [`${base}/performance`]: { ...measured, coverage: state && { status: state, coveredIntervals: [], missingIntervals: [] } } });
    render(<BrokerageAccountReview account={account} />);
    await review();
    expect(await screen.findByLabelText("Performance coverage")).toHaveTextContent(label!);
    expect(screen.queryByLabelText("Performance over retained balances")).toBeNull();
  });

  it("refuses a covered verdict that also lists a missing interval", async () => {
    serve({ [`${base}/performance`]: { ...measured, coverage: { ...coverage, missingIntervals: [windowBounds] } } });
    render(<BrokerageAccountReview account={account} />);
    await review();
    expect(await screen.findByLabelText("Performance coverage")).toHaveTextContent("Coverage unverified");
    expect(screen.queryByLabelText("Performance over retained balances")).toBeNull();
  });

  it("restricts both reads to inclusive UTC dates and discards evidence when either date changes", async () => {
    vi.useFakeTimers({ toFake: ["Date"] }).setSystemTime(new Date(2026, 11, 14));
    const user = userEvent.setup();
    const period = { from: "2026-12-04", to: "2026-12-09" };
    const query = "?from=2026-12-04&to=2026-12-09";
    const request = serve({
      [`${base}/cash-flow${query}`]: { ...cash, ...period },
      [`${base}/performance${query}`]: { ...performance, ...period }
    });
    render(<BrokerageAccountReview account={account} />);
    await user.click(screen.getByRole("button", { name: /Through Latest retained/ }));
    await user.click(screen.getByRole("button", { name: /December 9, 2026/ }));
    await user.click(screen.getByRole("button", { name: /From Earliest retained/ }));
    await user.click(screen.getByRole("button", { name: /December 14, 2026/ }));
    expect(screen.getByRole("alert")).toHaveTextContent("Choose an end date");
    expect(screen.getByRole("button", { name: "Review sync and cash flow" })).toBeDisabled();
    expect(request).not.toHaveBeenCalled();
    await user.click(screen.getByRole("button", { name: /From Dec 14/ }));
    await user.click(screen.getByRole("button", { name: /December 4, 2026/ }));
    await review();
    expect(await screen.findByLabelText("Cash flow in USD")).toBeVisible();
    expect(screen.getByText("Performance withheld.")).toBeVisible();
    expect(request).toHaveBeenCalledTimes(4);
    await user.click(screen.getByRole("button", { name: "Clear dates" }));
    expect(screen.queryByLabelText("Cash flow in USD")).toBeNull();
    expect(screen.queryByText("Performance withheld.")).toBeNull();
  });

  it("rejects an ignored date filter", async () => {
    vi.useFakeTimers({ toFake: ["Date"] }).setSystemTime(new Date(2026, 11, 14));
    serve({ [`${base}/cash-flow?to=2026-12-09`]: cash });
    render(<BrokerageAccountReview account={account} />);
    await userEvent.click(screen.getByRole("button", { name: /Through Latest retained/ }));
    await userEvent.click(screen.getByRole("button", { name: /December 9, 2026/ }));
    await review();
    expect(await screen.findByRole("alert")).toHaveTextContent("different date range");
    expect(screen.queryByLabelText("Cash flow in USD")).toBeNull();
  });

  it("rejects a review when the sync belongs to a different environment", async () => {
    serve();
    render(<BrokerageAccountReview account={{ ...account, environment: "live" }} />);
    await review();
    expect(await screen.findByRole("alert")).toHaveTextContent("environment");
    expect(screen.queryByLabelText("Cash flow in USD")).toBeNull();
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

  it("shows each return with its method, basis and the reason one is withheld", async () => {
    const figure = { currency: "USD", periodStart: "2026-11-01", periodEnd: "2026-12-09", subPeriodCount: 1, candidateRates: [], source: "brokerage-balance-snapshots" };
    serve({ [`${base}/performance`]: { ...measured, coverage, returnFigures: [
      { ...figure, convention: "TimeWeighted", status: "Reported", value: 0.05, annualizedValue: null, reasons: ["Measured from balances."] },
      { ...figure, convention: "MoneyWeighted", status: "ReviewRequired", value: 0.99, annualizedValue: 0.99, reasons: ["Cash transaction(s) odd-7 could not be classified."] }
    ] } });
    render(<BrokerageAccountReview account={account} />);
    await review();
    const table = await screen.findByRole("table", { name: "Investment return by method" });
    const timeWeighted = within(table).getByRole("row", { name: /Time-weighted/ });
    expect(timeWeighted).toHaveTextContent("+5.00%");
    expect(timeWeighted).toHaveTextContent("Broker balances, USD");
    const moneyWeighted = within(table).getByRole("row", { name: /Money-weighted/ });
    expect(moneyWeighted).toHaveTextContent("Withheld");
    expect(moneyWeighted).toHaveTextContent("odd-7");
    expect(moneyWeighted).not.toHaveTextContent("99");
    expect(screen.getByText(/Deposits, withdrawals and cash transfers do not/)).toHaveTextContent("withheld when the broker shows holdings transferred in or out");
  });

  it("withholds every return when the activity read has no proven coverage", async () => {
    serve({ [`${base}/performance`]: { ...measured, returnFigures: [{ convention: "TimeWeighted", status: "Reported", value: 0.05, reasons: [] }] } });
    render(<BrokerageAccountReview account={account} />);
    await review();
    expect(await screen.findByText(/Return withheld/)).toBeVisible();
    expect(screen.queryByText(/5\.00%/)).toBeNull();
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
