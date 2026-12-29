import { type FormEvent, useEffect, useId, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { ProviderAccountLookup } from "@/components/data/provider-account-lookup";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import {
  applyProviderRuntimeCredential,
  bindProviderRuntimeCredential,
  createOwnedProviderConnection,
  finalizeProviderCredentialMigration,
  getProviderRuntimeCredentialStatus,
  migrateProviderCredential,
  previewProviderCredentialMigration,
  rollbackProviderCredential
} from "@/lib/api/provider-ownership.api";
import { hasBrokerageAccounts, snapshotBroker, supportsAccountLookup } from "@/lib/provider-credential-scope";
import type { ProviderCredentialFieldMetadata, ProviderRoutingConnection } from "@/types";
import type {
  ProviderCredentialMigrationReceipt,
  ProviderCredentialStoreStatus,
  ProviderRuntimeCredentialApplicationStatus
} from "@/types/provider-ownership.types";

export interface ProviderOwnershipPanelProps {
  providerId: string;
  displayName: string;
  /** The owned connection selected in the credential editor; null until the operator selects one. */
  connection: ProviderRoutingConnection | null;
  onChanged?: () => void | Promise<void>;
  /** The provider's credential fields, used to look up a new connection's account. */
  credentialFields?: readonly ProviderCredentialFieldMetadata[];
  api?: {
    create?: typeof createOwnedProviderConnection;
    bind?: typeof bindProviderRuntimeCredential;
    preview?: typeof previewProviderCredentialMigration;
    migrate?: typeof migrateProviderCredential;
    rollback?: typeof rollbackProviderCredential;
    runtimeStatus?: typeof getProviderRuntimeCredentialStatus;
    finalize?: typeof finalizeProviderCredentialMigration;
    apply?: typeof applyProviderRuntimeCredential;
  };
}

const blankConnection = { connectionId: "", displayName: "", externalAccountId: "", environment: "paper", connectionType: "DataVendor" };

const newMigrationId = () =>
  typeof crypto !== "undefined" && "randomUUID" in crypto ? crypto.randomUUID() : `migration-${Date.now().toString(36)}`;

/**
 * Ownership administration over the shared provider-routing commands. Tenant and actor are resolved by
 * the server; only the account lookup sends credentials, and it saves none. A migration keeps its client-generated identity so a
 * retry or a rollback addresses the same immutable receipt.
 */
export function ProviderOwnershipPanel({ providerId, displayName, connection, onChanged, credentialFields = [], api = {} }: ProviderOwnershipPanelProps) {
  const id = useId();
  const create = api.create ?? createOwnedProviderConnection;
  const bind = api.bind ?? bindProviderRuntimeCredential;
  const preview = api.preview ?? previewProviderCredentialMigration;
  const migrate = api.migrate ?? migrateProviderCredential;
  const rollback = api.rollback ?? rollbackProviderCredential;
  const runtimeStatus = api.runtimeStatus ?? getProviderRuntimeCredentialStatus;
  const finalize = api.finalize ?? finalizeProviderCredentialMigration;
  const apply = api.apply ?? applyProviderRuntimeCredential;

  const snapshot = snapshotBroker(providerId);
  const [newConnection, setNewConnection] = useState(blankConnection);
  const [foundAccount, setFoundAccount] = useState<string | null>(null);
  // An account found in one environment is not the account in another, so it does not survive the change.
  const setEnvironment = (environment: string) => {
    setNewConnection(prev => ({ ...prev, environment,
      externalAccountId: foundAccount !== null && prev.externalAccountId === foundAccount ? "" : prev.externalAccountId }));
    setFoundAccount(null);
  };
  const [status, setStatus] = useState<ProviderCredentialStoreStatus | null>(null);
  const [migrationId, setMigrationId] = useState<string>(() => newMigrationId());
  const [receipt, setReceipt] = useState<ProviderCredentialMigrationReceipt | null>(null);
  const [application, setApplication] = useState<ProviderRuntimeCredentialApplicationStatus | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [message, setMessage] = useState<string>("Select an owned connection above to preview, migrate, roll back or bind its credentials.");
  const [error, setError] = useState<string | null>(null);
  const selected = connection;
  const selectedId = connection?.connectionId ?? "";
  const generation = status?.auditMetadata?.credentialGeneration ?? null;

  // A preview, receipt or refusal belongs to one connection; changing the selection discards them.
  useEffect(() => {
    setStatus(null);
    setReceipt(null);
    setApplication(null);
    setError(null);
    setMessage(snapshotBroker(providerId) ? "Create a connection, select it above and verify the account." : selectedId ? "Preview the retained vault status before migrating." : "Select an owned connection above.");
  }, [selectedId, providerId]);

  async function run(action: string, work: () => Promise<string>) {
    if (busy) return;
    setBusy(action);
    setError(null);
    try {
      const outcome = await work();
      setMessage(outcome);
      await onChanged?.();
    } catch (failure) {
      setError(describeApiError(failure, `${displayName} ownership command was not confirmed. Reload owned connections before retrying.`).summary);
    } finally {
      setBusy(null);
    }
  }

  async function submitCreate(event: FormEvent) {
    event.preventDefault();
    const { connectionId: newId, displayName: label, externalAccountId } = newConnection;
    const environment = snapshot?.environment ?? newConnection.environment;
    const connectionType = snapshot ? "Brokerage" : newConnection.connectionType;
    if (!newId.trim() || !label.trim() || !externalAccountId.trim() || !environment.trim()) {
      setError("Enter the connection id, display name, the provider's actual account identity and the credential environment.");
      return;
    }
    await run("create", async () => {
      const created = await create({
        connection: { connectionId: newId.trim(), providerFamilyId: providerId, displayName: label.trim(), externalAccountId: externalAccountId.trim(),
          ...(connectionType === "Brokerage" ? { connectionType } : {}) },
        environment: environment.trim()
      });
      setNewConnection({ ...blankConnection, environment: environment.trim() });
      return `Owned connection ${created.connectionId} created for the authenticated tenant. Reload connections to select it.`;
    });
  }

  return (
    <details className="rounded-md border border-border/70 bg-secondary/10 px-3 py-2" aria-label={`${displayName} ownership administration`}>
      <summary className="cursor-pointer text-xs font-semibold">{snapshot ? "Add a read-only account" : "Ownership administration"}</summary>
      <div className="mt-2 grid gap-3 text-xs">
        {snapshot ? <p className="text-muted-foreground">
          Requires credential, provider and configuration administration. Use the account identifier supplied by {displayName}.
        </p> : <p className="text-muted-foreground">
          Requires credential, provider and configuration administration. The server resolves the tenant and the acting
          operator. Nothing here shows a saved secret, and only an account lookup sends the credentials you type. Binding or migrating does not reach running provider instances
          until they are deliberately restarted.
        </p>}

        <form onSubmit={submitCreate} aria-label={`Create owned connection for ${displayName}`} className="grid gap-2 md:grid-cols-4">
          <label className="grid gap-1 font-medium text-muted-foreground">Connection id
            <Input id={`${id}-new-id`} value={newConnection.connectionId} disabled={busy !== null} aria-label={`${displayName} new connection id`}
              onChange={(e) => setNewConnection((prev) => ({ ...prev, connectionId: e.target.value }))} />
          </label>
          <label className="grid gap-1 font-medium text-muted-foreground">Display name
            <Input value={newConnection.displayName} disabled={busy !== null} aria-label={`${displayName} new connection display name`}
              onChange={(e) => setNewConnection((prev) => ({ ...prev, displayName: e.target.value }))} />
          </label>
          <label className="grid gap-1 font-medium text-muted-foreground">{snapshot?.identity ?? "Provider account identity"}
            <Input value={newConnection.externalAccountId} disabled={busy !== null} aria-label={`${displayName} new connection account`}
              onChange={(e) => setNewConnection((prev) => ({ ...prev, externalAccountId: e.target.value }))} />
          </label>
          <label className="grid gap-1 font-medium text-muted-foreground">Credential environment
            {/* The server reads any other Alpaca environment as paper, so only the two real ones are offered. */}
            {snapshot
              ? <Input value={snapshot.environment} readOnly aria-label={`${displayName} new connection environment`} />
              : supportsAccountLookup(providerId)
              ? <Select value={newConnection.environment} disabled={busy !== null} aria-label={`${displayName} new connection environment`}
                onChange={(e) => setEnvironment(e.target.value)}>
                <option value="paper">Paper</option>
                <option value="live">Live</option>
              </Select>
              : <Input value={newConnection.environment} disabled={busy !== null} aria-label={`${displayName} new connection environment`}
                onChange={(e) => setEnvironment(e.target.value)} />}
          </label>
          {!snapshot && hasBrokerageAccounts(providerId) ? <label className="grid gap-1 font-medium text-muted-foreground">Used for
            <Select value={newConnection.connectionType} disabled={busy !== null} aria-label={`${displayName} new connection use`}
              onChange={(e) => setNewConnection((prev) => ({ ...prev, connectionType: e.target.value }))}>
              <option value="DataVendor">Market data</option>
              <option value="Brokerage">Reading a brokerage account</option>
            </Select>
          </label> : null}
          <Button type="submit" size="sm" variant="outline" className="w-fit self-end" disabled={busy !== null} aria-busy={busy === "create"}>
            {busy === "create" ? "Creating…" : "Create owned connection"}
          </Button>
        </form>
        {supportsAccountLookup(providerId) && credentialFields.length > 0 ? <ProviderAccountLookup
          providerId={providerId} environment={newConnection.environment.trim()} fields={credentialFields} disabled={busy !== null}
          onFound={account => {
            setFoundAccount(account);
            setNewConnection(prev => ({ ...prev, externalAccountId: account, connectionType: "Brokerage" }));
          }} /> : null}

        <p className="font-medium text-muted-foreground" aria-label={`${displayName} ownership connection`}>
          Owned connection: {selected ? `${selected.displayName} · ${selected.externalAccountId} · ${selected.credentialEnvironment}` : "none selected"}
        </p>

        {!snapshot ? <>
        <div className="flex flex-wrap gap-2">
          <Button size="sm" variant="outline" disabled={!selected || busy !== null} aria-busy={busy === "preview"}
            onClick={() => void run("preview", async () => {
              const next = await preview(selected!.connectionId, providerId);
              if (next.providerId.toLowerCase() !== providerId.toLowerCase()) throw new Error("The preview names another provider.");
              setStatus(next);
              setReceipt(null);
              return next.auditMetadata?.credentialGeneration
                ? `Retained vault record found (${next.credentialState}, ${next.credentialSource}); generation ${next.auditMetadata.credentialGeneration} can be migrated.`
                : `No retained provider-wide record carries a credential generation; ${next.credentialState} / ${next.credentialSource}. Nothing to migrate.`;
            })}>
            {busy === "preview" ? "Previewing…" : "Preview migration"}
          </Button>
          <Button size="sm" disabled={!selected || !generation || busy !== null} aria-busy={busy === "migrate"}
            disabledReason={!selected
              ? "Select an owned connection first."
              : !generation
                ? "Nothing to migrate: no retained provider-wide record carries a credential generation."
                : "Wait for the current ownership request to finish."}
            onClick={() => void run("migrate", async () => {
              const next = await migrate(selected!.connectionId, { providerId, migrationId, expectedGeneration: generation });
              if (next.scope.connectionId.toLowerCase() !== selected!.connectionId.toLowerCase()) throw new Error("The receipt names another connection.");
              setReceipt(next);
              return `Migration ${next.migrationId} retained by ${next.actor} at generation ${next.credentialGeneration}. The record is unverified under its new ownership; re-verify before use.`;
            })}>
            {busy === "migrate" ? "Migrating…" : "Migrate to this connection"}
          </Button>
          <Button size="sm" variant="destructive" disabled={!selected || !receipt || receipt.rolledBack || !!receipt.finalizedAt || busy !== null} aria-busy={busy === "rollback"}
            onClick={() => void run("rollback", async () => {
              const next = await rollback(selected!.connectionId, { providerId, migrationId: receipt!.migrationId });
              setReceipt(next);
              setMigrationId(newMigrationId());
              return `Migration ${next.migrationId} rolled back by ${next.rolledBackBy ?? "the server"}; the provider-wide record is restored and unverified.`;
            })}>
            {busy === "rollback" ? "Rolling back…" : "Roll back migration"}
          </Button>
          <Button size="sm" variant="outline" disabled={!selected || !receipt || receipt.rolledBack || !!receipt.finalizedAt || busy !== null} aria-busy={busy === "finalize"}
            onClick={() => void run("finalize", async () => {
              const next = await finalize(selected!.connectionId, { providerId, migrationId: receipt!.migrationId });
              setReceipt(next);
              return `Migration ${next.migrationId} finalized by ${next.finalizedBy ?? "the server"}; rollback has ended and the provider-wide record is released. The receipt stays in the audit trail.`;
            })}>
            {busy === "finalize" ? "Finalizing…" : "Finalize migration"}
          </Button>
          <Button size="sm" variant="outline" disabled={!selected || busy !== null} aria-busy={busy === "bind"}
            onClick={() => void run("bind", async () => {
              const next = await bind(selected!.connectionId, { providerId });
              if (next.connectionId.toLowerCase() !== selected!.connectionId.toLowerCase()) throw new Error("The binding names another connection.");
              setApplication(await runtimeStatus(selected!.connectionId, providerId));
              return `Host runtime credentials for ${next.providerId} now select ${next.connectionId} in tenant ${next.tenantId}. Running instances keep their current credentials until applied or restarted.`;
            })}>
            {busy === "bind" ? "Binding…" : "Bind as host runtime credential"}
          </Button>
          <Button size="sm" variant="outline" disabled={!selected || busy !== null} aria-busy={busy === "runtime-status"}
            onClick={() => void run("runtime-status", async () => {
              const next = await runtimeStatus(selected!.connectionId, providerId);
              setApplication(next);
              return next.detail;
            })}>
            {busy === "runtime-status" ? "Checking…" : "Check running instances"}
          </Button>
          <Button size="sm" variant="outline" disabled={!selected || !application?.pendingRestart || busy !== null} aria-busy={busy === "apply"}
            onClick={() => void run("apply", async () => {
              const next = await apply(selected!.connectionId, { providerId });
              setApplication(next);
              return next.pendingRestart
                ? "This host has no in-process provider recycle; the binding stays pending until the host is deliberately restarted."
                : `Running ${next.providerId} instances now resolve credentials under ${next.connectionId}.`;
            })}>
            {busy === "apply" ? "Applying…" : "Apply to running instances"}
          </Button>
        </div>

        {application ? (
          <p className="text-muted-foreground" aria-label={`${displayName} runtime application status`}>
            {application.isBound
              ? application.pendingRestart
                ? `Pending restart: bound ${application.boundAt ?? ""} but running instances still hold earlier credentials.`
                : `Applied: running instances resolve credentials under ${application.connectionId}${application.appliedAt ? ` since ${application.appliedAt}` : ""}.`
              : "Not bound: no retained host binding selects this connection."}
          </p>
        ) : null}

        {status ? (
          <dl className="grid grid-cols-2 gap-2 md:grid-cols-4" aria-label={`${displayName} migration preview`}>
            <div><dt className="text-muted-foreground">Credential state</dt><dd>{status.credentialState}</dd></div>
            <div><dt className="text-muted-foreground">Source</dt><dd>{status.credentialSource}</dd></div>
            <div><dt className="text-muted-foreground">Environment</dt><dd>{status.environment ?? "Unspecified"}</dd></div>
            <div><dt className="text-muted-foreground">Generation</dt><dd className="break-all font-mono">{generation ?? "None"}</dd></div>
          </dl>
        ) : null}
        {receipt ? (
          <p className="break-all font-mono" aria-label={`${displayName} migration receipt`}>
            Receipt {receipt.migrationId} · {receipt.rolledBack ? "rolled back" : receipt.finalizedAt ? "finalized" : "migrated"} · generation {receipt.credentialGeneration} · {receipt.scope.connectionId}{receipt.oAuthTokenTransferred ? " · OAuth token moved with the record" : ""}
          </p>
        ) : null}
        </> : null}
        {error ? <StatusBanner tone="danger" role="alert" title="Ownership command refused" detail={error} /> : null}
        <p aria-live="polite" aria-label={`${displayName} ownership status`} className="text-muted-foreground">{busy ? "Working…" : message}</p>
      </div>
    </details>
  );
}
