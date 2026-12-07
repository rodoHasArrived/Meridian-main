import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { ConnectionCapabilitiesPanel } from "./settings-connection-capabilities-panel";
import type { ProviderRoutingConnection } from "@/types";
import type { ProviderConnectionCapabilityReport, ProviderConnectionCapabilityRow } from "@/types/provider-ownership.types";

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

function open() {
  fireEvent.click(screen.getByText("What this connection is set up to do"));
  // jsdom does not toggle <details> on click; dispatch what the browser would.
  const details = screen.getByText("What this connection is set up to do").closest("details")!;
  details.open = true;
  fireEvent(details, new Event("toggle"));
}

describe("connection capabilities panel", () => {
  it("does not ask the server until the operator opens it", () => {
    const load = vi.fn().mockResolvedValue([report()]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports }} />);

    expect(load).not.toHaveBeenCalled();
  });

  it("shows each capability with its own status, and the mode block on order execution", async () => {
    const load = vi.fn().mockResolvedValue([report({ connectionId: "other", displayName: "Other" }), report()]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("BROKER-A")} api={{ load, loadBrokerReports }} />);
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
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports }} />);
    open();

    await waitFor(() => expect(screen.getByLabelText("Alpaca connection summary")).toHaveTextContent("Passed, expired 2026-12-01"));
  });

  it("says so when the server reports nothing for the selected connection", async () => {
    const load = vi.fn().mockResolvedValue([report({ connectionId: "other" })]);
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports }} />);
    open();

    expect(await screen.findByText("No capability report for this connection")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("reports a failed load as an error and shows no capabilities", async () => {
    const load = vi.fn().mockRejectedValue(new Error("Forbidden"));
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports }} />);
    open();

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Capabilities could not be loaded");
    expect(alert).toHaveTextContent("Forbidden");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("drops the previous connection's report when the selection changes", async () => {
    const load = vi.fn().mockResolvedValue([report(), report({ connectionId: "broker-b", displayName: "Broker B", capabilities: [] })]);
    const view = render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-a")} api={{ load, loadBrokerReports }} />);
    open();
    await screen.findByRole("table", { name: "Capabilities of Broker A" });

    view.rerender(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={connection("broker-b")} api={{ load, loadBrokerReports }} />);

    expect(await screen.findByText("This connection offers no capability and nothing is bound to it.")).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Capabilities of Broker A" })).not.toBeInTheDocument();
    expect(load).toHaveBeenCalledTimes(2);
  });

  it("asks for a selection when no connection is selected", () => {
    const load = vi.fn();
    render(<ConnectionCapabilitiesPanel displayName="Alpaca" connection={null} api={{ load, loadBrokerReports }} />);
    open();

    expect(screen.getByText("Select an owned connection above.")).toBeInTheDocument();
    expect(load).not.toHaveBeenCalled();
  });
});
