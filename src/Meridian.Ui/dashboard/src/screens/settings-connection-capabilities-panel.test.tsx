import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { ConnectionCapabilitiesPanel } from "./settings-connection-capabilities-panel";
import type { ProviderRoutingConnection } from "@/types";
import type {
  ProviderConnectionCapabilityEntitlement,
  ProviderConnectionCapabilityReport,
  ProviderConnectionCapabilityRow,
  ProviderConnectionEntitlementReport
} from "@/types/provider-ownership.types";

const connection = (id: string): ProviderRoutingConnection =>
  ({ connectionId: id, providerFamilyId: "alpaca", displayName: id, tenantId: "tenant-a", externalAccountId: "PA-1", credentialEnvironment: "paper", enabled: true } as ProviderRoutingConnection);

const row = (overrides: Partial<ProviderConnectionCapabilityRow>): ProviderConnectionCapabilityRow => ({
  capability: "AccountBalances", support: "AssumedFromConnectionType", state: "Configured",
  reason: "One enabled binding sends this capability to the connection.", isAccountCapability: true, sendsInstructions: false,
  enabledBindingCount: 1, accountScopedBindingCount: 1, safetyMode: "NoAutomaticFailover",
  requiresExplicitBinding: true, requiresProductionReady: false, policyIsDefault: true, ...overrides
});

const report = (overrides: Partial<ProviderConnectionCapabilityReport> = {}): ProviderConnectionCapabilityReport => ({
  connectionId: "broker-a", displayName: "Broker A", providerFamilyId: "alpaca", connectionType: "Brokerage", connectionMode: "ReadOnly",
  enabled: true, productionReady: false, externalAccountId: "PA-1", certification: null,
  capabilities: [
    row({ capability: "OrderExecution", support: "RefusedByConnectionMode", state: "BlockedByConnectionMode", sendsInstructions: true,
      requiresProductionReady: true,
      reason: "Connection 'broker-a' is in ReadOnly mode; 'OrderExecution' requires a Paper or Live connection." }),
    row({}),
    row({ capability: "AccountPositions", state: "NotBound", enabledBindingCount: 0, accountScopedBindingCount: 0,
      reason: "No enabled binding sends this capability to the connection, so it is never selected for it." })
  ],
  notes: ["This is Meridian's configuration. It is not evidence of what the institution permits on the account."],
  ...overrides
});

const loadBrokerReports = vi.fn().mockResolvedValue([]);
// Most cases are about configuration alone; the institution's side is not available in them.
const loadEntitlements = vi.fn().mockRejectedValue(new Error("403"));

const entitlement = (overrides: Partial<ProviderConnectionCapabilityEntitlement>): ProviderConnectionCapabilityEntitlement => ({
  capability: "OrderExecution", support: "DeclaredByAdapter", declaredBy: "AlpacaBrokerageGateway implements IBrokerageGateway",
  configurationState: "Configured", sendsInstructions: true, entitlement: "ReportedAllowed",
  entitlementReason: "The institution reported trading and the account not blocked on account 'PA-1' (as of 2026-12-14 09:12 UTC).",
  lastAnsweredAt: null, conflict: false, ...overrides
});

const entitlements = (overrides: Partial<ProviderConnectionEntitlementReport> = {}): ProviderConnectionEntitlementReport => ({
  connectionId: "broker-a", displayName: "Broker A", providerFamilyId: "alpaca", connectionType: "Brokerage", connectionMode: "Paper",
  enabled: true, externalAccountId: "PA-1", generatedAt: "2026-12-14T09:30:00Z", accounts: [], unmatchedAccounts: [],
  capabilities: [entitlement({})], notes: [], ...overrides
});

function open() {
  fireEvent.click(screen.getByText("What this connection is set up to do"));
  // jsdom does not toggle <details> on click; dispatch what the browser would.
  const details = screen.getByText("What this connection is set up to do").closest("details")!;
  details.open = true;
  fireEvent(details, new Event("toggle"));
}

describe("connection capabilities panel", () => {
  it("keeps stale and partial account evidence separate from the order binding", async () => {
    const load = vi.fn().mockResolvedValue([report()]);
    const account = {
      fundAccountId: "fund-a", externalAccountId: "PA-1", syncedAt: "2026-12-14T09:15:00Z",
      reportedAt: "2026-12-14T09:12:00Z", status: null, marginRegime: null, tradingBlocked: null,
      accountBlocked: null, transfersBlocked: null, shortingEnabled: null, optionsApprovedLevel: null,
      optionsTradingLevel: null, restrictions: [], readComplete: false
    };
    const order = { capability: "OrderExecution", declaredBy: "Reader", configurationState: "BlockedByConnectionMode" as const };
    const institution = vi.fn().mockResolvedValue([entitlements({ accounts: [
      { ...account, capabilities: [{ ...order, state: "Declared", reportedFacts: [] }] },
      { ...account, externalAccountId: "PA-2", fundAccountId: "fund-b", tradingBlocked: true,
        reportedAt: "2026-12-12T09:12:00Z", readComplete: true,
        capabilities: [{ ...order, state: "Stale", reportedFacts: ["trading blocked"] }] }
    ] })]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")}
      api={{ load, loadBrokerReports, loadEntitlements: institution }} />);
    open();
    const toggle = await screen.findByLabelText("Account evidence for Order execution");
    fireEvent.click(toggle);
    const details = toggle.closest("details")!;
    expect(details).toHaveTextContent("PA-1 · Declared");
    expect(details).toHaveTextContent("Partial read");
    expect(details).toHaveTextContent("PA-2 · Stale");
    expect(details).toHaveTextContent("trading blocked");
    expect(toggle.closest("tr")).toHaveTextContent("requires a Paper or Live connection");
    expect(within(details).queryByRole("button")).toBeNull();
  });

  it("does not show a manifest connection that carries the selected connection's identifier", async () => {
    const load = vi.fn().mockResolvedValue([report({ displayName: "Imported twin", source: "IntegrationManifest" }), report()]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports, loadEntitlements }} />);
    open();
    expect(await screen.findByRole("table", { name: "Capabilities of Broker A" })).toBeInTheDocument();
  });

  it("does not ask the server until the operator opens it", () => {
    const load = vi.fn().mockResolvedValue([report()]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports, loadEntitlements }} />);

    expect(load).not.toHaveBeenCalled();
  });

  it("shows which paths of the running host use the connection, apart from what is set up", async () => {
    const load = vi.fn().mockResolvedValue([report({ runtime: [
      { path: "AccountSync", state: "ConfiguredNotServed", reason: "This host's one sync adapter for this provider is selected for 'Fund 1'." },
      { path: "OrderRouting", state: "NotConfirmed", reason: "Not known until it connects.", environment: "paper" }] })]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports, loadEntitlements }} />);
    open();

    const table = await screen.findByRole("table", { name: "Where this host uses Broker A" });
    const sync = within(table).getByRole("row", { name: /Account sync/ });
    expect(sync).toHaveTextContent("Not in use");
    expect(sync).toHaveTextContent("selected for 'Fund 1'");
    const orders = within(table).getByRole("row", { name: /Orders/ });
    expect(orders).toHaveTextContent("Not confirmed");
    expect(orders).toHaveTextContent("Environment: paper");
  });

  it("names the import that cannot use an owned connection, and why", async () => {
    const load = vi.fn().mockResolvedValue([report({ runtime: [
      { path: "AccountingImport", state: "ConfiguredNotServed", reason: "Accounting import cannot use a connection that has an owner." }] })]);
    render(<ConnectionCapabilitiesPanel displayName="Xero" connection={connection("broker-a")} api={{ load, loadBrokerReports, loadEntitlements }} />);
    open();

    const row = within(await screen.findByRole("table", { name: "Where this host uses Broker A" })).getByRole("row", { name: /Accounting import/ });
    expect(row).toHaveTextContent("Not in use");
    expect(row).toHaveTextContent("cannot use a connection that has an owner");
  });

  it("reports bank sync and bank transfers separately", async () => {
    const load = vi.fn().mockResolvedValue([report({ runtime: [
      { path: "BankSync", state: "NotConfirmed", reason: "The host's bank sync settings authorize this connection.", environment: "sandbox" },
      { path: "BankTransfer", state: "ConfiguredNotServed", reason: "Bank transfers cannot use a connection that has an owner." }] })]);
    render(<ConnectionCapabilitiesPanel displayName="Plaid" connection={connection("broker-a")} api={{ load, loadBrokerReports, loadEntitlements }} />);
    open();

    const table = await screen.findByRole("table", { name: "Where this host uses Broker A" });
    expect(within(table).getByRole("row", { name: /Bank linking and sync/ })).toHaveTextContent("Not confirmed");
    expect(within(table).getByRole("row", { name: /^Bank transfers/ })).toHaveTextContent("Not in use");
  });

  it("says so when the host does not report the running adapters", async () => {
    const load = vi.fn().mockResolvedValue([report()]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports, loadEntitlements }} />);
    open();

    expect(await screen.findByText("This host does not report whether it is using this connection.")).toBeInTheDocument();
  });

  it("shows each capability with its own status, and the mode block on order execution", async () => {
    const load = vi.fn().mockResolvedValue([report({ connectionId: "other", displayName: "Other" }), report()]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("BROKER-A")} api={{ load, loadBrokerReports, loadEntitlements }} />);
    open();

    const table = await screen.findByRole("table", { name: "Capabilities of Broker A" });
    const orders = within(table).getByRole("row", { name: /Order execution/ });
    expect(orders).toHaveTextContent("Sends instructions to the institution");
    expect(orders).toHaveTextContent("Not routed: connection mode");
    expect(orders).toHaveTextContent("requires a Paper or Live connection");
    expect(orders).toHaveTextContent("Refused by the connection mode");
    expect(orders).toHaveTextContent("Needs a production-ready connection");

    const balances = within(table).getByRole("row", { name: /Account balances/ });
    expect(balances).toHaveTextContent("Set up");
    expect(balances).toHaveTextContent("Assumed from the connection type");
    expect(balances).toHaveTextContent("Not available");
    expect(screen.getByText(/What the institution reported could not be loaded/)).toBeInTheDocument();
    expect(balances).toHaveTextContent("1, all account-specific");
    expect(balances).not.toHaveTextContent("Sends instructions");

    const positions = within(table).getByRole("row", { name: /Account positions/ });
    expect(positions).toHaveTextContent("No binding");
    expect(positions).toHaveTextContent("None");

    const summary = screen.getByLabelText("Alpaca connection summary");
    expect(summary).toHaveTextContent("ReadOnly");
    expect(summary).toHaveTextContent("None retained");
    expect(screen.getByLabelText("Alpaca capability notes")).toHaveTextContent("not evidence of what the institution permits");
  });

  it("states an expired certification as expired", async () => {
    const load = vi.fn().mockResolvedValue([report({
      certification: { status: "Passed", lastRunAt: "2026-11-01T00:00:00Z", expiresAt: "2026-12-01T00:00:00Z", expired: true }
    })]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports, loadEntitlements }} />);
    open();

    await waitFor(() => expect(screen.getByLabelText("Alpaca connection summary")).toHaveTextContent("Passed, expired 2026-12-01"));
  });

  it("says so when the server reports nothing for the selected connection", async () => {
    const load = vi.fn().mockResolvedValue([report({ connectionId: "other" })]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports, loadEntitlements }} />);
    open();

    expect(await screen.findByText("No capability report for this connection")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("reports a failed load as an error and shows no capabilities", async () => {
    const load = vi.fn().mockRejectedValue(new Error("Forbidden"));
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports, loadEntitlements }} />);
    open();

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Capabilities could not be loaded");
    expect(alert).toHaveTextContent("Forbidden");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("drops the previous connection's report when the selection changes", async () => {
    const load = vi.fn().mockResolvedValue([report(), report({ connectionId: "broker-b", displayName: "Broker B", capabilities: [] })]);
    const view = render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports, loadEntitlements }} />);
    open();
    await screen.findByRole("table", { name: "Capabilities of Broker A" });

    view.rerender(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-b")} api={{ load, loadBrokerReports, loadEntitlements }} />);

    expect(await screen.findByText("This connection offers no capability and nothing is bound to it.")).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Capabilities of Broker A" })).not.toBeInTheDocument();
    expect(load).toHaveBeenCalledTimes(2);
  });

  it("asks for a selection when no connection is selected", () => {
    const load = vi.fn();
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={null} api={{ load, loadBrokerReports, loadEntitlements }} />);
    open();

    expect(screen.getByText("Select an owned connection above.")).toBeInTheDocument();
    expect(load).not.toHaveBeenCalled();
  });

  it("names the adapter behind a declared capability and shows what the institution last reported beside it", async () => {
    const load = vi.fn().mockResolvedValue([report({
      connectionMode: "Paper",
      capabilities: [row({ capability: "OrderExecution", support: "DeclaredByAdapter", sendsInstructions: true,
        declaredBy: "AlpacaBrokerageGateway implements IBrokerageGateway" })]
    })]);
    const institution = vi.fn().mockResolvedValue([entitlements({ connectionId: "BROKER-A" })]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")}
      api={{ load, loadBrokerReports, loadEntitlements: institution }} />);
    open();

    const table = await screen.findByRole("table", { name: "Capabilities of Broker A" });
    const orders = within(table).getByRole("row", { name: /Order execution/ });
    expect(orders).toHaveTextContent("Declared by the provider adapter");
    expect(orders).toHaveTextContent("AlpacaBrokerageGateway implements IBrokerageGateway");
    await waitFor(() => expect(orders).toHaveTextContent("Reported not blocked"));
    expect(orders).toHaveTextContent("as of 2026-12-14 09:12 UTC");
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it("raises a conflict when a capability is set up but the institution reports it blocked, without changing its status", async () => {
    const load = vi.fn().mockResolvedValue([report({
      connectionMode: "Paper",
      capabilities: [row({ capability: "OrderExecution", support: "DeclaredByAdapter", sendsInstructions: true })]
    })]);
    const reason = "The institution reported trading blocked on account 'PA-1' (trading blocked, as of 2026-12-14 09:12 UTC).";
    const institution = vi.fn().mockResolvedValue([entitlements({
      capabilities: [entitlement({ entitlement: "ReportedBlocked", entitlementReason: reason, conflict: true })]
    })]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")}
      api={{ load, loadBrokerReports, loadEntitlements: institution }} />);
    open();

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Order execution is set up here, but the institution reports it blocked");
    expect(alert).toHaveTextContent(reason);
    expect(alert).toHaveTextContent("The configuration is unchanged");
    const orders = within(screen.getByRole("table", { name: "Capabilities of Broker A" })).getByRole("row", { name: /Order execution/ });
    expect(orders).toHaveTextContent("Set up");
    expect(orders).toHaveTextContent("Reported blocked");
  });

  it("marks an allowed verdict that rests on a stale report as what the institution last said", async () => {
    const load = vi.fn().mockResolvedValue([report({
      capabilities: [row({ capability: "OrderExecution", support: "DeclaredByAdapter", sendsInstructions: true })]
    })]);
    const institution = vi.fn().mockResolvedValue([entitlements({
      capabilities: [entitlement({ entitlement: "ReportedAllowed", staleEvidence: true })]
    })]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")}
      api={{ load, loadBrokerReports, loadEntitlements: institution }} />);
    open();

    const orders = within(await screen.findByRole("table", { name: "Capabilities of Broker A" })).getByRole("row", { name: /Order execution/ });
    await waitFor(() => expect(orders).toHaveTextContent("Reported not blocked"));
    expect(orders).toHaveTextContent("Stale: last said, not current");
  });

  it("says when the broker reported margin, and that a provider which does not read it does not offer it", async () => {
    const load = vi.fn().mockResolvedValue([report({
      capabilities: [
        row({ capability: "MarginRequirements", support: "DeclaredByAdapter", state: "ReportedOnly", enabledBindingCount: 0, accountScopedBindingCount: 0 }),
        row({ capability: "SettlementStatus", support: "NotSupported", state: "NotOffered", enabledBindingCount: 0, accountScopedBindingCount: 0 })
      ]
    })]);
    const institution = vi.fn().mockResolvedValue([entitlements({
      capabilities: [
        entitlement({ capability: "MarginRequirements", entitlement: "Reported", lastAnsweredAt: "2026-12-14T04:12:30-05:00", entitlementReason: "The institution reported maintenance margin." }),
        entitlement({ capability: "SettlementStatus", support: "NotSupported", entitlement: "NotOffered", entitlementReason: "This connection does not read it." })
      ]
    })]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")}
      api={{ load, loadBrokerReports, loadEntitlements: institution }} />);
    open();

    const table = within(await screen.findByRole("table", { name: "Capabilities of Broker A" }));
    const margin = table.getByRole("row", { name: /Margin requirements/ });
    await waitFor(() => expect(margin).toHaveTextContent("Reported by broker at 2026-12-14 09:12 UTC"));
    expect(margin).toHaveTextContent("Reported only");
    const settlement = table.getByRole("row", { name: /Settlement status/ });
    expect(within(settlement).getAllByText("Not offered")).toHaveLength(3);
  });

  it("says when the vendor last refused history that is set up here, apart from a broker block", async () => {
    const reason = "The last request for daily bars was refused at 2026-12-14 09:12 UTC: the vendor said the plan does not include it.";
    const load = vi.fn().mockResolvedValue([report({ capabilities: [row({ capability: "HistoricalBars" })] })]);
    const institution = vi.fn().mockResolvedValue([entitlements({
      capabilities: [entitlement({ capability: "HistoricalBars", entitlement: "VendorRefused", entitlementReason: reason, conflict: true })]
    })]);
    render(<ConnectionCapabilitiesPanel displayName="Tiingo" connection={connection("broker-a")}
      api={{ load, loadBrokerReports, loadEntitlements: institution }} />);
    open();

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Historical bars is set up here, but the vendor last refused it");
    expect(alert).toHaveTextContent("Check the plan and the key with the vendor.");
    expect(alert).not.toHaveTextContent("institution");
    expect(screen.getByText("Vendor last refused")).toBeInTheDocument();
  });

  it("shows an unreported permission as not reported, never as allowed", async () => {
    const load = vi.fn().mockResolvedValue([report({
      capabilities: [row({ capability: "OrderExecution", support: "DeclaredByAdapter", sendsInstructions: true })]
    })]);
    const institution = vi.fn().mockResolvedValue([entitlements({
      capabilities: [entitlement({ entitlement: "NotReported",
        entitlementReason: "The institution did not report whether trading is blocked on account 'U-100' (neither the trading block nor the account block was reported, as of 2026-12-14 09:12 UTC)." })],
      unmatchedAccounts: [{ fundAccountId: "f-9", providerId: "alpaca", externalAccountId: "PA-9",
        reason: "The linked account is 'PA-9', but this connection is configured for account 'PA-1'." }]
    })]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")}
      api={{ load, loadBrokerReports, loadEntitlements: institution }} />);
    open();

    const orders = within(await screen.findByRole("table", { name: "Capabilities of Broker A" })).getByRole("row", { name: /Order execution/ });
    await waitFor(() => expect(orders).toHaveTextContent("Not reported"));
    expect(orders).not.toHaveTextContent("Reported not blocked");
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(screen.getByText("The linked account is 'PA-9', but this connection is configured for account 'PA-1'.")).toBeInTheDocument();
  });
});
