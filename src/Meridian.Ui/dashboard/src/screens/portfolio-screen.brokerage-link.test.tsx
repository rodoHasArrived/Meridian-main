import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { BrokerageLinkFlow } from "./portfolio-screen.brokerage-link";
import { BrokerageSyncNow, BrokerageSyncOutcome } from "./portfolio-screen.brokerage-sync-run";

const FUND_A = "11111111-1111-1111-1111-111111111111";
const FUND_B = "22222222-2222-2222-2222-222222222222";
const fund = (accountId: string, displayName: string, accountCode: string) =>
  ({ accountId, displayName, accountCode, baseCurrency: "USD", isActive: true });
const paper = {
  providerId: "alpaca", accountId: "PA-1", displayName: "Paper one", status: "ACTIVE", currency: "USD",
  retrievedAt: "2026-12-24T10:00:00Z", accountKind: "TaxableBrokerage", connectionId: "conn-paper"
};
const live = { ...paper, accountId: "LV-9", displayName: "Live nine", connectionId: "conn-live" };
const unlinked = (fundAccountId: string) => ({
  fundAccountId, providerId: null, externalAccountId: null, health: "Unlinked", isLinked: false, isStale: false,
  lastAttemptedSyncAt: null, lastSuccessfulSyncAt: null, lastError: null, positionCount: 0, openOrderCount: 0, fillCount: 0,
  cashTransactionCount: 0, securityMissingCount: 0, warnings: []
});
const linked = (fundAccountId: string, externalAccountId: string, linkId = "old-link") => ({
  ...unlinked(fundAccountId), providerId: "alpaca", externalAccountId, health: "Healthy", isLinked: true, linkId, environment: "paper",
  lastAttemptedSyncAt: "2026-12-20T10:00:00Z", lastSuccessfulSyncAt: "2026-12-20T10:00:00Z"
});
const synced = {
  ...linked(FUND_A, "PA-1", "new-link"), lastAttemptedSyncAt: "2026-12-24T10:01:00Z", lastSuccessfulSyncAt: "2026-12-24T10:01:00Z",
  portfolioReceived: true, portfolioComplete: true, activityReceived: true, activityComplete: true, cashTransactionsSupported: true,
  positionCount: 4, cashTransactionCount: 2
};
const savedLink = { fundAccountId: FUND_A, providerId: "alpaca", externalAccountId: "PA-1", displayName: "x", linkId: "new-link", connectionId: "conn-paper", environment: "paper" };
const allPermissions = ["AdminMaintenance", "ViewTrades", "ExecuteTrades", "ManageCredentials"];
const statusPath = (id: string) => `/api/fund-accounts/${id}/brokerage-sync/status`;
const linkPath = `/api/fund-accounts/${FUND_A}/brokerage-sync/link`;
const runPath = `/api/fund-accounts/${FUND_A}/brokerage-sync/run`;

function serve(overrides: Record<string, unknown> = {}) {
  const routes: Record<string, unknown> = {
    "/api/auth/me": { username: "owner", permissionNames: allPermissions },
    "/api/fund-accounts/brokerage-sync/accounts": [paper, live],
    "/api/fund-accounts": [fund(FUND_A, "Operating", "OPS"), fund(FUND_B, "Reserve", "RSV")],
    "/api/provider-routing/connections": [
      { connectionId: "conn-paper", credentialEnvironment: "paper" }, { connectionId: "conn-live", credentialEnvironment: "live" }
    ],
    [statusPath(FUND_A)]: unlinked(FUND_A),
    [statusPath(FUND_B)]: unlinked(FUND_B),
    [linkPath]: savedLink,
    [runPath]: synced,
    ...overrides
  };
  const request = vi.fn(async (path: string, options?: RequestInit) => {
    if (!(path in routes)) throw new Error(`Unexpected ${options?.method ?? "GET"} ${path}`);
    const value = routes[path];
    if (value instanceof Error) throw value;
    return value instanceof Response ? value.clone() : Response.json(value);
  });
  vi.stubGlobal("fetch", request);
  const calls = (path: string) => request.mock.calls.filter(([called]) => called === path);
  return { calls, routes, request };
}

async function open(onSynced?: () => void) {
  render(<MemoryRouter><BrokerageLinkFlow onSynced={onSynced} /></MemoryRouter>);
  await userEvent.click(screen.getByRole("button", { name: "Link a broker account" }));
}
async function choose(broker: RegExp, fundName: RegExp) {
  const brokerSelect = await screen.findByLabelText("1. Broker account");
  await userEvent.selectOptions(brokerSelect, within(brokerSelect).getByRole("option", { name: broker }));
  const fundSelect = screen.getByLabelText("2. Fund account");
  await userEvent.selectOptions(fundSelect, within(fundSelect).getByRole("option", { name: fundName }));
}
const fact = (label: string) => within(screen.getByRole("group", { name: "Sync result" })).getByText(label).nextSibling;

afterEach(() => { vi.unstubAllGlobals(); });

describe("BrokerageLinkFlow", () => {
  it("opens a dated comparison for the exact account and provider while leaving activity unavailable", () => {
    const comparisonAsOf = "2026-06-05T18:35:00Z";
    render(<MemoryRouter><BrokerageSyncOutcome status={{ ...synced, providerId: "snaptrade", health: "Stale",
      activityReceived: false, activityComplete: null, portfolioComplete: false, cashTransactionsSupported: false,
      comparisonAsOf, isStale: true, environment: "live" }} /></MemoryRouter>);
    expect(screen.getByText("Stale portfolio comparison")).toBeVisible();
    expect(screen.getByText("Unavailable for comparison accounts")).toBeVisible();
    expect(screen.getByRole("link", { name: "Review comparison positions" })).toHaveAttribute(
      "href", `/portfolio/brokerage-sync?fundAccountId=${FUND_A}&positionProvider=snaptrade`);
    expect(document.querySelector("time")?.dateTime).toBe(comparisonAsOf);
  });

  it("contacts no broker until asked, then links with the account's connection and environment and runs the first sync", async () => {
    const { calls, request } = serve();
    const onSynced = vi.fn();
    render(<MemoryRouter><BrokerageLinkFlow onSynced={onSynced} /></MemoryRouter>);
    expect(request).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole("button", { name: "Link a broker account" }));
    await choose(/PA-1/, /Operating/);
    expect(screen.queryByRole("group", { name: "Confirm before linking" })).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "Link PAPER account and sync" }));

    expect(await screen.findByText("Sync healthy")).toBeVisible();
    expect(JSON.parse(String(calls(linkPath)[0][1]?.body))).toEqual({
      providerId: "alpaca", externalAccountId: "PA-1", accountKind: "TaxableBrokerage", connectionId: "conn-paper", environment: "paper"
    });
    expect(calls(runPath)[0][1]?.body).toBe("{}");
    expect(fact("Broker sign-in")).toHaveTextContent("Accepted for this sync");
    expect(fact("Account access")).toHaveTextContent("Broker returned this account's portfolio");
    expect(fact("Positions")).toHaveTextContent("4");
    expect(fact("Cash transactions")).toHaveTextContent("2");
    expect(onSynced).toHaveBeenCalledTimes(1);
  });

  it("reads health, not the HTTP status, and never shows an unreceived count as zero", async () => {
    serve({ [runPath]: { ...synced, health: "Failed", lastError: null, portfolioReceived: false, portfolioComplete: null, activityReceived: null,
      activityComplete: null, positionCount: 0, cashTransactionCount: 0, warnings: ["Portfolio snapshot failed: timeout"], lastSuccessfulSyncAt: null } });
    await open();
    await choose(/PA-1/, /Operating/);
    await userEvent.click(screen.getByRole("button", { name: "Link PAPER account and sync" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Sync failed");
    expect(fact("Broker sign-in")).toHaveTextContent("Not confirmed by this sync");
    expect(fact("Portfolio")).toHaveTextContent("Not received");
    expect(fact("Positions")).toHaveTextContent("Not received");
    expect(fact("Cash transactions")).toHaveTextContent("Unknown");
    expect(fact("Last successful sync")).toHaveTextContent("None recorded");
    expect(screen.getByText("Portfolio snapshot failed: timeout")).toBeVisible();
  });

  it("requires confirmation when the broker account is linked elsewhere or the fund account has a link", async () => {
    const { calls } = serve({ [statusPath(FUND_A)]: linked(FUND_A, "PA-7"), [statusPath(FUND_B)]: linked(FUND_B, "PA-1") });
    await open();
    await choose(/PA-1/, /Operating/);
    const confirm = screen.getByRole("group", { name: "Confirm before linking" });
    expect(confirm).toHaveTextContent("already linked to Reserve (RSV)");
    expect(confirm).toHaveTextContent("Operating (OPS) is already linked to alpaca account PA-7");
    expect(confirm).toHaveTextContent("starts a new activity history");
    const submit = screen.getByRole("button", { name: "Replace link with PAPER account and sync" });
    expect(submit).toBeDisabled();
    await userEvent.click(within(confirm).getByRole("checkbox"));
    await userEvent.click(submit);
    await waitFor(() => expect(calls(linkPath)).toHaveLength(1));
  });

  it("drops the confirmation when the selection changes", async () => {
    serve({ [statusPath(FUND_A)]: linked(FUND_A, "PA-7") });
    await open();
    await choose(/PA-1/, /Operating/);
    await userEvent.click(screen.getByRole("checkbox"));
    await choose(/LV-9/, /Operating/);
    expect(screen.getByRole("checkbox")).not.toBeChecked();
  });

  it("warns before replacing a working link with a comparison that provides no activity", async () => {
    const { calls } = serve({
      [statusPath(FUND_A)]: linked(FUND_A, "PA-7"),
      "/api/fund-accounts/brokerage-sync/accounts": [{ ...live, providerId: "snaptrade" }]
    });
    await open();
    await choose(/LV-9/, /Operating/);
    const review = screen.getByRole("group", { name: "Review the link" });
    expect(review).toHaveTextContent("Read-only comparison");
    expect(review).toHaveTextContent("This comparison will replace alpaca account PA-7");
    expect(review).toHaveTextContent("choose a separate fund account");
    expect(within(review).getByRole("button", { name: "Replace link with LIVE account and sync" })).toBeDisabled();
    expect(calls(linkPath)).toHaveLength(0);
  });

  it("makes a live account unmistakable", async () => {
    serve();
    await open();
    await choose(/^LIVE · alpaca · Live nine/, /Operating/);
    const review = screen.getByRole("group", { name: "Review the link" });
    expect(review).toHaveTextContent("This is a live, real-money account.");
    expect(within(review).getByRole("button", { name: "Link LIVE account and sync" })).toBeEnabled();
  });

  it("stops before syncing when the environment is unknown and shows what the host saved", async () => {
    const { calls } = serve({
      "/api/provider-routing/connections": new Response("{}", { status: 403 }), [linkPath]: { ...savedLink, environment: "live" }
    });
    await open();
    await choose(/Environment unknown.*PA-1/, /Operating/);
    await userEvent.click(screen.getByRole("checkbox"));
    await userEvent.click(screen.getByRole("button", { name: "Link account" }));
    expect(await screen.findByText("Link saved · LIVE")).toBeVisible();
    expect(calls(runPath)).toHaveLength(0);
    await userEvent.click(screen.getByRole("button", { name: "Run first sync" }));
    await waitFor(() => expect(calls(runPath)).toHaveLength(1));
  });

  it("does not sync when the saved environment differs from the reviewed one", async () => {
    const { calls } = serve({ [linkPath]: { ...savedLink, environment: "live" } });
    await open();
    await choose(/PA-1/, /Operating/);
    await userEvent.click(screen.getByRole("button", { name: "Link PAPER account and sync" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The saved link differs from what you reviewed");
    expect(calls(runPath)).toHaveLength(0);
  });

  it("never repeats a link whose outcome is unknown", async () => {
    const { calls } = serve({ [linkPath]: new TypeError("network") });
    await open();
    await choose(/PA-1/, /Operating/);
    await userEvent.click(screen.getByRole("button", { name: "Link PAPER account and sync" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The link outcome is not known");
    expect(calls(linkPath)).toHaveLength(1);
    expect(screen.getByRole("button", { name: "Link PAPER account and sync" })).toBeDisabled();
  });

  it("does not replace a link that appeared after the accounts were listed", async () => {
    const { calls, routes } = serve();
    await open();
    await choose(/PA-1/, /Operating/);
    routes[statusPath(FUND_A)] = linked(FUND_A, "PA-8", "someone-else");
    await userEvent.click(screen.getByRole("button", { name: "Link PAPER account and sync" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("link changed since you listed the accounts");
    expect(calls(linkPath)).toHaveLength(0);
  });

  it("does not present a guessed broker account as a saved link", async () => {
    serve({ [statusPath(FUND_A)]: { ...linked(FUND_A, "OPS"), linkId: null, lastAttemptedSyncAt: null, lastSuccessfulSyncAt: null, health: "Stale" } });
    await open();
    await choose(/PA-1/, /Operating \(OPS\) · not linked/);
    expect(screen.queryByRole("group", { name: "Confirm before linking" })).toBeNull();
  });

  it("links and syncs under the name the connection uses when the broker lists the account under another", async () => {
    const { calls } = serve({
      "/api/fund-accounts/brokerage-sync/accounts": [{ ...paper, configuredAccountId: "uuid-1" }],
      [linkPath]: { ...savedLink, externalAccountId: "uuid-1" }, [runPath]: { ...synced, externalAccountId: "uuid-1" }
    });
    await open();
    await choose(/PA-1/, /Operating/);
    expect(screen.getByRole("group", { name: "Review the link" })).toHaveTextContent("uuid-1, the name the connection uses");
    await userEvent.click(screen.getByRole("button", { name: "Link PAPER account and sync" }));
    expect(await screen.findByText("Sync healthy")).toBeVisible();
    expect(JSON.parse(String(calls(linkPath)[0][1]?.body))).toMatchObject({ externalAccountId: "uuid-1" });
  });

  it("recognizes links saved under the name the connection uses", async () => {
    serve({
      "/api/fund-accounts/brokerage-sync/accounts": [{ ...paper, configuredAccountId: "uuid-1" }],
      [statusPath(FUND_A)]: linked(FUND_A, "uuid-1")
    });
    await open();
    await choose(/PA-1/, /Operating/);
    expect(screen.getByRole("button", { name: "Sync now: Operating (OPS)" })).toBeEnabled();
    await choose(/PA-1/, /Reserve/);
    expect(screen.getByRole("group", { name: "Confirm before linking" })).toHaveTextContent("already linked to Operating (OPS)");
  });

  it.each([
    ["the connection names no account", { accountIds: ["PA-1", "uuid-1"] }, false],
    ["the connection names it differently", { configuredAccountId: "PA-1", accountIds: ["PA-1", "uuid-1"] }, true]
  ])("recognizes a link saved under the broker's other name when %s", async (_case, names, mayBeRefused) => {
    const { calls } = serve({
      "/api/fund-accounts/brokerage-sync/accounts": [{ ...paper, ...names }],
      [statusPath(FUND_A)]: linked(FUND_A, "uuid-1")
    });
    await open();
    await choose(/PA-1/, /Operating/);
    expect(screen.getByRole("button", { name: "Sync now: Operating (OPS)" })).toBeEnabled();
    expect(screen.queryByText(/If its sync is refused, link again to save it as PA-1/) !== null).toBe(mayBeRefused);
    await choose(/PA-1/, /Reserve/);
    expect(screen.getByRole("group", { name: "Confirm before linking" })).toHaveTextContent("already linked to Operating (OPS)");
    await userEvent.click(screen.getByRole("checkbox"));
    await userEvent.click(screen.getByRole("button", { name: "Link PAPER account and sync" }));
    await waitFor(() => expect(calls(`/api/fund-accounts/${FUND_B}/brokerage-sync/link`)).toHaveLength(1));
    expect(JSON.parse(String(calls(`/api/fund-accounts/${FUND_B}/brokerage-sync/link`)[0][1]?.body))).toMatchObject({ externalAccountId: "PA-1" });
  });

  it.each([
    ["the first sync did not answer", { [runPath]: new TypeError("network") }, "Link PAPER account and sync", "The link is saved, but the first sync did not complete"],
    ["the environment is unknown", { "/api/provider-routing/connections": [] }, "Link account", "Link saved · PAPER"]
  ])("warns about a second link to the same broker account when %s", async (_case, overrides, submit, outcome) => {
    const { calls } = serve(overrides);
    await open();
    await choose(/PA-1/, /Operating/);
    if (submit === "Link account") await userEvent.click(screen.getByRole("checkbox"));
    await userEvent.click(screen.getByRole("button", { name: submit }));
    expect(await screen.findByText(outcome)).toBeVisible();
    await choose(/PA-1/, /Reserve/);
    expect(screen.getByRole("group", { name: "Confirm before linking" })).toHaveTextContent("already linked to Operating (OPS)");
    expect(screen.getByRole("button", { name: submit })).toBeDisabled();
    expect(calls("/api/fund-accounts/brokerage-sync/accounts")).toHaveLength(1);
  });

  it("explains missing visibility and missing permission instead of an empty list", async () => {
    serve({
      "/api/auth/me": { username: "ops", permissionNames: ["ManageDirectLending", "ViewTrades", "ManageOrders"] },
      "/api/fund-accounts/brokerage-sync/accounts": []
    });
    await open();
    expect(await screen.findByText("You cannot see unlinked broker accounts")).toBeVisible();
  });

  it("names the permission a reader lacks without contacting a broker", async () => {
    const { calls } = serve({ "/api/auth/me": { username: "reader", permissionNames: ["ViewTrades"] } });
    await open();
    expect(await screen.findByText(/missing ExecuteTrades or ManageOrders, and AdminMaintenance or ManageDirectLending/)).toBeVisible();
    expect(calls("/api/fund-accounts/brokerage-sync/accounts")).toHaveLength(0);
  });
});

describe("BrokerageSyncNow", () => {
  it("syncs the retained link with an empty body and reports what the feed cannot supply", async () => {
    const { calls } = serve({ [runPath]: { ...synced, cashTransactionsSupported: false, cashTransactionCount: 0 } });
    const onSynced = vi.fn();
    render(<BrokerageSyncNow fundAccountId={FUND_A} accountLabel="Operating" environment="paper" onSynced={onSynced} />);
    await userEvent.click(screen.getByRole("button", { name: "Sync now: Operating" }));
    expect(await screen.findByRole("group", { name: "Sync result" })).toBeVisible();
    expect(fact("Cash transactions")).toHaveTextContent("Not supplied by this broker's activity feed");
    expect(calls(runPath)[0][1]?.body).toBe("{}");
    expect(onSynced).toHaveBeenCalledTimes(1);
  });

  it("does not claim a sync failed when its outcome is unknown", async () => {
    serve({ [runPath]: new TypeError("network") });
    render(<BrokerageSyncNow fundAccountId={FUND_A} accountLabel="Operating" environment={null} />);
    expect(screen.getByText("Environment unknown")).toBeVisible();
    await userEvent.click(screen.getByRole("button", { name: "Sync now: Operating" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The sync outcome is not known");
  });
});
