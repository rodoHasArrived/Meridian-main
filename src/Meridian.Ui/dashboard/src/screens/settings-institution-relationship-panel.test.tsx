import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { InstitutionRelationshipPanel } from "./settings-institution-relationship-panel";
import type { ProviderRoutingConnection } from "@/types";
import type { ProviderInstitutionConnection, ProviderInstitutionRelationship } from "@/types/provider-ownership.types";

const connection = (id: string, institutionId: string | null = "Prime Broker"): ProviderRoutingConnection =>
  ({ connectionId: id, providerFamilyId: "ibkr", displayName: id, tenantId: "tenant-a", externalAccountId: "U-100",
    credentialEnvironment: "live", enabled: true, institutionId } as ProviderRoutingConnection);

const member = (overrides: Partial<ProviderInstitutionConnection>): ProviderInstitutionConnection => ({
  connectionId: "gateway", displayName: "Gateway", providerFamilyId: "ibkr", connectionType: "Brokerage", connectionMode: "ReadOnly",
  enabled: true, productionReady: true, externalAccountId: "U-100", credentialEnvironment: "live", statedInstitution: "Prime Broker", ...overrides
});

const stated = (overrides: Partial<ProviderInstitutionRelationship> = {}): ProviderInstitutionRelationship => ({
  institutionKey: "PRIME BROKER", institutionLabel: "Prime Broker", institutionStated: true, labelVariants: ["Prime Broker"],
  connections: [
    member({}),
    member({ connectionId: "statements", displayName: "Statements", providerFamilyId: "ib-flex" }),
    member({ connectionId: "second", displayName: "Second account", externalAccountId: "U-200" })
  ],
  externalAccounts: [
    { externalAccountId: "U-100", credentialEnvironment: "live", connectionIds: ["gateway", "statements"] },
    { externalAccountId: "U-200", credentialEnvironment: "live", connectionIds: ["second"] }
  ],
  capabilities: [
    { capability: "OrderExecution", isAccountCapability: true, sendsInstructions: true, sources: [
      { connectionId: "gateway", externalAccountId: "U-100", support: "RefusedByConnectionMode", state: "BlockedByConnectionMode" }] },
    { capability: "ReconciliationFeed", isAccountCapability: false, sendsInstructions: false, sources: [
      { connectionId: "gateway", externalAccountId: "U-100", support: "AssumedFromConnectionType", state: "Configured" },
      { connectionId: "statements", externalAccountId: "U-100", support: "AssumedFromConnectionType", state: "NotBound" }] }
  ],
  backups: [
    { bindingId: "feed", capability: "ReconciliationFeed", primaryConnectionId: "gateway", backupConnectionId: "statements",
      safetyMode: "SameInstitutionOnly", outcome: "Eligible", wouldBeUsed: true,
      reason: "Backup connection 'statements' reaches the same account at 'Prime Broker' in the same environment." },
    { bindingId: "feed", capability: "ReconciliationFeed", primaryConnectionId: "gateway", backupConnectionId: "second",
      safetyMode: "SameInstitutionOnly", outcome: "DifferentExternalAccount", wouldBeUsed: false,
      reason: "Backup connection 'second' names a different external account than 'gateway'." }
  ],
  retiredConnectionCount: 1,
  observations: ["Account 'U-100' is reached through 2 connections (gateway, statements). It is one account, not 2."],
  notes: ["This is Meridian's configuration, grouped by the institution stated on each connection."],
  ...overrides
});

const unstated = (): ProviderInstitutionRelationship => stated({
  institutionKey: null, institutionLabel: "Institution not stated", institutionStated: false, labelVariants: [],
  connections: [member({ connectionId: "loose", displayName: "Loose", statedInstitution: null }), member({ connectionId: "other-loose", displayName: "Other loose", statedInstitution: null })],
  externalAccounts: [], capabilities: [], observations: [],
  backups: [
    { bindingId: "feed", capability: "ReconciliationFeed", primaryConnectionId: "loose", backupConnectionId: "other-loose",
      safetyMode: "SameInstitutionOnly", outcome: "PrimaryInstitutionNotStated", wouldBeUsed: false,
      reason: "Connection 'loose' does not state its institution, so no backup can be shown to be the same institution." },
    { bindingId: "other-feed", capability: "ReconciliationFeed", primaryConnectionId: "other-loose", backupConnectionId: "loose",
      safetyMode: "SameInstitutionOnly", outcome: "PrimaryInstitutionNotStated", wouldBeUsed: false, reason: "Not this connection's." }
  ],
  notes: ["These connections state no institution."]
});

const title = "Institution and related connections";

function open() {
  // jsdom does not toggle <details> on click; dispatch what the browser would.
  const details = screen.getByText(title).closest("details")!;
  details.open = true;
  fireEvent(details, new Event("toggle"));
}

describe("institution relationship panel", () => {
  it("does not ask the server until the operator opens it", () => {
    const load = vi.fn().mockResolvedValue([stated()]);
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("gateway")} api={{ load }} />);

    expect(load).not.toHaveBeenCalled();
  });

  it("shows beside each connection whether the running host uses it", async () => {
    const load = vi.fn().mockResolvedValue([stated({ connections: [
      member({ runtime: [{ path: "AccountSync", state: "Serving", reason: "Connected to its account." }] }),
      member({ connectionId: "second", displayName: "Second account", runtime: [
        { path: "AccountSync", state: "ConfiguredNotServed", reason: "Selected for 'Gateway'." }] }),
      member({ connectionId: "old", displayName: "Older host" })] })]);
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("gateway")} api={{ load }} />);
    open();

    const table = await screen.findByRole("table", { name: "Connections at Prime Broker" });
    expect(within(table).getByRole("row", { name: /Gateway/ })).toHaveTextContent("Account sync: In use");
    expect(within(table).getByRole("row", { name: /Second account/ })).toHaveTextContent("Account sync: Not in use");
    expect(within(table).getByRole("row", { name: /Older host/ })).toHaveTextContent("Not reported");
  });

  it("lists a linked manifest connection under its own name when it shares the routed connection's identifier", async () => {
    const bank = member({ connectionId: "gateway", displayName: "First Bank", providerFamilyId: "first-bank", connectionType: "NotStated",
      connectionMode: "NotStated", productionReady: false, externalAccountId: null, credentialEnvironment: null, statedInstitution: null,
      source: "IntegrationManifest", routingConnectionId: "gateway" });
    const load = vi.fn().mockResolvedValue([stated({ connections: [bank, member({})], capabilities: [
      { capability: "AccountBalances", isAccountCapability: true, sendsInstructions: false, sources: [
        { connectionId: "gateway", externalAccountId: "U-100", support: "AssumedFromConnectionType", state: "Configured" },
        { connectionId: "gateway", externalAccountId: null, support: "DeclaredByManifest", state: "NotRouted", source: "IntegrationManifest" }] }] })]);
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("gateway")} api={{ load }} />);
    open();

    expect(await screen.findByLabelText("Interactive Brokers institution summary")).toHaveTextContent("Connections here2");
    const table = screen.getByRole("table", { name: "Connections at Prime Broker" });
    const row = within(table).getByRole("row", { name: "First Bank" });
    expect(row).toHaveTextContent("Set up through an integration manifest");
    expect(row).toHaveTextContent("Import active");
    expect(row).not.toHaveTextContent("Selected above");
    expect(within(table).getByRole("row", { name: "Gateway" })).toHaveTextContent("Selected above");
    const sources = within(screen.getByRole("table", { name: "Capabilities at Prime Broker" })).getAllByRole("listitem");
    expect(sources.map(source => source.textContent?.split(":")[0])).toEqual(["Gateway", "First Bank"]);
    // The routed connection's label is the one being edited, not the manifest connection's.
    expect(screen.getByRole("textbox", { name: "Interactive Brokers institution" })).toHaveValue("Prime Broker");
  });

  it("shows the selected connection's institution, counting a shared account once", async () => {
    const load = vi.fn().mockResolvedValue([unstated(), stated()]);
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("GATEWAY")} api={{ load }} />);
    open();

    const summary = await screen.findByLabelText("Interactive Brokers institution summary");
    expect(summary).toHaveTextContent("InstitutionPrime Broker");
    expect(summary).toHaveTextContent("Connections here3");
    expect(summary).toHaveTextContent("Accounts reached2");
    expect(summary).toHaveTextContent("Retired connections1");
    const connections = screen.getByRole("table", { name: "Connections at Prime Broker" });
    expect(within(connections).getByRole("row", { name: "Gateway" })).toHaveTextContent("Selected above");
    expect(within(connections).getByRole("row", { name: "Statements" })).not.toHaveTextContent("Selected above");
    const accounts = screen.getByRole("table", { name: "Accounts at Prime Broker" });
    expect(within(accounts).getByRole("row", { name: "U-100 · live" })).toHaveTextContent("gateway, statements");
    expect(screen.getByLabelText("Interactive Brokers institution observations")).toHaveTextContent("It is one account, not 2.");
  });

  it("shows which connection provides each capability and marks the one that sends instructions", async () => {
    const load = vi.fn().mockResolvedValue([stated()]);
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("gateway")} api={{ load }} />);
    open();

    const table = await screen.findByRole("table", { name: "Capabilities at Prime Broker" });
    const orders = within(table).getByRole("row", { name: "Order execution" });
    expect(orders).toHaveTextContent("Sends instructions to the institution");
    expect(orders).toHaveTextContent("Gateway: Not routed: connection mode");
    const feed = within(table).getByRole("row", { name: "Reconciliation feed" });
    expect(feed).toHaveTextContent("Gateway: Set up");
    expect(feed).toHaveTextContent("Statements: No binding");
    expect(feed).not.toHaveTextContent("Sends instructions");
  });

  it("says which backup would be used and why another would not", async () => {
    const load = vi.fn().mockResolvedValue([stated()]);
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("gateway")} api={{ load }} />);
    open();

    const table = await screen.findByRole("table", { name: "Backups for Prime Broker" });
    const eligible = within(table).getByRole("row", { name: "Reconciliation feed: Statements" });
    expect(eligible).toHaveTextContent("Used when the primary is unreachable");
    const refused = within(table).getByRole("row", { name: "Reconciliation feed: Second account" });
    expect(refused).toHaveTextContent("Not used: a different account");
    expect(refused).toHaveTextContent("names a different external account");
  });

  it("does not present connections that state no institution as a group", async () => {
    const load = vi.fn().mockResolvedValue([stated(), unstated()]);
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("loose", null)} api={{ load }} />);
    open();

    const summary = await screen.findByLabelText("Interactive Brokers institution summary");
    expect(summary).toHaveTextContent("InstitutionNot stated");
    expect(summary).toHaveTextContent("Connections hereNot grouped");
    const connections = screen.getByRole("table", { name: "Interactive Brokers connection without an institution" });
    expect(within(connections).getAllByRole("row")).toHaveLength(2);
    expect(within(connections).queryByRole("row", { name: "Other loose" })).toBeNull();
    expect(screen.queryByRole("table", { name: /^Accounts at/ })).toBeNull();
    expect(screen.queryByRole("table", { name: /^Capabilities at/ })).toBeNull();
    const backups = screen.getByRole("table", { name: "Backups for loose" });
    expect(within(backups).getAllByRole("row")).toHaveLength(2);
    expect(backups).toHaveTextContent("Not used: the primary states no institution");
    expect(backups).not.toHaveTextContent("Not this connection's.");
    expect(screen.getByLabelText("Interactive Brokers institution")).toHaveValue("");
  });

  it("saves only the institution label, then reloads the view and the owning screen", async () => {
    const load = vi.fn().mockResolvedValueOnce([unstated()]).mockResolvedValue([stated({ connections: [member({ connectionId: "loose", displayName: "Loose" })] })]);
    const save = vi.fn().mockResolvedValue({ ...connection("loose"), institutionId: "Prime Broker" });
    const onChanged = vi.fn();
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("loose", null)} onChanged={onChanged} api={{ load, save }} />);
    open();
    const field = await screen.findByLabelText("Interactive Brokers institution");
    expect(screen.getByRole("button", { name: "Clear institution" })).toBeDisabled();

    fireEvent.change(field, { target: { value: "  Prime Broker " } });
    fireEvent.click(screen.getByRole("button", { name: "Save institution" }));

    await waitFor(() => expect(save).toHaveBeenCalledWith("loose", { institutionId: "Prime Broker" }));
    expect(await screen.findByLabelText("Interactive Brokers institution status"))
      .toHaveTextContent("Institution saved as Prime Broker. Nothing else on the connection changed.");
    await waitFor(() => expect(load).toHaveBeenCalledTimes(2));
    expect(onChanged).toHaveBeenCalledTimes(1);
    expect(await screen.findByRole("table", { name: "Connections at Prime Broker" })).toBeInTheDocument();
  });

  it("sends null to clear the label and explains the consequence", async () => {
    const load = vi.fn().mockResolvedValue([stated()]);
    const save = vi.fn().mockResolvedValue({ ...connection("gateway"), institutionId: null });
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("gateway")} api={{ load, save }} />);
    open();
    const field = await screen.findByLabelText("Interactive Brokers institution");
    expect(field).toHaveValue("Prime Broker");

    fireEvent.change(field, { target: { value: "   " } });
    fireEvent.click(screen.getByRole("button", { name: "Clear institution" }));

    await waitFor(() => expect(save).toHaveBeenCalledWith("gateway", { institutionId: null }));
    expect(await screen.findByLabelText("Interactive Brokers institution status")).toHaveTextContent("can no longer be a same-institution backup");
  });

  it("lets a connection adopt the group's spelling when its own differs only in case", async () => {
    const load = vi.fn().mockResolvedValue([stated({ connections: [member({ statedInstitution: "prime broker" })] })]);
    const save = vi.fn().mockResolvedValue({ ...connection("gateway"), institutionId: "Prime Broker" });
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("gateway")} api={{ load, save }} />);
    open();
    const field = await screen.findByLabelText("Interactive Brokers institution");
    expect(field).toHaveValue("prime broker");

    fireEvent.change(field, { target: { value: "Prime Broker" } });
    fireEvent.click(screen.getByRole("button", { name: "Save institution" }));

    await waitFor(() => expect(save).toHaveBeenCalledWith("gateway", { institutionId: "Prime Broker" }));
  });

  it("reports a refused save and keeps the retained view", async () => {
    const load = vi.fn().mockResolvedValue([stated()]);
    const save = vi.fn().mockRejectedValue(new Error("403"));
    const onChanged = vi.fn();
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("gateway")} onChanged={onChanged} api={{ load, save }} />);
    open();
    fireEvent.change(await screen.findByLabelText("Interactive Brokers institution"), { target: { value: "Other" } });
    fireEvent.click(screen.getByRole("button", { name: "Save institution" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Institution not saved");
    expect(load).toHaveBeenCalledTimes(1);
    expect(onChanged).not.toHaveBeenCalled();
    expect(screen.getByRole("table", { name: "Connections at Prime Broker" })).toBeInTheDocument();
  });

  it("refuses an answer for another connection", async () => {
    const load = vi.fn().mockResolvedValue([stated()]);
    const save = vi.fn().mockResolvedValue({ ...connection("someone-else"), institutionId: "Other" });
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("gateway")} api={{ load, save }} />);
    open();
    fireEvent.change(await screen.findByLabelText("Interactive Brokers institution"), { target: { value: "Other" } });
    fireEvent.click(screen.getByRole("button", { name: "Save institution" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Institution not saved");
  });

  it("says so when the server does not report the connection, and when the read fails", async () => {
    const missing = vi.fn().mockResolvedValue([stated()]);
    const { unmount } = render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("retired")} api={{ load: missing }} />);
    open();
    expect(await screen.findByText("This connection is not in the institution view")).toBeInTheDocument();
    unmount();

    const failing = vi.fn().mockRejectedValue(new Error("500"));
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={connection("gateway")} api={{ load: failing }} />);
    open();
    expect(await screen.findByRole("alert")).toHaveTextContent("The institution view could not be loaded");
  });

  it("asks for a selection before loading anything", () => {
    const load = vi.fn();
    render(<InstitutionRelationshipPanel displayName="Interactive Brokers" connection={null} api={{ load }} />);
    open();

    expect(screen.getByText("Select an owned connection above.")).toBeInTheDocument();
    expect(load).not.toHaveBeenCalled();
  });
});
