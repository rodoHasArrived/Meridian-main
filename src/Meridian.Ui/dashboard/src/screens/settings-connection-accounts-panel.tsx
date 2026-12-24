import { useEffect, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { discoverProviderConnectionAccounts, setProviderConnectionAccounts } from "@/lib/api/provider-ownership.api";
import type { ProviderRoutingConnection } from "@/types";
import type { ProviderConnectionAccount, ProviderConnectionAccountDiscovery, ProviderConnectionDiscoveredAccount } from "@/types/provider-ownership.types";

export interface ConnectionAccountsPanelProps {
  displayName: string;
  /** The owned connection selected in the credential editor; null until the operator selects one. */
  connection: ProviderRoutingConnection | null;
  /** Called after the list is saved. */
  onChanged?: () => void | Promise<void>;
  api?: { discover?: typeof discoverProviderConnectionAccounts; save?: typeof setProviderConnectionAccounts };
}

/** What the connection lists before its login is asked. A connection without a list has its own account only. */
function retainedAccounts(connection: ProviderRoutingConnection | null): ProviderConnectionDiscoveredAccount[] {
  if (!connection?.externalAccountId) return [];
  const listed = connection.accounts ?? [{ externalAccountId: connection.externalAccountId, displayName: null, enabled: true }];
  return listed.map(account => ({
    ...account, isConnectionAccount: account.externalAccountId === connection.externalAccountId,
    listed: true, reported: null, reportedStatus: null, currency: null
  }));
}

const toAccount = ({ externalAccountId, displayName, enabled }: ProviderConnectionAccount): ProviderConnectionAccount =>
  ({ externalAccountId, displayName, enabled });

/**
 * The accounts behind the selected connection's login, and which of them sync. Opening the panel asks
 * nobody; the institution is asked only when the operator chooses to. Saving changes the account list
 * and nothing else: no fund account is linked and no order route changes.
 */
export function ConnectionAccountsPanel({ displayName, connection, onChanged, api = {} }: ConnectionAccountsPanelProps) {
  const discover = api.discover ?? discoverProviderConnectionAccounts;
  const save = api.save ?? setProviderConnectionAccounts;
  const connectionId = connection?.connectionId ?? "";
  const [discovery, setDiscovery] = useState<ProviderConnectionAccountDiscovery | null>(null);
  // Only what the operator changed; every other account keeps its retained setting.
  const [picks, setPicks] = useState<Record<string, boolean>>({});
  const [busy, setBusy] = useState<"discover" | "save" | null>(null);
  const [error, setError] = useState<{ title: string; detail: string } | null>(null);
  const [message, setMessage] = useState("");
  const currentId = useRef(connectionId);
  currentId.current = connectionId;
  const request = useRef<AbortController | null>(null);

  // A result, a choice or a refusal belongs to one connection.
  useEffect(() => {
    setDiscovery(null);
    setPicks({});
    setBusy(null);
    setError(null);
    setMessage("");
    return () => { request.current?.abort(); };
  }, [connectionId]);

  const rows = discovery?.accounts ?? retainedAccounts(connection);
  const syncs = (row: ProviderConnectionDiscoveredAccount) => picks[row.externalAccountId] ?? row.enabled;
  const changed = rows.some(row => syncs(row) !== row.enabled);
  const anyOn = rows.some(syncs);

  async function findAccounts() {
    if (!connectionId || busy) return;
    const controller = new AbortController();
    request.current = controller;
    setBusy("discover");
    setError(null);
    setMessage("");
    try {
      const found = await discover(connectionId, { signal: controller.signal });
      if (controller.signal.aborted) return;
      if (found.connectionId !== connectionId) throw new Error("The server answered for another connection.");
      setDiscovery(found);
      setPicks({});
      if (found.status === "Found") setMessage(found.detail);
    } catch (reason) {
      if (!controller.signal.aborted) setError({ title: "Accounts not read", detail: describeApiError(reason, "The accounts were not returned. Try again.").summary });
    } finally {
      if (!controller.signal.aborted) setBusy(null);
    }
  }

  async function saveAccounts() {
    if (!connectionId || busy || !changed || !anyOn) return;
    // An account that was never listed and is still not chosen stays off the list.
    const accounts = rows.filter(row => row.listed || syncs(row)).map(row => toAccount({ ...row, enabled: syncs(row) }));
    setBusy("save");
    setError(null);
    setMessage("");
    try {
      const updated = await save(connectionId, { accounts, expectedAccounts: rows.filter(row => row.listed).map(toAccount) });
      if (currentId.current !== connectionId) return;
      if (updated.connectionId !== connectionId) throw new Error("The server answered for another connection.");
      const kept = retainedAccounts(updated);
      setDiscovery(previous => ({
        ...(previous ?? { connectionId, status: "NotReadable", detail: "", checkedAt: "" }),
        accounts: [
          ...kept.map(account => ({ ...rows.find(row => row.externalAccountId === account.externalAccountId), ...toAccount(account),
            isConnectionAccount: account.isConnectionAccount, listed: true })),
          ...rows.filter(row => !row.listed && !kept.some(account => account.externalAccountId === row.externalAccountId))
        ] as ProviderConnectionDiscoveredAccount[]
      }));
      setPicks({});
      setMessage(`Account list saved. Account sync is on for ${kept.filter(account => account.enabled).length} of ${kept.length} listed accounts.`);
      // The list is saved; a failed page refresh must not report otherwise.
      void Promise.resolve(onChanged?.()).catch(() => undefined);
    } catch (failure) {
      if (currentId.current !== connectionId) return;
      setError({ title: "Account list not saved", detail: describeApiError(failure, "The account list was not saved. Find the accounts again before retrying.").summary });
    } finally {
      if (currentId.current === connectionId) setBusy(null);
    }
  }

  const columns: DenseDataTableColumn<ProviderConnectionDiscoveredAccount>[] = [
    { id: "account", label: "Account", rowHeader: true, render: row => <>
      {row.externalAccountId}
      {row.displayName ? <span className="block font-normal text-muted-foreground">{row.displayName}</span> : null}
      {row.isConnectionAccount ? <span className="block font-normal text-muted-foreground">Identifies this connection</span> : null}
    </> },
    { id: "login", label: "At the provider", render: row => row.reported === null
      ? <span className="text-muted-foreground">Not checked</span>
      : row.reported
        ? [row.reportedStatus, row.currency].filter(Boolean).join(" · ") || "Reached"
        : "Not reached by this login" },
    { id: "list", label: "On this connection", render: row => row.listed ? row.enabled ? "Listed, sync on" : "Listed, sync off" : "Not listed" },
    { id: "sync", label: "Sync", render: row => <Checkbox checked={syncs(row)} disabled={busy !== null}
      aria-label={`Sync account ${row.externalAccountId}`}
      onCheckedChange={value => { setPicks(previous => ({ ...previous, [row.externalAccountId]: value })); setMessage(""); }} /> }
  ];

  return (
    <details className="rounded-md border p-3 text-xs">
      <summary className="cursor-pointer font-medium">Accounts behind this login</summary>
      <div className="mt-3 grid gap-3">
        {!connection ? <p className="text-muted-foreground">Select an owned connection above.</p> : <>
          <p className="text-muted-foreground">
            Choose which accounts this connection syncs. Finding accounts asks the provider with this connection&apos;s own login and saves nothing.
          </p>
          <div className="flex flex-wrap gap-2">
            <Button size="sm" variant="outline" disabled={busy !== null} aria-busy={busy === "discover"} onClick={() => void findAccounts()}>
              {busy === "discover" ? "Finding accounts…" : "Find accounts"}
            </Button>
            <Button size="sm" disabled={busy !== null || !changed || !anyOn} aria-busy={busy === "save"}
              disabledReason={busy !== null
                ? "Wait for the current request to finish."
                : !changed ? "No account was changed." : "At least one account must stay on. Disable the connection to stop them all."}
              onClick={() => void saveAccounts()}>
              {busy === "save" ? "Saving…" : "Save accounts"}
            </Button>
          </div>
          {discovery?.detail && discovery.status !== "Found"
            ? <StatusBanner tone="warning" role="alert" title="The login's accounts were not read" detail={discovery.detail} /> : null}
          {error ? <StatusBanner tone="danger" role="alert" title={error.title} detail={error.detail} /> : null}
          <p aria-live="polite" aria-label={`${displayName} account list status`} className="text-muted-foreground">{message}</p>
          <DenseDataTable<ProviderConnectionDiscoveredAccount>
            ariaLabel={`Accounts on ${connection.displayName}`}
            emptyText="No accounts."
            maxVisibleRows={null}
            rows={rows}
            getRowId={row => row.externalAccountId}
            getRowAriaLabel={row => row.externalAccountId}
            columns={columns} />
          <p className="text-muted-foreground">
            Turning sync off for an account does not stop orders. Each synced account still needs a fund account linked to it.
          </p>
        </>}
      </div>
    </details>
  );
}
