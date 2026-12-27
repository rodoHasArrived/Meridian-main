import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { ManifestConnectionsPanel } from "./settings-manifest-connections-panel";
import type { ProviderConnectionCapabilityReport } from "@/types/provider-ownership.types";

const report = (overrides: Partial<ProviderConnectionCapabilityReport>): ProviderConnectionCapabilityReport => ({
  connectionId: "bank", displayName: "First Bank", providerFamilyId: "first-bank", connectionType: "NotStated", connectionMode: "NotStated",
  enabled: true, productionReady: false, externalAccountId: null, certification: null, source: "IntegrationManifest",
  capabilities: [{ capability: "AccountBalances", support: "DeclaredByManifest", state: "NotRouted", reason: "", isAccountCapability: true,
    sendsInstructions: false, enabledBindingCount: 0, accountScopedBindingCount: 0, safetyMode: "NoAutomaticFailover",
    requiresExplicitBinding: true, requiresProductionReady: false, policyIsDefault: true }],
  notes: ["Provider routing never selects it."], ...overrides
});

function open() {
  const details = screen.getByText("Connections set up through an integration manifest").closest("details")!;
  details.open = true;
  fireEvent(details, new Event("toggle"));
}

describe("ManifestConnectionsPanel", () => {
  it("loads only when opened and lists manifest connections, not routed ones", async () => {
    const load = vi.fn().mockResolvedValue([report({}), report({ connectionId: "desk", displayName: "Desk", source: null })]);
    render(<ManifestConnectionsPanel load={load} />);
    expect(load).not.toHaveBeenCalled();
    open();
    const table = await screen.findByRole("table", { name: "Connections set up through an integration manifest" });
    expect(within(table).getByText("First Bank")).toBeInTheDocument();
    expect(within(table).getByText("Account balances")).toBeInTheDocument();
    expect(within(table).queryByRole("rowheader", { name: "Desk" })).not.toBeInTheDocument();
  });

  it("does not say there are none when the server could not read them", async () => {
    const note = "Connections set up through integration manifests could not be read, so any that exist are missing from this view.";
    render(<ManifestConnectionsPanel load={vi.fn().mockResolvedValue([report({ source: null, notes: [note] })])} />);
    open();
    expect(await screen.findByText("Manifest connections could not be read")).toBeInTheDocument();
    expect(screen.queryByText(/No connection is set up/)).not.toBeInTheDocument();
  });

  it("links to a routed connection, removes the link, and reports a refusal", async () => {
    const desk = report({ connectionId: "desk", displayName: "Desk", source: null });
    const load = vi.fn().mockResolvedValueOnce([report({}), desk]).mockResolvedValue([report({ routingConnectionId: "desk" }), desk]);
    const saveLink = vi.fn().mockResolvedValue({});
    render(<ManifestConnectionsPanel load={load} saveLink={saveLink} />);
    open();
    const select = await screen.findByRole("combobox", { name: "Connection linked to First Bank" });
    fireEvent.change(select, { target: { value: "desk" } });
    expect(saveLink).toHaveBeenCalledWith("bank", { routingConnectionId: "desk" });
    await waitFor(() => expect(select).toHaveValue("desk"));
    expect(screen.getByText("First Bank linked.")).toBeInTheDocument();

    saveLink.mockRejectedValueOnce(new Error("refused"));
    await waitFor(() => expect(select).toBeEnabled());
    fireEvent.change(select, { target: { value: "" } });
    expect(saveLink).toHaveBeenLastCalledWith("bank", { routingConnectionId: null });
    expect(await screen.findByRole("alert")).toHaveTextContent("Link not saved");
    expect(select).toHaveValue("desk");
  });

  it("can remove a link whose routed connection is gone", async () => {
    const saveLink = vi.fn().mockResolvedValue({});
    const load = vi.fn().mockResolvedValueOnce([report({ linkTargetUnavailable: true })]).mockResolvedValue([report({})]);
    render(<ManifestConnectionsPanel load={load} saveLink={saveLink} />);
    open();
    const select = await screen.findByRole("combobox", { name: "Connection linked to First Bank" });
    expect(select).toHaveDisplayValue("Linked connection no longer available");
    fireEvent.change(select, { target: { value: "" } });
    expect(saveLink).toHaveBeenCalledWith("bank", { routingConnectionId: null });
    await waitFor(() => expect(select).toHaveDisplayValue("Not linked"));
    expect(screen.queryByRole("option", { name: "Linked connection no longer available" })).not.toBeInTheDocument();
  });

  it("reports a failed request", async () => {
    render(<ManifestConnectionsPanel load={vi.fn().mockRejectedValue(new Error("nope"))} />);
    open();
    expect(await screen.findByRole("alert")).toHaveTextContent("Manifest connections could not be loaded");
  });
});
