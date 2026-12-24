import { type FormEvent, useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { setProviderConnectionAccounts } from "@/lib/api/provider-ownership.api";
import type { ProviderRoutingConnection } from "@/types";
import type { ProviderConnectionAccount } from "@/types/provider-ownership.types";

export interface ConnectionAccountsPanelProps {
  displayName: string;
  /** The owned connection selected in the credential editor; null until the operator selects one. */
  connection: ProviderRoutingConnection | null;
  /** Called after the list is saved, so the other panels read the connection again. */
  onChanged?: () => void | Promise<void>;
  api?: { save?: typeof setProviderConnectionAccounts };
}

const maximumAccounts = 200;

/** The retained list. A connection without one reaches only its own account. */
function retainedAccounts(connection: ProviderRoutingConnection | null): ProviderConnectionAccount[] {
  if (!connection) return [];
  return connection.accounts
    ?? (connection.externalAccountId ? [{ externalAccountId: connection.externalAccountId, displayName: null, enabled: true }] : []);
}

const sameList = (left: ProviderConnectionAccount[], right: ProviderConnectionAccount[]) => left.length === right.length
  && left.every((row, index) => row.externalAccountId === right[index].externalAccountId
    && (row.displayName ?? "") === (right[index].displayName ?? "") && row.enabled === right[index].enabled);

/**
 * The accounts one login reaches. Turning an account off stops its sync only. The connection's own account
 * holds the saved credentials and receives orders, so it cannot be removed here.
 */
export function ConnectionAccountsPanel({ displayName, connection, onChanged, api = {} }: ConnectionAccountsPanelProps) {
  const save = api.save ?? setProviderConnectionAccounts;
  const connectionId = connection?.connectionId ?? "";
  const own = connection?.externalAccountId ?? "";
  // What the server last said it retains. Saving sends it back, so a list changed elsewhere refuses the save.
  const [baseline, setBaseline] = useState<ProviderConnectionAccount[]>(() => retainedAccounts(connection));
  const [rows, setRows] = useState(baseline);
  const [newId, setNewId] = useState("");
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [message, setMessage] = useState("");
  const shown = useRef({ connectionId, baseline, rows });
  shown.current = { connectionId, baseline, rows };
  const loadedFor = useRef(connectionId);

  useEffect(() => {
    const next = retainedAccounts(connection);
    const switched = loadedFor.current !== connectionId;
    loadedFor.current = connectionId;
    if (!switched && sameList(next, shown.current.baseline)) return;
    const discarded = !switched && !sameList(shown.current.rows, shown.current.baseline);
    setBaseline(next);
    setRows(next);
    setNewId("");
    setError(null);
    setMessage(discarded ? "The list was changed elsewhere. Your unsaved changes were discarded." : "");
  }, [connection, connectionId]);

  function edit(next: ProviderConnectionAccount[]) {
    setRows(next);
    setMessage("");
    setError(null);
  }

  function add(event: FormEvent) {
    event.preventDefault();
    const id = newId.trim();
    if (!id || saving) return;
    if (rows.some(row => row.externalAccountId === id)) { setError(`Account ${id} is already listed.`); return; }
    if (rows.length >= maximumAccounts) { setError(`A connection lists at most ${maximumAccounts} accounts.`); return; }
    edit([...rows, { externalAccountId: id, displayName: null, enabled: true }]);
    setNewId("");
  }

  async function submit() {
    if (!connectionId || saving) return;
    setSaving(true);
    setError(null);
    setMessage("");
    try {
      const accounts = rows.map(row => ({ ...row, displayName: row.displayName?.trim() || null }));
      const updated = await save(connectionId, { accounts, expectedAccounts: baseline });
      if (updated.connectionId.toLowerCase() !== connectionId.toLowerCase()) throw new Error("The server answered for another connection.");
      // The operator selected another connection while this one was saving; its outcome is not shown there.
      if (shown.current.connectionId === connectionId) {
        const retained = retainedAccounts(updated);
        setBaseline(retained);
        setRows(retained);
        const on = retained.filter(row => row.enabled).length;
        setMessage(`Saved. ${on} of ${retained.length} ${retained.length === 1 ? "account" : "accounts"} can sync. Bindings and order routing did not change.`);
      }
      await onChanged?.();
    } catch (failure) {
      if (shown.current.connectionId !== connectionId) return;
      setError(describeApiError(failure, "The accounts were not saved. Reload the connection before retrying.").summary);
    } finally {
      setSaving(false);
    }
  }

  const unchanged = sameList(rows, baseline);
  const noneOn = !rows.some(row => row.enabled);

  return (
    <details className="rounded-md border p-3 text-xs">
      <summary className="cursor-pointer font-medium">Accounts this login reaches</summary>
      {!connection ? <p className="mt-3 text-muted-foreground">Select an owned connection above.</p> : <div className="mt-3 grid gap-3">
        <p className="text-muted-foreground">
          List every account this login should sync, spelled exactly as the provider reports it. Turning an account off stops
          its sync only; it does not stop orders. A binding that names an account you turn off or remove is skipped. Saving needs credential, provider and configuration administration.
        </p>
        <ul className="grid gap-2" aria-label={`${displayName} accounts`}>
          {rows.map((row, index) => <li key={row.externalAccountId} className="flex flex-wrap items-end gap-3">
            <span className="min-w-32 break-all font-mono">{row.externalAccountId}
              {row.externalAccountId === own ? <span className="block font-sans text-muted-foreground">Connection&apos;s own account</span> : null}
            </span>
            <label className="grid gap-1 font-medium text-muted-foreground">Name (optional)
              <Input value={row.displayName ?? ""} maxLength={120} disabled={saving} aria-label={`Name for account ${row.externalAccountId}`}
                onChange={event => edit(rows.map((item, at) => at === index ? { ...item, displayName: event.target.value } : item))} />
            </label>
            <Checkbox checked={row.enabled} disabled={saving} label={`Sync account ${row.externalAccountId}`}
              onCheckedChange={enabled => edit(rows.map((item, at) => at === index ? { ...item, enabled } : item))} />
            {row.externalAccountId === own ? null : <Button type="button" size="sm" variant="outline" disabled={saving}
              aria-label={`Remove account ${row.externalAccountId}`} onClick={() => edit(rows.filter((_, at) => at !== index))}>Remove</Button>}
          </li>)}
        </ul>
        <form onSubmit={add} aria-label={`Add an account to ${connection.displayName}`} className="flex flex-wrap items-end gap-2">
          <label className="grid gap-1 font-medium text-muted-foreground">Account to add
            <Input value={newId} maxLength={120} disabled={saving} aria-label={`${displayName} account to add`}
              onChange={event => { setNewId(event.target.value); setError(null); }} />
          </label>
          <Button type="submit" size="sm" variant="outline" disabled={saving || !newId.trim()}
            disabledReason={saving ? "Wait for the current save to finish." : "Enter the account identifier first."}>Add to list</Button>
        </form>
        <Button type="button" size="sm" className="w-fit" disabled={saving || unchanged || noneOn} aria-busy={saving} onClick={() => void submit()}
          disabledReason={saving ? "Wait for the current save to finish." : unchanged ? "The list is unchanged."
            : "Keep at least one account on. Disable the connection to stop them all."}>
          {saving ? "Saving…" : "Save accounts"}
        </Button>
        {error ? <StatusBanner tone="danger" role="alert" title="Accounts not saved" detail={error} /> : null}
        <p aria-live="polite" aria-label={`${displayName} accounts status`} className="text-muted-foreground">{message}</p>
      </div>}
    </details>
  );
}
