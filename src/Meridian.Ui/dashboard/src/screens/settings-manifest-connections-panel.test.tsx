import { fireEvent, render, screen, within } from "@testing-library/react";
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
    expect(within(table).queryByText("Desk")).not.toBeInTheDocument();
  });

  it("does not say there are none when the server could not read them", async () => {
    const note = "Connections set up through integration manifests could not be read, so any that exist are missing from this view.";
    render(<ManifestConnectionsPanel load={vi.fn().mockResolvedValue([report({ source: null, notes: [note] })])} />);
    open();
    expect(await screen.findByText("Manifest connections could not be read")).toBeInTheDocument();
    expect(screen.queryByText(/No connection is set up/)).not.toBeInTheDocument();
  });

  it("reports a failed request", async () => {
    render(<ManifestConnectionsPanel load={vi.fn().mockRejectedValue(new Error("nope"))} />);
    open();
    expect(await screen.findByRole("alert")).toHaveTextContent("Manifest connections could not be loaded");
  });
});
