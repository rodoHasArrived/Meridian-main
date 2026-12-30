import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import * as ownershipApi from "@/lib/api/provider-ownership.api";
import { ProviderOwnershipPanel } from "./settings-provider-ownership-panel";
import type { ProviderRoutingConnection } from "@/types";

const owned = (id: string): ProviderRoutingConnection =>
  ({ connectionId: id, providerFamilyId: "alpaca", displayName: id, tenantId: "tenant-a", externalAccountId: `account-${id}`, credentialEnvironment: "paper", enabled: true } as ProviderRoutingConnection);

function status(generation: string | null) {
  return {
    providerId: "alpaca", displayName: "Alpaca", credentialState: "Configured", credentialSource: "LocalEncryptedStore",
    verificationState: "NotVerified", missingFields: [], presentFields: ["KeyId"],
    auditMetadata: generation ? { credentialGeneration: generation } : {}
  };
}

describe("provider ownership panel", () => {
  it.each([
    ["snaptrade", "live", "SnapTrade investment account UUID"],
    ["schwab", "live", "Schwab account number"],
    ["ibkr-web", "gateway", "Assigned IBKR account ID"]
  ])("creates %s for comparison without offering a host binding", async (providerId, environment, identity) => {
    const create = vi.fn().mockResolvedValue({ connectionId: "compare" });
    render(<ProviderOwnershipPanel providerId={providerId} displayName="Broker" connection={null} api={{ create }} />);
    fireEvent.click(screen.getByText("Add a read-only account"));
    expect(screen.getByText(identity)).toBeVisible();
    expect(screen.getByLabelText("Broker new connection environment")).toHaveValue(environment);
    expect(screen.getByLabelText("Broker new connection environment")).toHaveAttribute("readonly");
    expect(screen.queryByLabelText("Broker new connection use")).not.toBeInTheDocument();
    expect(screen.queryByText("Bind as host runtime credential")).not.toBeInTheDocument();
    expect(screen.queryByText("Preview migration")).not.toBeInTheDocument();
    for (const [field, value] of [["id", "compare"], ["display name", "Savings"], ["account", "identifier"]]) {
      fireEvent.change(screen.getByLabelText(`Broker new connection ${field}`), { target: { value } });
    }
    fireEvent.click(screen.getByRole("button", { name: "Create owned connection" }));
    await screen.findByText(/Owned connection compare created/);
    expect(create).toHaveBeenCalledWith({
      connection: { connectionId: "compare", providerFamilyId: providerId, displayName: "Savings", externalAccountId: "identifier", connectionType: "Brokerage" },
      environment
    });
  });

  it("previews, migrates with the previewed generation, then rolls back the same receipt", async () => {
    const preview = vi.fn().mockResolvedValue(status("gen-1"));
    const migrate = vi.fn().mockImplementation(async (_connectionId: string, request: { migrationId: string }) => ({
      migrationId: request.migrationId, providerId: "alpaca",
      scope: { tenantId: "tenant-a", connectionId: "paper-a", externalAccountId: "account-paper-a", environment: "paper" },
      credentialGeneration: "gen-1", actor: "operator-a", migratedAt: "2026-10-31T00:00:00Z", rolledBack: false
    }));
    const rollback = vi.fn().mockImplementation(async (_connectionId: string, request: { migrationId: string }) => ({
      migrationId: request.migrationId, providerId: "alpaca",
      scope: { tenantId: "tenant-a", connectionId: "paper-a", externalAccountId: "account-paper-a", environment: "paper" },
      credentialGeneration: "gen-1", actor: "operator-a", migratedAt: "2026-10-31T00:00:00Z", rolledBack: true, rolledBackBy: "operator-a"
    }));
    render(<ProviderOwnershipPanel providerId="alpaca" displayName="Alpaca" connection={owned("paper-a")} api={{ preview, migrate, rollback }} />);

    const migrateButton = screen.getByRole("button", { name: "Migrate to this connection" });
    expect(migrateButton).toBeDisabled();
    expect(screen.getByLabelText("Alpaca ownership connection")).toHaveTextContent("paper-a · account-paper-a · paper");

    fireEvent.click(screen.getByRole("button", { name: "Preview migration" }));
    await waitFor(() => expect(preview).toHaveBeenCalledWith("paper-a", "alpaca"));
    await screen.findByText(/generation gen-1 can be migrated/);
    expect(migrateButton).toBeEnabled();

    fireEvent.click(migrateButton);
    await screen.findByText(/retained by operator-a at generation gen-1/);
    expect(migrate).toHaveBeenCalledTimes(1);
    const [connectionId, request] = migrate.mock.calls[0];
    expect(connectionId).toBe("paper-a");
    expect(request).toMatchObject({ providerId: "alpaca", expectedGeneration: "gen-1" });
    expect(request.migrationId).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "Roll back migration" }));
    await screen.findByText(/rolled back by operator-a/);
    expect(rollback).toHaveBeenCalledWith("paper-a", { providerId: "alpaca", migrationId: request.migrationId });
    expect(screen.getByRole("button", { name: "Roll back migration" })).toBeDisabled();
  });

  it("refuses migration when the preview carries no generation and surfaces a refused bind", async () => {
    const preview = vi.fn().mockResolvedValue(status(null));
    const bind = vi.fn().mockRejectedValue(new Error("forbidden"));
    render(<ProviderOwnershipPanel providerId="alpaca" displayName="Alpaca" connection={owned("paper-a")} api={{ preview, bind }} />);
    fireEvent.click(screen.getByRole("button", { name: "Preview migration" }));
    await screen.findByText(/Nothing to migrate/);
    expect(screen.getByRole("button", { name: "Migrate to this connection" })).toBeDisabled();

    fireEvent.click(screen.getByRole("button", { name: "Bind as host runtime credential" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(/ownership command was not confirmed|forbidden/i);
    expect(bind).toHaveBeenCalledWith("paper-a", { providerId: "alpaca" });
  });

  it("finalizes a verified migration, which ends rollback and marks the receipt finalized", async () => {
    const preview = vi.fn().mockResolvedValue(status("gen-1"));
    const base = { providerId: "alpaca", scope: { tenantId: "tenant-a", connectionId: "paper-a", externalAccountId: "account-paper-a", environment: "paper" }, credentialGeneration: "gen-1", actor: "operator-a", migratedAt: "2026-10-31T00:00:00Z", rolledBack: false };
    const migrate = vi.fn().mockImplementation(async (_c: string, request: { migrationId: string }) => ({ ...base, migrationId: request.migrationId, oAuthTokenTransferred: true }));
    const finalize = vi.fn().mockImplementation(async (_c: string, request: { migrationId: string }) => ({ ...base, migrationId: request.migrationId, oAuthTokenTransferred: true, finalizedBy: "controller", finalizedAt: "2026-11-01T00:00:00Z" }));
    const rollback = vi.fn();
    render(<ProviderOwnershipPanel providerId="alpaca" displayName="Alpaca" connection={owned("paper-a")} api={{ preview, migrate, finalize, rollback }} />);

    expect(screen.getByRole("button", { name: "Finalize migration" })).toBeDisabled();
    fireEvent.click(screen.getByRole("button", { name: "Preview migration" }));
    await screen.findByText(/generation gen-1 can be migrated/);
    fireEvent.click(screen.getByRole("button", { name: "Migrate to this connection" }));
    await screen.findByText(/OAuth token moved with the record/);
    fireEvent.click(screen.getByRole("button", { name: "Finalize migration" }));
    await screen.findByText(/finalized by controller; rollback has ended/);

    const [connectionId, request] = finalize.mock.calls[0];
    expect(connectionId).toBe("paper-a");
    expect(request).toEqual({ providerId: "alpaca", migrationId: migrate.mock.calls[0][1].migrationId });
    expect(screen.getByLabelText("Alpaca migration receipt")).toHaveTextContent(/· finalized ·/);
    expect(screen.getByRole("button", { name: "Roll back migration" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Finalize migration" })).toBeDisabled();
    expect(rollback).not.toHaveBeenCalled();
  });

  it("shows the pending-restart state after binding and applies only when an applier recycles", async () => {
    const bind = vi.fn().mockResolvedValue({ providerId: "alpaca", tenantId: "tenant-a", connectionId: "paper-a" });
    const base = { providerId: "alpaca", tenantId: "tenant-a", connectionId: "paper-a", isBound: true, boundAt: "2026-10-31T00:00:00Z", detail: "" };
    const runtimeStatus = vi.fn().mockResolvedValue({ ...base, pendingRestart: true, appliedAt: null });
    const apply = vi.fn()
      .mockResolvedValueOnce({ ...base, pendingRestart: true, appliedAt: null })
      .mockResolvedValueOnce({ ...base, pendingRestart: false, appliedAt: "2026-10-31T00:05:00Z" });
    render(<ProviderOwnershipPanel providerId="alpaca" displayName="Alpaca" connection={owned("paper-a")} api={{ bind, runtimeStatus, apply }} />);

    const applyButton = screen.getByRole("button", { name: "Apply to running instances" });
    expect(applyButton).toBeDisabled();
    fireEvent.click(screen.getByRole("button", { name: "Bind as host runtime credential" }));
    expect(await screen.findByLabelText("Alpaca runtime application status")).toHaveTextContent(/Pending restart/);
    expect(runtimeStatus).toHaveBeenCalledWith("paper-a", "alpaca");
    expect(applyButton).toBeEnabled();

    fireEvent.click(applyButton);
    await screen.findByText(/no in-process provider recycle/);
    expect(apply).toHaveBeenCalledWith("paper-a", { providerId: "alpaca" });
    fireEvent.click(applyButton);
    expect(await screen.findByLabelText("Alpaca runtime application status")).toHaveTextContent(/Applied: running instances resolve credentials under paper-a/);
    expect(applyButton).toBeDisabled();
  });

  it("disables every connection command until the editor selects an owned connection", () => {
    render(<ProviderOwnershipPanel providerId="alpaca" displayName="Alpaca" connection={null} api={{}} />);
    for (const name of ["Preview migration", "Migrate to this connection", "Roll back migration", "Bind as host runtime credential", "Check running instances", "Apply to running instances", "Finalize migration"]) {
      expect(screen.getByRole("button", { name })).toBeDisabled();
    }
    expect(screen.getByLabelText("Alpaca ownership status")).toHaveTextContent(/Select an owned connection above/);
  });

  it("creates an owned connection without naming a tenant or actor", async () => {
    const create = vi.fn().mockResolvedValue({ connectionId: "paper-c", providerFamilyId: "alpaca" });
    render(<ProviderOwnershipPanel providerId="alpaca" displayName="Alpaca" connection={null} api={{ create }} />);
    fireEvent.change(screen.getByLabelText("Alpaca new connection id"), { target: { value: "paper-c" } });
    fireEvent.change(screen.getByLabelText("Alpaca new connection display name"), { target: { value: "Paper C" } });
    fireEvent.change(screen.getByLabelText("Alpaca new connection account"), { target: { value: "acct-c" } });
    fireEvent.submit(screen.getByRole("form", { name: "Create owned connection for Alpaca" }));
    await screen.findByText(/Owned connection paper-c created/);
    expect(create).toHaveBeenCalledWith({
      connection: { connectionId: "paper-c", providerFamilyId: "alpaca", displayName: "Paper C", externalAccountId: "acct-c" },
      environment: "paper"
    });
    expect(JSON.stringify(create.mock.calls[0][0])).not.toMatch(/tenant|actor/i);
  });

  it("fills in the account found from credentials and creates a brokerage connection for it", async () => {
    const create = vi.fn().mockResolvedValue({ connectionId: "paper-c", providerFamilyId: "alpaca" });
    const lookUp = vi.spyOn(ownershipApi, "lookUpProviderAccount").mockResolvedValue({
      providerId: "alpaca", status: "Verified", message: "Belongs to PA-9.", environment: "paper", externalAccountId: "PA-9" });
    render(<ProviderOwnershipPanel providerId="alpaca" displayName="Alpaca" connection={null} api={{ create }}
      credentialFields={[{ name: "KeyId", label: "Key ID", required: true, inputKind: "Password" }]} />);
    fireEvent.change(screen.getByLabelText("Alpaca new connection id"), { target: { value: "paper-c" } });
    fireEvent.change(screen.getByLabelText("Alpaca new connection display name"), { target: { value: "Paper C" } });
    fireEvent.change(screen.getByLabelText("Account lookup Key ID"), { target: { value: "key" } });
    fireEvent.click(screen.getByRole("button", { name: "Find account" }));
    await waitFor(() => expect(screen.getByLabelText("Alpaca new connection account")).toHaveValue("PA-9"));
    expect(screen.getByLabelText("Alpaca new connection use")).toHaveValue("Brokerage");
    fireEvent.submit(screen.getByRole("form", { name: "Create owned connection for Alpaca" }));
    await screen.findByText(/Owned connection paper-c created/);
    expect(create).toHaveBeenCalledWith({
      connection: { connectionId: "paper-c", providerFamilyId: "alpaca", displayName: "Paper C", externalAccountId: "PA-9", connectionType: "Brokerage" },
      environment: "paper"
    });
    lookUp.mockRestore();
  });

  it("clears an account found in one environment when the environment changes, but keeps a typed one", async () => {
    const lookUp = vi.spyOn(ownershipApi, "lookUpProviderAccount").mockResolvedValue({
      providerId: "alpaca", status: "Verified", message: "Belongs to PA-9.", environment: "paper", externalAccountId: "PA-9" });
    render(<ProviderOwnershipPanel providerId="alpaca" displayName="Alpaca" connection={null}
      credentialFields={[{ name: "KeyId", label: "Key ID", required: true, inputKind: "Password" }]} />);
    const account = screen.getByLabelText("Alpaca new connection account");
    const environment = screen.getByLabelText("Alpaca new connection environment");
    expect(within(environment).getAllByRole("option", { hidden: true }).map(option => option.textContent)).toEqual(["Paper", "Live"]);
    fireEvent.change(screen.getByLabelText("Account lookup Key ID"), { target: { value: "key" } });
    fireEvent.click(screen.getByRole("button", { name: "Find account", hidden: true }));
    await waitFor(() => expect(account).toHaveValue("PA-9"));

    fireEvent.change(environment, { target: { value: "live" } });
    expect(account).toHaveValue("");

    fireEvent.change(account, { target: { value: "typed" } });
    fireEvent.change(environment, { target: { value: "paper" } });
    expect(account).toHaveValue("typed");
    lookUp.mockRestore();
  });
});
