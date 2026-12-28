import { fireEvent, render, screen, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { MemoryRouter } from "react-router-dom";
import { describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import type { AccountingSystemProvider, BankConnectionItem, BrokerageConnectionStatus, ProviderConnectionRow, StatementFetchSchedule } from "@/types";
import type { ProviderConnectionCapabilityReport, ProviderConnectionCapabilityRow, ProviderConnectionEntitlementReport } from "@/types/provider-ownership.types";
import { SettingsYourConnections } from "./settings-your-connections";
import { buildYourConnections, readSource, sourceGaps, type ConnectionSources, type SourceResult } from "./settings-your-connections.view-model";

const NOW = new Date("2026-12-24T12:00:00Z");
const ok = <T,>(value: T): SourceResult<T> => ({ value, failure: null });
const capability = (name: string, state: string, sendsInstructions = false) =>
  ({ capability: name, support: state === "BlockedByConnectionMode" ? "RefusedByConnectionMode" : "DeclaredByAdapter", state, sendsInstructions }) as ProviderConnectionCapabilityRow;

const broker = (overrides: Partial<ProviderConnectionCapabilityReport> = {}) => ({
  connectionId: "alpaca-main", displayName: "Main broker", providerFamilyId: "alpaca", connectionType: "Brokerage", connectionMode: "ReadOnly",
  enabled: true, productionReady: false, externalAccountId: "PA123456789", certification: null, notes: [],
  capabilities: [capability("AccountBalances", "Configured"), capability("AccountPositions", "NotBound"), capability("OrderExecution", "BlockedByConnectionMode", true)],
  ...overrides
}) as ProviderConnectionCapabilityReport;

const entitlement = (reportedAt: Array<string | null>, trading = "NotReported", unmatched = 0) => ({
  connectionId: "alpaca-main",
  accounts: reportedAt.map((at, index) => ({ fundAccountId: `${index}`, reportedAt: at, syncedAt: "2026-12-24T11:00:00Z", freshness: "Current" })),
  unmatchedAccounts: Array.from({ length: unmatched }, (_, index) => ({ fundAccountId: `u${index}`, providerId: "alpaca", externalAccountId: "PA000000001", reason: "Another account" })),
  capabilities: [{ capability: "OrderExecution", entitlement: trading }]
}) as unknown as ProviderConnectionEntitlementReport;

const credential = (providerId: string, overrides: Partial<ProviderConnectionRow> = {}) => ({
  providerId, displayName: providerId, capability: "Data", credentialState: "Verified", verificationState: "Verified",
  affectedWorkflows: ["Historical backfill"], rotationDueAt: null, externalAccountId: null, ...overrides
}) as ProviderConnectionRow;

const bank = (overrides: Partial<BankConnectionItem> = {}): BankConnectionItem => ({
  itemId: "item-1", institutionName: "First Bank", status: "Linked", linkedAt: "2026-01-01T00:00:00Z",
  lastSyncedAt: "2026-12-24T08:00:00Z", consentExpiresAt: null, transactionsSyncIncomplete: false, ...overrides
});

const schedule = (overrides: Partial<StatementFetchSchedule> = {}) => ({
  scheduleId: "s1", sourceInstitution: "Custody Co", externalAccountId: "ACCT-998877", cadenceHours: 24, enabled: true,
  lastRunAtUtc: "2026-12-20T00:00:00Z", lastRunStatus: "Imported run r1: 2 record(s), 0 case(s).", ...overrides
}) as StatementFetchSchedule;

const sources = (overrides: Partial<ConnectionSources> = {}): ConnectionSources => ({
  capabilities: ok([]), entitlements: ok([]), credentials: ok([]), connectionCredentials: new Map(),
  robinhood: ok({ state: "NotConfigured", expiresAt: null } as BrokerageConnectionStatus),
  bankItems: ok([]), bankAccounts: ok([]), accountingSystems: ok([]), accountingImport: ok(null), schedules: ok([]), ...overrides
});
const build = (overrides: Partial<ConnectionSources>) => buildYourConnections(sources(overrides), NOW);

describe("buildYourConnections", () => {
  it("leaves out providers nobody set up and lists saved credentials", () => {
    const rows = build({ credentials: ok([
      credential("yahoo", { credentialState: "NotRequired" }), credential("tiingo", { credentialState: "Missing" }), credential("polygon")
    ]) });
    expect(rows.map(row => [row.name, row.kind, row.status])).toEqual([["polygon", "Market data", "Credentials worked when last checked"]]);
    expect(rows[0].lastGoodSync).toBeNull();
  });

  it("lists a connection once when several reads name it", () => {
    const rows = build({
      capabilities: ok([
        broker(),
        broker({ connectionId: "feed", displayName: "Same broker import", source: "IntegrationManifest", routingConnectionId: "alpaca-main" }),
        broker({ connectionId: "plaid-login", displayName: "Plaid login", providerFamilyId: "plaid", connectionType: "Bank" })
      ]),
      credentials: ok([credential("alpaca", { capability: "DataAndBrokerage" }), credential("plaid"), credential("quickbooks", { capability: "AccountingSystem" })]),
      bankItems: ok([bank()]),
      accountingSystems: ok([
        { providerId: "quickbooks", displayName: "QuickBooks", state: "Available", connection: { hasLocalConfig: true, companyName: null, missingFields: [] } },
        { providerId: "quickbooks-fixture", displayName: "Fixture", state: "Available", connection: null }
      ] as unknown as AccountingSystemProvider[])
    });
    expect(rows.map(row => row.name).sort()).toEqual(["First Bank", "Main broker", "QuickBooks"]);
  });

  it("keeps reading apart from permission to trade, and masks the account", () => {
    const [row] = build({ capabilities: ok([broker()]), entitlements: ok([entitlement(["2026-12-24T10:00:00Z"])]) });
    expect(row.read).toEqual({ can: "Can read account balances, account positions", allowed: "Only account balances" });
    expect(row.trade).toEqual({ can: "Can place orders", allowed: "No, read only" });
    expect(row.accounts).toBe("…6789");
    expect(row.status).toBe("Synced");
  });

  it("never turns an unreported trading permission into a yes", () => {
    const live = broker({ connectionMode: "Live", capabilities: [capability("OrderExecution", "Configured", true)] });
    const allowed = (said: string) => build({ capabilities: ok([live]), entitlements: ok([entitlement([], said)]) })[0].trade.allowed;
    expect(allowed("NotReported")).toBe("Set up for live orders. The broker has not reported whether trading is allowed.");
    expect(allowed("ReportedBlocked")).toContain("reports trading blocked");
  });

  it("does not take a failed attempt or a missing report for a good sync", () => {
    const rows = (accounts: Array<string | null>) => build({ capabilities: ok([broker()]), entitlements: ok([entitlement(accounts)]) })[0];
    expect(rows([null])).toMatchObject({ lastGoodSync: null, status: "Not synced yet" });
    expect(rows(["2026-12-24T10:00:00Z", null])).toMatchObject({ status: "Some accounts not synced", syncNote: "1 of 2 accounts have no good sync" });
    expect(rows(["2026-12-24T10:00:00Z", "2026-12-22T10:00:00Z"]).lastGoodSync).toBe("2026-12-22T10:00:00Z");
    expect(build({ capabilities: ok([broker()]), entitlements: { value: null, failure: "refused" } })[0]).toMatchObject({ lastGoodSync: null, syncNote: "Could not be loaded" });
  });

  it("says a sync is not reported when no account is tied to the connection, never that it did not happen", () => {
    const row = (accounts: Array<string | null>, unmatched: number) =>
      build({ capabilities: ok([broker()]), entitlements: ok([entitlement(accounts, "NotReported", unmatched)]) })[0];
    expect(row([], 0)).toMatchObject({ lastGoodSync: null, status: "Sync not reported", tone: "outline", syncNote: "Not reported. No synced account is tied to this connection" });
    expect(row([], 1)).toMatchObject({ status: "Sync not reported", syncNote: "Not reported. 1 synced account does not match this connection" });
    expect(row([null], 0)).toMatchObject({ status: "Not synced yet", syncNote: "None recorded" });
    expect(row(["2026-12-24T10:00:00Z"], 2)).toMatchObject({ status: "Synced", syncNote: "2 synced accounts do not match this connection" });
  });

  it.each([
    ["2027-01-07T12:00:00Z", "soon", "Access ends soon"],
    ["2027-01-07T12:00:01Z", "ok", "Synced"],
    ["2026-12-24T12:00:00Z", "past", "Access has ended"]
  ])("treats bank consent ending %s as %s", (consentExpiresAt, state, status) => {
    const [row] = build({ bankItems: ok([bank({ consentExpiresAt })]) });
    expect(row.expiry?.state).toBe(state);
    expect(row.status).toBe(status);
    expect(row.renewItemId).toBe(state === "ok" ? undefined : "item-1");
    // The bank form links another bank, which a renewal must not do.
    expect(row.editHref).toBe("/data/providers");
  });

  it("reads a bank status sent as a number", () => {
    expect(build({ bankItems: ok([bank({ status: 1 })]) })[0]).toMatchObject({ status: "The bank needs you to sign in again", renewItemId: "item-1" });
  });

  it.each([
    [{ transactionsSyncIncomplete: true }, "Latest sync not finished"],
    [{ lastSyncedAt: "2026-12-17T11:59:59Z" }, "Last sync is old"],
    [{ lastSyncedAt: "2026-12-17T12:00:00Z" }, "Synced"],
    [{ lastSyncedAt: null, transactionsSyncIncomplete: true }, "Not synced yet"]
  ] as Array<[Partial<BankConnectionItem>, string]>)("reads a bank sync of %o as %s", (state, status) => {
    expect(build({ bankItems: ok([bank(state)]) })[0]).toMatchObject({ status, tone: status === "Synced" ? "success" : "warning" });
  });

  it("says an ended read-only sign-in stops reading, and never that live orders are off", () => {
    const live = broker({ providerFamilyId: "robinhood", connectionMode: "Live",
      capabilities: [capability("AccountBalances", "Configured"), capability("OrderExecution", "Configured", true)] });
    const row = (expiresAt: string, saved: Partial<ProviderConnectionRow> = {}) => build({ connectionCredentials: new Map([[live.connectionId, ok([credential("robinhood", saved)])]]),
      capabilities: ok([live]), entitlements: ok([entitlement(["2026-12-24T10:00:00Z"], "ReportedAllowed")]),
      robinhood: ok({ state: "Connected", expiresAt } as BrokerageConnectionStatus) })[0];
    const ended = row("2026-12-24T11:00:00Z");
    expect(ended).toMatchObject({ status: "Read-only sign-in has ended", tone: "danger", read: { allowed: "No, sign in again first" },
      ifItLapses: "Stops: account, holding and transaction sync. Orders use a separate access token." });
    expect(ended.trade.allowed).toBe("Set up for live orders. The broker reports no block. The read-only sign-in has ended, so this broker status may be out of date.");
    expect(row("2026-12-24T11:00:00Z", { credentialState: "Missing" }).trade.allowed).toContain("Credentials missing.");
    expect(row("2027-06-01T00:00:00Z").trade.allowed).toContain("Set up for live orders");
  });

  it("says a passed rotation date is overdue, not that access ended", () => {
    const [row] = build({ credentials: ok([credential("polygon", { rotationDueAt: "2026-12-01T00:00:00Z" })]) });
    expect(row.status).toBe("Credential rotation overdue");
  });

  it.each([
    [{ credentialState: "Invalid", verificationState: "Failed" }, "Credentials did not work when last checked"],
    [{ credentialState: "Partial" }, "Credentials incomplete"],
    [{ credentialState: "Missing" }, "Credentials missing"]
  ] as Array<[Partial<ProviderConnectionRow>, string]>)("puts credentials that do not work (%o) ahead of an overdue rotation", (state, status) => {
    const overdue = { ...state, rotationDueAt: "2026-12-01T00:00:00Z" };
    const [routed] = build({
      capabilities: ok([broker()]), entitlements: ok([entitlement(["2026-12-24T10:00:00Z"])]),
      connectionCredentials: new Map([["alpaca-main", ok([credential("alpaca", overdue)])]])
    });
    expect(routed).toMatchObject({ status, tone: "danger" });
    if (state.credentialState === "Missing") return; // Never listed from saved credentials alone.
    expect(build({ credentials: ok([credential("polygon", overdue)]) })[0]).toMatchObject({ status, tone: "danger" });
  });

  it("still puts an ended sign-in ahead of failed credentials", () => {
    const [row] = build({
      credentials: ok([credential("robinhood", { capability: "DataAndBrokerage", credentialState: "Invalid" })]),
      robinhood: ok({ state: "Connected", expiresAt: "2026-12-01T00:00:00Z" } as BrokerageConnectionStatus)
    });
    expect(row).toMatchObject({ status: "Read-only sign-in has ended", tone: "danger" });
  });

  it("keeps the last good statement when the latest attempt failed", () => {
    const [row] = build({ schedules: ok([schedule({ lastRunStatus: "Failed: HttpRequestException" })]) });
    expect(row).toMatchObject({ status: "Last attempt failed", lastGoodSync: "2026-12-20T00:00:00Z", accounts: "…8877" });
  });

  const gap = "The period ending 2026-11-30 closed before a settled fetch; review its statement coverage.";
  it.each([
    [gap, null, "Not run yet", "warning"],
    ["2 earlier period(s) closed before a settled fetch; review their statement coverage.", null, "Not run yet", "warning"],
    [`Imported run r1: 2 record(s), 0 case(s). ${gap}`, "2026-12-20T00:00:00Z", "Statement received", "success"],
    ["Waiting: the period ending 2026-11-30 is closed and no open period follows it.", "2026-12-20T00:00:00Z", "Waiting for an open ledger period", "warning"],
    [`Failed: HttpRequestException. Waiting: more than one ledger period starts on 2026-12-01. ${gap}`, "2026-12-20T00:00:00Z", "Last attempt failed", "danger"]
  ])("reads the schedule result %j", (lastRunStatus, lastRunAtUtc, status, tone) => {
    const [row] = build({ schedules: ok([schedule({ lastRunStatus, lastRunAtUtc })]) });
    expect(row).toMatchObject({ status, tone });
    expect(row.syncNote?.includes("An earlier period closed") ?? false).toBe(lastRunStatus.includes("before a settled fetch"));
  });
});

describe("SettingsYourConnections", () => {
  it("names each source that did not load instead of claiming nothing is connected", async () => {
    const schedules = await readSource(async () => { throw new ApiError({ path: "/x", status: 403 }); });
    const bankItems = await readSource(async () => { throw new Error("offline"); });
    const partial = sources({ schedules, bankItems });
    expect(sourceGaps(partial)).toEqual(["Bank connections: could not be loaded", "Scheduled statements: you do not have access"]);

    render(<MemoryRouter><SettingsYourConnections load={async () => partial} now={() => NOW} /></MemoryRouter>);
    expect(await screen.findByText("Bank connections: could not be loaded")).toBeVisible();
    expect(screen.getByText("No connections found in the sources that loaded.")).toBeVisible();
    expect(screen.getByRole("button", { name: "Retry loading your connections" })).toBeEnabled();
  });

  it("filters the overview by the reported problem without another read", async () => {
    const load = vi.fn(async () => sources({ bankItems: ok([
      bank({ consentExpiresAt: "2026-12-20T00:00:00Z" }),
      bank({ itemId: "item-2", institutionName: "Second Bank" })
    ]) }));
    render(<MemoryRouter><SettingsYourConnections load={load} now={() => NOW} /></MemoryRouter>);
    const selector = await screen.findByRole("combobox", { name: "Filter connections by status" });
    const table = screen.getByRole("table", { name: "Your connections" });
    expect(within(table).getByText("Second Bank")).toBeVisible();
    fireEvent.change(selector, { target: { value: "Access has ended" } });
    expect(within(table).queryByText("Second Bank")).not.toBeInTheDocument();
    expect(within(table).getByRole("button", { name: "Sign in to bank again: First Bank" })).toBeEnabled();
    fireEvent.change(selector, { target: { value: "" } });
    expect(within(table).getByText("Second Bank")).toBeVisible();
    expect(load).toHaveBeenCalledTimes(1);
  });

  it("offers to renew a bank whose consent has ended", async () => {
    const lapsed = sources({ bankItems: ok([bank({ consentExpiresAt: "2026-12-20T00:00:00Z" }), bank({ itemId: "item-2", institutionName: "Second Bank" }),
      bank({ itemId: "item-3", institutionName: "Third Bank", status: "RequiresUpdate", transactionsSyncIncomplete: true })]) });
    const { container } = render(<MemoryRouter><SettingsYourConnections load={async () => lapsed} now={() => NOW} /></MemoryRouter>);
    expect(await screen.findByRole("button", { name: "Sign in to bank again: First Bank" })).toBeEnabled();
    // The host marks this one when a sync is refused, with or without a webhook.
    expect(screen.getByRole("button", { name: "Sign in to bank again: Third Bank" })).toBeEnabled();
    expect(screen.queryByRole("button", { name: /Second Bank/ })).not.toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("shows the list with an edit link and a connect choice for each kind", async () => {
    const load = vi.fn(async () => sources({ capabilities: ok([broker()]), entitlements: ok([entitlement(["2026-12-24T10:00:00Z"])]) }));
    const { container } = render(<MemoryRouter><SettingsYourConnections load={load} now={() => NOW} /></MemoryRouter>);
    const table = await screen.findByRole("table", { name: "Your connections" });
    expect(within(table).getByText("Main broker")).toBeVisible();
    expect(within(table).getByRole("link", { name: "Edit: Main broker" })).toHaveAttribute("href", "/settings/providers/alpaca/setup?connectionId=alpaca-main");
    const connect = screen.getByText("+ Connect").closest("details")!;
    connect.open = true;
    fireEvent(connect, new Event("toggle"));
    for (const [name, href] of [["Alpaca", "/settings/providers/alpaca/setup"], ["Link a bank", "/data/providers?setup=bank"],
      ["SnapTrade", "/settings/providers/snaptrade/setup"], ["Charles Schwab", "/settings/providers/schwab/setup"],
      ["IBKR Client Portal", "/settings/providers/ibkr-web/setup"],
      ["Add market data", "/settings/providers/data/setup"], ["QuickBooks Online", "/settings/providers/quickbooks/setup"]]) {
      expect(container.querySelector(`a[href="${href}"]`)).toHaveTextContent(name);
    }
    expect(screen.getByText(/It does not mean the records were reconciled/)).toBeVisible();
    expect((await axe(container)).violations).toEqual([]);
  });
});
