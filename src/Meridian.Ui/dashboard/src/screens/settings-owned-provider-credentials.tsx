import { useEffect, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { Button } from "@/components/ui/button";
import { PanelReload } from "@/components/ui/panel-reload";
import { Dialog, DialogContent } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Checkbox } from "@/components/ui/checkbox";
import { describeApiError } from "@/lib/api-errors";
import { deleteProviderCredentials, getProviderConnections, getProviderRoutingConnections, putProviderCredentials, verifyDraftProviderConnection, verifyProviderConnection } from "@/lib/api";
import { credentialOwnershipKey, hasBrokerageAccounts, ownedCredentialConnections, snapshotBroker, supportsProviderDraft } from "@/lib/provider-credential-scope";
import type { ProviderConnectionRow, ProviderRoutingConnection, SessionInfo } from "@/types";
import type { SettingsProviderConnectionRow } from "./settings-screen.view-model";
import { ConnectionRoutingStatus } from "@/components/data/connection-routing-status";
import { ProviderOwnershipPanel } from "./settings-provider-ownership-panel";
import { ConnectionAccountsPanel } from "./settings-connection-accounts-panel";
import { ConnectionCapabilitiesPanel } from "./settings-connection-capabilities-panel";
import { InstitutionRelationshipPanel } from "./settings-institution-relationship-panel";
import { Select } from "@/components/ui/select";
import type { ProviderCredentialDraftResult } from "@/types/workstation-2";

const noOwnedConnectionMessage = "No owned connection is available. Create one first, or ask your provider administrator to.";

interface Editor {
  connectionId: string;
  choices: ProviderRoutingConnection[];
  status: ProviderConnectionRow | null;
  values: Record<string, string>;
  editing: boolean;
  busy: string | null;
  message: string;
  acknowledged: boolean;
  confirmClear: boolean;
  draftStatus: ProviderCredentialDraftResult["status"] | null;
}
const emptyEditor: Editor = { connectionId: "", choices: [], status: null, values: {}, editing: false, busy: null, message: "", acknowledged: false, confirmClear: false, draftStatus: null };

/** Credential targets come only from the authenticated server's retained connection inventory. */
export function OwnedProviderCredentialPanel({ row, session, requestedConnectionId, onRefresh }: {
  requestedConnectionId?: string | undefined;
  row: SettingsProviderConnectionRow;
  session?: SessionInfo | null;
  onRefresh?: () => void | Promise<void>;
}) {
  const [editor, setEditor] = useState<Editor>(emptyEditor);
  const [failed, setFailed] = useState(false);
  const [routingRevision, setRoutingRevision] = useState(0);
  const [accountsRevision, setAccountsRevision] = useState(0);
  const epoch = useRef(0);
  const request = useRef<AbortController | null>(null);
  const selected = editor.choices.find(choice => choice.connectionId === editor.connectionId);
  const fields = editor.status?.credentialFields ?? [];
  const snapshot = snapshotBroker(row.providerId);
  const gateway = snapshot?.environment === "gateway";
  const sessionIdentity = session ? JSON.stringify([session.displayName, session.role, session.environment]) : null;
  const ready = Boolean(sessionIdentity && selected && editor.status &&
    (requestedConnectionId === undefined || requestedConnectionId === selected.connectionId));
  const showOwnership = sessionIdentity && (requestedConnectionId === undefined || ready);
  const busy = editor.busy !== null;
  const scopeKey = selected ? credentialOwnershipKey(selected) : "";
  const acknowledgementEnvironment = selected?.credentialEnvironment?.trim().toLowerCase();
  const isLive = acknowledgementEnvironment === "live" || acknowledgementEnvironment === "production";
  const panel = useRef<HTMLElement | null>(null);
  /** Opens the create form lower in this panel. The server still decides who may create a connection. */
  function openCreateForm() {
    const administration = panel.current?.querySelector<HTMLDetailsElement>("details[aria-label$='ownership administration']");
    if (!administration) return;
    administration.open = true;
    administration.querySelector<HTMLInputElement>("input")?.focus();
  }
  const saveLabel = editor.draftStatus && editor.draftStatus !== "Verified" ? "Save anyway" : "Save";
  const rotationDue = editor.status?.rotationDueAt ? new Date(editor.status.rotationDueAt) : null;
  const rotationDate = rotationDue && rotationDue.getTime() <= Date.now() + 14 * 24 * 60 * 60 * 1000
    ? rotationDue.toISOString().slice(0, 10)
    : null;

  function begin() {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    setFailed(false);
    return { epoch: ++epoch.current, controller };
  }
  function current(token: ReturnType<typeof begin>) { return epoch.current === token.epoch && !token.controller.signal.aborted; }
  function options(token: ReturnType<typeof begin>, id?: string) {
    return { signal: token.controller.signal, allowDevelopmentFallback: false, ...(id ? { connectionId: id } : {}) };
  }
  async function loadConnections() {
    const token = begin();
    setEditor({ ...emptyEditor, busy: sessionIdentity ? "connections" : null });
    if (!sessionIdentity) { setEditor({ ...emptyEditor, message: "Sign in before managing owned connection credentials." }); return; }
    try {
      const rows = await getProviderRoutingConnections(options(token));
      if (!current(token)) return;
      const choices = ownedCredentialConnections(rows, row.providerId);
      if (requestedConnectionId !== undefined) {
        const requested = choices.find(choice => choice.connectionId === requestedConnectionId);
        if (!requested) {
          setEditor({ ...emptyEditor, message: "Requested connection is unavailable. Return to the provider overview to choose another connection." });
          return;
        }
        await selectConnection(requestedConnectionId, [requested]);
        return;
      }
      setEditor({ ...emptyEditor, choices, message: choices.length ? "Select an owned connection before editing credentials." : noOwnedConnectionMessage });
    } catch (error) {
      if (current(token)) { setFailed(true); setEditor({ ...emptyEditor, message: describeApiError(error, "Owned connections are unavailable. Credential actions are blocked.").summary }); }
    }
  }
  /**
   * Reloads owned connections after an ownership command. The selected connection, and so the ownership
   * panel's receipt, survive when the same ownership is still retained; its status is read again.
   */
  async function refreshOwnership() {
    const keep = selected;
    if (!keep) { await loadConnections(); return; }
    const token = begin();
    setEditor(previous => ({ ...previous, busy: "connections", message: "" }));
    try {
      const choices = ownedCredentialConnections(await getProviderRoutingConnections(options(token)), row.providerId);
      if (!current(token)) return;
      const retained = choices.find(choice => credentialOwnershipKey(choice) === credentialOwnershipKey(keep));
      if (!retained) {
        setEditor({ ...emptyEditor, choices, message: "Selected ownership changed or was removed. Select a current owned connection before retrying." });
        return;
      }
      const status = await readStatus(retained, token);
      if (current(token)) setEditor(previous => ({ ...previous, choices, connectionId: retained.connectionId, status, busy: null, values: {}, editing: false, acknowledged: false, message: "Owned connections refreshed; selected connection status reloaded." }));
    } catch (error) {
      if (current(token)) { setFailed(true); setEditor(previous => ({ ...previous, status: null, values: {}, busy: null, message: describeApiError(error, "Selected connection is unavailable. Refresh owned connections before retrying.").summary })); }
    }
  }
  useEffect(() => {
    const generation = epoch;
    const pendingRequest = request;
    void loadConnections();
    return () => { ++generation.current; pendingRequest.current?.abort(); };
    // Exposed session attributes are a UI cache discriminator, never ownership evidence.
    // Ordinary data refreshes replace SessionInfo objects; retained authority is rechecked server-side.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [row.providerId, requestedConnectionId, sessionIdentity]);

  async function readStatus(choice: ProviderRoutingConnection, token: ReturnType<typeof begin>) {
    const rows = await getProviderConnections(options(token, choice.connectionId));
    if (rows.length !== 1 || rows[0].providerId.toLowerCase() !== row.providerId.toLowerCase() ||
      rows[0].externalAccountId !== choice.externalAccountId || rows[0].environment !== choice.credentialEnvironment)
      throw new Error("Credential status does not match the selected retained account and environment.");
    return rows[0];
  }
  async function selectConnection(id: string, choices = editor.choices) {
    const token = begin();
    const choice = choices.find(item => item.connectionId === id);
    setEditor({ ...emptyEditor, choices, connectionId: choice?.connectionId ?? "", busy: choice ? "status" : null });
    if (!choice) return;
    try {
      const status = await readStatus(choice, token);
      if (current(token)) setEditor(previous => ({ ...previous, status, busy: null, message: "Selected connection status loaded." }));
    } catch (error) {
      if (current(token)) { setFailed(true); setEditor(previous => ({ ...previous, status: null, busy: null, message: describeApiError(error, "Selected connection is unavailable. Refresh owned connections before retrying.").summary })); }
    }
  }
  async function mutate(action: "save" | "verify" | "clear" | "draft") {
    if (!ready || busy || !selected) return;
    if (action === "save" && isLive && !editor.acknowledged) return;
    const values = { ...editor.values };
    if (action === "save" && fields.some(field => field.required && !values[field.name]?.trim())) {
      setEditor(previous => ({ ...previous, message: "Complete every required credential field before save." }));
      return;
    }
    const token = begin();
    setEditor(previous => ({ ...previous, busy: action, values: action === "save" ? {} : previous.values, confirmClear: false, message: "" }));
    try {
      // Detect deleted or changed retained targets before sending a mutation. The server still
      // authenticates and authorizes the exact connection independently on every request.
      const choices = ownedCredentialConnections(await getProviderRoutingConnections(options(token)), row.providerId);
      if (!current(token)) return;
      if (!choices.some(choice => credentialOwnershipKey(choice) === scopeKey)) {
        setEditor({ ...emptyEditor, choices, message: "Selected ownership changed or was removed. Select a current owned connection before retrying." });
        return;
      }
      const scoped = options(token, selected.connectionId);
      let message: string;
      if (action === "draft") {
        const credentials = Object.fromEntries(fields.filter(field => values[field.name]?.trim()).map(field => [field.name, values[field.name]]));
        const result = await verifyDraftProviderConnection(row.providerId, credentials, selected.credentialEnvironment, scoped);
        if (!current(token)) return;
        if (result.providerId.toLowerCase() !== row.providerId.toLowerCase()) throw new Error("Verification response names another provider.");
        const label = result.status === "Unavailable" ? "Verification unavailable" : result.status;
        setEditor(previous => ({ ...previous, busy: null, draftStatus: result.status, message: `${label}. ${result.message}` }));
        return;
      }
      if (action === "save") {
        const credentials = Object.fromEntries(fields.filter(field => values[field.name]?.length).map(field => [field.name, values[field.name]]));
        const result = await putProviderCredentials(row.providerId, { credentials, environment: selected.credentialEnvironment }, scoped);
        if (result.providerId.toLowerCase() !== row.providerId.toLowerCase()) throw new Error("Credential response names another provider.");
        message = `Credentials saved (${result.credentialState}).`;
      } else if (action === "verify") {
        const result = await verifyProviderConnection(row.providerId, scoped);
        if (result.providerId.toLowerCase() !== row.providerId.toLowerCase()) throw new Error("Verification response names another provider.");
        message = result.success ? "Verification succeeded." : `Verification failed. ${result.lastError ?? ""}`;
      } else {
        const result = await deleteProviderCredentials(row.providerId, scoped);
        if (result.providerId.toLowerCase() !== row.providerId.toLowerCase()) throw new Error("Credential response names another provider.");
        message = "Credentials cleared.";
      }
      if (!current(token)) return;
      const status = await readStatus(selected, token);
      if (!current(token)) return;
      setEditor(previous => ({ ...previous, status, busy: null, values: {}, editing: action === "clear", acknowledged: false, draftStatus: null, message }));
      await onRefresh?.();
    } catch (error) {
      if (current(token)) {
        if (action === "draft") {
          // placeholder-vocabulary-ignore: "Unavailable" is the server verification status enum.
          setEditor(previous => ({ ...previous, busy: null, draftStatus: "Unavailable", message: "Verification unavailable. The host could not confirm the draft test." }));
        } else {
          setFailed(true);
          setEditor(previous => ({ ...previous, status: null, values: {}, busy: null, message: describeApiError(error, "Credential operation was not confirmed. Refresh the selected connection before retrying.").summary }));
        }
      }
    }
  }

  return <section ref={panel} className="mb-3 grid gap-3 rounded-md border border-border/70 bg-secondary/20 px-3 py-3" aria-label={`${row.displayName} inline provider actions`}>
    {snapshot ? <div className="grid gap-1 text-xs">
      <p className="font-semibold">{row.displayName} · <span>Read-only comparison</span></p>
      <p className="text-muted-foreground">Cash and positions stay outside household totals until you accept a read. Account activity, trading and transfers are unavailable.</p>
      <p>{snapshot.access}</p>
    </div> : null}
    <div className="flex flex-wrap items-end gap-2">
      <label className="grid gap-1 text-xs font-medium text-muted-foreground">Owned connection
        <Select disabled={requestedConnectionId !== undefined} aria-label={`${row.displayName} owned connection`} className="h-9 text-sm"
          value={editor.connectionId} onChange={event => void selectConnection(event.target.value)}>
          <option value="">Select an owned connection</option>
          {editor.choices.map(choice => <option key={choice.connectionId} value={choice.connectionId}>{choice.displayName} · {choice.externalAccountId} · {choice.credentialEnvironment}</option>)}
        </Select>
      </label>
      <PanelReload what={`connections for ${row.displayName}`} failed={failed} busy={busy} reload={() => busy || (editor.editing && !failed) ? undefined : refreshOwnership()} />
    </div>
    {!gateway && row.credentialStatus === "not-required" ? <p className="text-xs text-muted-foreground">No credential fields are required for this provider.</p> : null}
    {selected ? <p className="text-xs text-muted-foreground">Account {selected.externalAccountId} · Environment {selected.credentialEnvironment}</p> : null}
    {selected && showOwnership && !snapshot ? <ConnectionRoutingStatus connectionId={selected.connectionId} revision={accountsRevision} onChanged={() => { setRoutingRevision(previous => previous + 1); return onRefresh?.(); }} /> : null}
    {selected && snapshot ? <Link to={WORKSTATION_ROUTE_CATALOG.portfolioBrokerageSync} className="w-fit text-xs underline underline-offset-4">
      Link a fund account and sync in Portfolio
    </Link> : null}
    {rotationDate ? <p className="text-xs" role="status">Credential rotation due {rotationDate} UTC.</p> : null}
    <div className="flex flex-wrap gap-2">
      {!gateway ? <>
      <Button variant="outline" size="sm" disabled={!ready || busy} onClick={() => setEditor(previous => ({ ...previous, editing: !previous.editing, values: {}, draftStatus: null }))} aria-label={editor.editing ? `Close editor for ${row.displayName}` : `Edit ${row.displayName} credentials`}>{editor.editing ? "Close editor" : "Edit"}</Button>
      {editor.editing && supportsProviderDraft(row.providerId) ? <Button variant="outline" size="sm"
        disabled={!ready || busy || !Object.values(editor.values).some(value => value.trim())}
        onClick={() => void mutate("draft")}>Test draft credentials</Button> : null}
      <Button size="sm" disabled={!ready || busy || fields.length === 0 || (isLive && !editor.acknowledged)}
        disabledReason={!ready
          ? "Select an owned connection first."
          : fields.length === 0
            ? "This connection has no credential fields to save."
            : isLive && !editor.acknowledged
              ? "Acknowledge the live-credential warning first."
              : "Wait for the current credential request to finish."}
        onClick={() => void mutate("save")} aria-label={saveLabel === "Save anyway" ? saveLabel : `Save ${row.displayName} credentials`}>{saveLabel}</Button>
      </> : null}
      <Button variant="outline" size="sm" disabled={!ready || busy} onClick={() => void mutate("verify")} aria-label={`Re-verify ${row.displayName} connection`}>Re-verify</Button>
      {!gateway ? <Button variant="destructive" size="sm" disabled={!ready || busy || fields.length === 0} onClick={() => setEditor(previous => ({ ...previous, confirmClear: true }))} aria-label={`Clear credentials for ${row.displayName}`}>Clear credentials</Button> : null}
    </div>
    {editor.editing && ready ? <div className="grid gap-3 md:grid-cols-2">
      {fields.map(field => <label key={field.name} className="grid gap-1 text-xs font-medium text-muted-foreground">{field.label}
        <Input type={field.inputKind === "Text" ? "text" : field.inputKind === "Url" ? "url" : "password"} autoComplete="off" disabled={busy}
          aria-label={`${row.displayName} ${field.label}`} value={editor.values[field.name] ?? ""}
          onChange={event => setEditor(previous => ({ ...previous, values: { ...previous.values, [field.name]: event.target.value }, draftStatus: null, message: "" }))} />
      </label>)}
      {isLive ? <Checkbox checked={editor.acknowledged} onCheckedChange={value => setEditor(previous => ({ ...previous, acknowledged: value }))} disabled={busy} label="I understand this save changes the selected live connection credentials." /> : null}
    </div> : null}
    <Dialog open={editor.confirmClear && ready} onOpenChange={open => setEditor(previous => ({ ...previous, confirmClear: open }))}><DialogContent aria-label={`Clear ${row.displayName} credentials?`}>
      <p>Remove credentials for {selected?.displayName} ({selected?.externalAccountId}, {selected?.credentialEnvironment})?</p>
      <Button variant="destructive" onClick={() => void mutate("clear")} aria-label={`Confirm clear for ${row.displayName}`}>Confirm clear</Button>
      <Button variant="outline" onClick={() => setEditor(previous => ({ ...previous, confirmClear: false }))}>Cancel</Button>
    </DialogContent></Dialog>
    <div role="status" aria-live="polite" className="text-xs text-muted-foreground">{editor.busy ? "Loading selected connection…" : editor.message}</div>
    {!editor.busy && editor.message === noOwnedConnectionMessage && showOwnership
      ? <Button variant="outline" size="sm" className="w-fit" onClick={openCreateForm}>Create a connection</Button> : null}
    {snapshot ? <p className="text-xs text-muted-foreground">
      {gateway ? "Verification checks the current gateway session. Sign in again when the session expires."
        : editor.status ? `Selected connection · ${editor.status.credentialState} · ${editor.status.verificationState}` : "Select an owned connection to manage its access token."}
    </p> : <>
    <div className="text-xs text-muted-foreground" aria-label={`${row.displayName} readiness checks`}>Readiness checks. Provider overview: <span>Verification freshness: {row.freshnessStatus === "delayed" ? "Delayed" : row.freshnessStatus === "stale" ? "Stale" : row.freshnessStatus === "current" ? "Current" : "Not reported"}</span>. Selected connection: {editor.status ? `${editor.status.credentialState} · ${editor.status.verificationState}` : "Select a current owned connection; provider-wide readiness does not authorize credential changes."}</div>
    <p className="text-xs text-muted-foreground">Impact summary: {row.affectedWorkflowsLabel}. Changes apply only to the selected retained connection.</p>
    </>}
    {showOwnership && (selected?.connectionType === "Brokerage" || hasBrokerageAccounts(row.providerId))
      ? <ConnectionAccountsPanel displayName={row.displayName} connection={selected ?? null} onChanged={async () => { setAccountsRevision(previous => previous + 1); await refreshOwnership(); await onRefresh?.(); }} /> : null}
    {showOwnership && !snapshot ? <ConnectionCapabilitiesPanel displayName={row.displayName} connection={selected ?? null} revision={routingRevision} /> : null}
    {showOwnership ? <InstitutionRelationshipPanel displayName={row.displayName} connection={selected ?? null} /> : null}
    {showOwnership ? <ProviderOwnershipPanel key={row.providerId} providerId={row.providerId} displayName={row.displayName} credentialFields={row.credentialFields} connection={selected ?? null} onChanged={async () => { await refreshOwnership(); await onRefresh?.(); }} /> : null}
  </section>;
}
