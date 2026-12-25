import { type FormEvent, useCallback, useEffect, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { formatEnumLabel } from "@/lib/display-labels";
import { getProviderInstitutionRelationships, setProviderConnectionInstitution } from "@/lib/api/provider-ownership.api";
import type { ProviderRoutingConnection } from "@/types";
import type {
  ProviderInstitutionAccount,
  ProviderInstitutionBackup,
  ProviderInstitutionBackupOutcome,
  ProviderInstitutionCapability,
  ProviderInstitutionConnection,
  ProviderInstitutionRelationship
} from "@/types/provider-ownership.types";
import { capabilityLabel } from "@/lib/provider-capability-label";
import { runtimePathLabel, runtimeStateLabel, stateLabel } from "./settings-connection-capabilities-panel";

export interface InstitutionRelationshipPanelProps {
  displayName: string;
  /** The owned connection selected in the credential editor; null until the operator selects one. */
  connection: ProviderRoutingConnection | null;
  /** Called after the institution label is saved. The panel reloads its own view regardless. */
  onChanged?: () => void | Promise<void>;
  api?: { load?: typeof getProviderInstitutionRelationships; save?: typeof setProviderConnectionInstitution };
}

const outcomeLabel: Record<ProviderInstitutionBackupOutcome, string> = {
  Eligible: "Used when the primary is unreachable",
  FailoverNotAllowedByMode: "Not used: the policy allows no backup",
  ExcludedByPolicyConnectionList: "Not used: not on the policy's backup list",
  ExcludedByPolicyFamilyList: "Not used: provider not on the policy's list",
  PrimaryInstitutionNotStated: "Not used: the primary states no institution",
  BackupInstitutionNotStated: "Not used: the backup states no institution",
  DifferentInstitution: "Not used: a different institution",
  DifferentExternalAccount: "Not used: a different account",
  DifferentEnvironment: "Not used: a different environment",
  DifferentOwner: "Not used: a different owner",
  PrimaryDisabled: "Not used: the primary is disabled",
  PrimaryDoesNotOfferCapability: "Not used: the primary does not offer this",
  BackupDisabled: "Not used: the backup is disabled",
  BackupDoesNotOfferCapability: "Not used: the backup does not offer this",
  BackupNotProductionReady: "Not used: the backup is not production ready",
  PrimaryAccountUnavailable: "Not used: the primary cannot serve this account",
  BackupAccountUnavailable: "Not used: the backup cannot serve this account"
};

/** Display names by connection key. */
type ConnectionNames = ReadonlyMap<string, string>;

const sameId = (left: string, right: string) => left.toLowerCase() === right.toLowerCase();

/** A manifest connection and a routed one may share an identifier, so the source is part of the key. */
const connectionKey = (id: string, source?: string | null) => `${source ?? ""}|${id.toLowerCase()}`;

/** Whether the row is the routed connection with this identifier. */
const isRouted = (row: ProviderInstitutionConnection, id: string) => !row.source && sameId(row.connectionId, id);

function accountLabel(row: { externalAccountId: string | null; credentialEnvironment: string | null }): string {
  if (!row.externalAccountId) return "No account named";
  return row.credentialEnvironment ? `${row.externalAccountId} · ${row.credentialEnvironment}` : row.externalAccountId;
}

function connectionColumns(selectedId: string): DenseDataTableColumn<ProviderInstitutionConnection>[] {
  return [
    { id: "connection", label: "Connection", rowHeader: true, render: row => <>
      {row.displayName}
      {isRouted(row, selectedId) ? <span className="block font-normal text-muted-foreground">Selected above</span> : null}
      {row.source ? <span className="block font-normal text-muted-foreground">Set up through an integration manifest</span> : null}
    </> },
    { id: "provider", label: "Provider", render: row => row.providerFamilyId },
    { id: "kind", label: "Type and mode", render: row => `${formatEnumLabel(row.connectionType)} · ${formatEnumLabel(row.connectionMode)}` },
    { id: "account", label: "Account", render: row => accountLabel(row) },
    { id: "status", label: "Status", render: row => row.source ? (row.enabled ? "Import active" : "Import not active") : <>
      {row.enabled ? "Enabled" : "Disabled"}
      <span className="block text-muted-foreground">{row.productionReady ? "Production ready" : "Not production ready"}</span>
    </> },
    { id: "runtime", label: "In this running host", render: row => row.runtime && row.runtime.length > 0
      ? <ul className="grid gap-1">
        {row.runtime.map(path => <li key={path.path} title={path.reason}>
          {runtimePathLabel[path.path] ?? path.path}: <span className="font-medium">{runtimeStateLabel[path.state] ?? path.state}</span>
        </li>)}
      </ul>
      : <span className="text-muted-foreground">Not reported</span> }
  ];
}

const accountColumns: DenseDataTableColumn<ProviderInstitutionAccount>[] = [
  { id: "account", label: "Account", rowHeader: true, render: row => row.externalAccountId },
  { id: "environment", label: "Environment", render: row => row.credentialEnvironment ?? "Not stated" },
  { id: "reached", label: "Reached through", render: row => row.connectionIds.join(", ") }
];

function capabilityColumns(names: ConnectionNames): DenseDataTableColumn<ProviderInstitutionCapability>[] {
  return [
    { id: "capability", label: "Capability", rowHeader: true, render: row => <>
      {capabilityLabel(row.capability)}
      {row.sendsInstructions ? <span className="block font-normal text-muted-foreground">Sends instructions to the institution</span> : null}
    </> },
    { id: "sources", label: "By connection", render: row => <ul className="grid gap-1">
      {row.sources.map(source => <li key={connectionKey(source.connectionId, source.source)}>
        <span className="font-medium">{names.get(connectionKey(source.connectionId, source.source)) ?? source.connectionId}</span>
        {": "}{stateLabel[source.state] ?? source.state}
      </li>)}
    </ul> }
  ];
}

function backupColumns(names: ConnectionNames): DenseDataTableColumn<ProviderInstitutionBackup>[] {
  const name = (id: string) => names.get(connectionKey(id)) ?? id;
  return [
    { id: "capability", label: "Capability", rowHeader: true, render: row => capabilityLabel(row.capability) },
    { id: "pair", label: "Primary and backup", render: row => <>
      {name(row.primaryConnectionId)}
      <span className="block text-muted-foreground">Backup: {name(row.backupConnectionId)}</span>
    </> },
    { id: "policy", label: "Policy", render: row => formatEnumLabel(row.safetyMode) },
    { id: "decision", label: "Decision", render: row => <>
      <span className="font-medium">{outcomeLabel[row.outcome] ?? row.outcome}</span>
      <span className="block text-muted-foreground">{row.reason}</span>
    </> }
  ];
}

/**
 * The institution the selected connection states, the other connections the tenant holds there, and
 * which listed backups the routing policy would use. Read from the rule the router applies. The
 * only thing it changes is the institution label, and only when the operator saves one.
 */
export function InstitutionRelationshipPanel({ displayName, connection, onChanged, api = {} }: InstitutionRelationshipPanelProps) {
  const load = api.load ?? getProviderInstitutionRelationships;
  const save = api.save ?? setProviderConnectionInstitution;
  const connectionId = connection?.connectionId ?? "";
  const [open, setOpen] = useState(false);
  const [relationship, setRelationship] = useState<ProviderInstitutionRelationship | null>(null);
  const [state, setState] = useState<"idle" | "loading" | "loaded" | "missing" | "failed">("idle");
  const [error, setError] = useState<string | null>(null);
  const [draft, setDraft] = useState("");
  const [saving, setSaving] = useState(false);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [message, setMessage] = useState("");
  const [revision, setRevision] = useState(0);
  const currentId = useRef(connectionId);
  currentId.current = connectionId;
  const shownFor = useRef("");

  useEffect(() => {
    setError(null);
    if (!open || !connectionId) {
      shownFor.current = "";
      setRelationship(null);
      setState("idle");
      return;
    }
    // A reload after a save keeps the retained view on screen; another connection's view is never kept.
    if (shownFor.current !== connectionId) setRelationship(null);
    shownFor.current = connectionId;
    const controller = new AbortController();
    setState("loading");
    load({ signal: controller.signal })
      .then(all => {
        if (controller.signal.aborted) return;
        const match = all.find(candidate => candidate.connections.some(member => isRouted(member, connectionId))) ?? null;
        setRelationship(match);
        setState(match ? "loaded" : "missing");
        // The field starts from what the server retains for this connection, never from an unsaved edit.
        setDraft(match?.connections.find(member => isRouted(member, connectionId))?.statedInstitution ?? "");
      })
      .catch((reason: unknown) => {
        if (controller.signal.aborted) return;
        setError(describeApiError(reason, "The institution view was not returned. Reload and try again.").summary);
        setState("failed");
      });
    return () => controller.abort();
  }, [open, connectionId, load, revision]);

  // A message or a refusal belongs to one connection.
  useEffect(() => {
    setMessage("");
    setSaveError(null);
  }, [connectionId]);

  const submit = useCallback(async (event: FormEvent) => {
    event.preventDefault();
    if (!connectionId || saving) return;
    const label = draft.trim();
    setSaving(true);
    setSaveError(null);
    setMessage("");
    try {
      const updated = await save(connectionId, { institutionId: label ? label : null });
      if (!sameId(updated.connectionId, connectionId)) throw new Error("The server answered for another connection.");
      // The operator selected another connection while this one was saving; its outcome is not shown there.
      if (currentId.current !== connectionId) return;
      setMessage(updated.institutionId
        ? `Institution saved as ${updated.institutionId}. Nothing else on the connection changed.`
        : "Institution cleared. This connection can no longer be a same-institution backup, or have one.");
      setRevision(previous => previous + 1);
      await onChanged?.();
    } catch (failure) {
      if (currentId.current !== connectionId) return;
      setSaveError(describeApiError(failure, "The institution was not saved. Reload the connection before retrying.").summary);
    } finally {
      setSaving(false);
    }
  }, [connectionId, draft, onChanged, save, saving]);

  const stated = relationship?.institutionStated ?? false;
  // Connections that state no institution are not a group; only the selected one is shown.
  const members = relationship
    ? stated ? relationship.connections : relationship.connections.filter(member => isRouted(member, connectionId))
    : [];
  const backups = relationship
    ? stated ? relationship.backups : relationship.backups.filter(backup => sameId(backup.primaryConnectionId, connectionId))
    : [];
  const names = new Map((relationship?.connections ?? []).map(member => [connectionKey(member.connectionId, member.source), member.displayName]));
  const retainedLabel = relationship?.connections.find(member => isRouted(member, connectionId))?.statedInstitution ?? "";
  const unchanged = draft.trim() === retainedLabel;

  return (
    <details className="rounded-md border p-3 text-xs" onToggle={event => setOpen((event.currentTarget as HTMLDetailsElement).open)}>
      <summary className="cursor-pointer font-medium">Institution and related connections</summary>
      <div className="mt-3 grid gap-3">
        {!connectionId ? <p className="text-muted-foreground">Select an owned connection above.</p> : null}
        {state === "loading" ? <p role="status" className="text-muted-foreground">Loading the institution for {connection?.displayName}…</p> : null}
        {state === "failed" ? <StatusBanner tone="danger" role="alert" title="The institution view could not be loaded" detail={error ?? "The request failed."} /> : null}
        {state === "missing" ? <StatusBanner tone="warning" role="status" title="This connection is not in the institution view"
          detail="The server did not report this connection. It may have been retired, or its identity may be configured more than once." /> : null}
        {relationship ? <>
          <dl className="grid grid-cols-2 gap-2 md:grid-cols-4" aria-label={`${displayName} institution summary`}>
            <div><dt className="text-muted-foreground">Institution</dt><dd>{stated ? relationship.institutionLabel : "Not stated"}</dd></div>
            <div><dt className="text-muted-foreground">Connections here</dt><dd>{stated ? relationship.connections.length : "Not grouped"}</dd></div>
            <div><dt className="text-muted-foreground">Accounts reached</dt><dd>{stated ? relationship.externalAccounts.length : "Not grouped"}</dd></div>
            <div><dt className="text-muted-foreground">Retired connections</dt><dd>{stated ? relationship.retiredConnectionCount : "Not grouped"}</dd></div>
          </dl>

          <form onSubmit={submit} aria-label={`Institution for ${connection?.displayName ?? displayName}`} className="flex flex-wrap items-end gap-2">
            <label className="grid gap-1 font-medium text-muted-foreground">Institution
              <Input value={draft} disabled={saving} maxLength={120} aria-label={`${displayName} institution`}
                onChange={event => { setDraft(event.target.value); setMessage(""); setSaveError(null); }} />
            </label>
            <Button type="submit" size="sm" variant="outline" disabled={saving || unchanged} aria-busy={saving}
              disabledReason={saving ? "Wait for the current save to finish." : "The institution is unchanged."}>
              {saving ? "Saving…" : draft.trim() ? "Save institution" : "Clear institution"}
            </Button>
            <p className="basis-full text-muted-foreground">
              Write the institution the same way on every connection that belongs to it. Case and spacing are ignored; any
              other difference is a different institution. Saving needs credential, provider and configuration administration.
            </p>
          </form>
          {saveError ? <StatusBanner tone="danger" role="alert" title="Institution not saved" detail={saveError} /> : null}
          <p aria-live="polite" aria-label={`${displayName} institution status`} className="text-muted-foreground">{message}</p>

          <DenseDataTable<ProviderInstitutionConnection>
            ariaLabel={stated ? `Connections at ${relationship.institutionLabel}` : `${displayName} connection without an institution`}
            emptyText="No connections."
            rows={members}
            getRowId={row => connectionKey(row.connectionId, row.source)}
            getRowAriaLabel={row => row.displayName}
            columns={connectionColumns(connectionId)} />

          {stated && relationship.externalAccounts.length > 0
            ? <DenseDataTable<ProviderInstitutionAccount>
              ariaLabel={`Accounts at ${relationship.institutionLabel}`}
              emptyText="No accounts."
              rows={relationship.externalAccounts}
              getRowId={row => JSON.stringify(row.connectionIds)}
              getRowAriaLabel={row => accountLabel(row)}
              columns={accountColumns} />
            : null}

          {stated && relationship.capabilities.length > 0
            ? <DenseDataTable<ProviderInstitutionCapability>
              ariaLabel={`Capabilities at ${relationship.institutionLabel}`}
              emptyText="No capabilities."
              rows={relationship.capabilities}
              getRowId={row => row.capability}
              getRowAriaLabel={row => capabilityLabel(row.capability)}
              columns={capabilityColumns(names)} />
            : null}

          {backups.length > 0
            ? <DenseDataTable<ProviderInstitutionBackup>
              ariaLabel={`Backups for ${stated ? relationship.institutionLabel : connection?.displayName ?? displayName}`}
              emptyText="No backups."
              rows={backups}
              getRowId={row => `${row.bindingId}|${row.backupConnectionId}|${backups.indexOf(row)}`}
              getRowAriaLabel={row => `${capabilityLabel(row.capability)}: ${names.get(connectionKey(row.backupConnectionId)) ?? row.backupConnectionId}`}
              columns={backupColumns(names)} />
            : <p className="text-muted-foreground">No binding here lists a backup connection.</p>}

          {stated && relationship.observations.length > 0
            ? <ul className="grid gap-1" aria-label={`${displayName} institution observations`}>
              {relationship.observations.map(observation => <li key={observation}>{observation}</li>)}
            </ul>
            : null}
          <ul className="grid gap-1 text-muted-foreground" aria-label={`${displayName} institution notes`}>
            {relationship.notes.map(note => <li key={note}>{note}</li>)}
          </ul>
        </> : null}
      </div>
    </details>
  );
}
