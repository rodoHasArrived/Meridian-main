import { useId, useState } from "react";
import { Link } from "react-router-dom";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { TimeText, useDisplayTimeZone } from "@/components/ui/time-text";
import { useRequestLifecycle } from "@/hooks/use-request-lifecycle";
import { getJson } from "@/lib/api/http-client";
import { ApiError, ApiResponseFormatError } from "@/lib/api-errors";
import { formatCount, formatTimestamp, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { workstationRouteWithQuery } from "@/lib/workspace";
import type { PlaidPublicTokenExchangeResult } from "@/types";
import {
  plaidAccountSnapshots, plaidItemSnapshots, type PlaidAccountSnapshots, type PlaidItemSnapshot
} from "./data-screen.plaid-snapshot";

function AccountMappings({ accounts }: { accounts: NonNullable<PlaidAccountSnapshots> }) {
  if (!accounts.length) {
    return <p>No accounts were returned for this connection. Check which accounts were shared in Plaid Link.</p>;
  }
  const mapped = accounts.filter(account => account.mapping === "Mapped").length;
  const unmapped = accounts.filter(account => account.mapping === "Unmapped").length;
  return (
    <div className="grid gap-2">
      <div className="font-medium">
        {pluralizeCount(accounts.length, "account")} · {formatCount(mapped)} mapped · {formatCount(unmapped)} unmapped
        {mapped + unmapped < accounts.length ? ` · ${formatCount(accounts.length - mapped - unmapped)} unresolved` : null}
      </div>
      <ul className="grid gap-2" aria-label="Linked Plaid accounts">
        {accounts.map((account, index) => (
          <li key={index} className="flex flex-wrap items-center justify-between gap-2 border-l-2 border-border pl-3">
            <div className="min-w-0">
              <div className="font-medium">{account.name}</div>
              <div className="text-muted-foreground">{account.detail}</div>
            </div>
            <div className="flex flex-wrap items-center gap-2">
              <Badge variant={account.mapping === "Mapped" ? "outline" : "warning"}>{account.mapping}</Badge>
              {account.bankAccountId ? (
                <Link className="text-[var(--interaction-link)] underline underline-offset-2"
                  aria-label={`Open bank balance review for ${account.name} ${account.detail}`}
                  to={workstationRouteWithQuery("portfolioCashLadder", { fundAccountId: account.bankAccountId, recordScope: "1" })}>
                  Open bank balance review
                </Link>
              ) : null}
            </div>
          </li>
        ))}
      </ul>
      {accounts.some(account => account.bankAccountId) ? (
        <p>On the cash ladder page, choose Review bank balance to compare recorded observations with the statement.</p>
      ) : null}
      {mapped < accounts.length ? (
        <p>Ask the account administrator to verify each mapping before relying on imported balances or transactions.</p>
      ) : null}
      {accounts.some(account => account.mapping === "Mapping conflict") ? (
        <p>Multiple accounts on this connection point to the same Meridian account.</p>
      ) : null}
    </div>
  );
}

export function PlaidConnectionEvidence({ item, accounts, requestId, readAt }: {
  item: PlaidItemSnapshot;
  accounts?: PlaidAccountSnapshots;
  requestId?: string;
  readAt?: Date;
}) {
  const expired = readAt && item.expiresAt !== null && item.expiresAt <= readAt.getTime();
  const fields = [
    ["Environment", item.environment],
    ["Linked on", <TimeText value={item.linkedAt} fallback={VALUE_STATE_LABELS.unavailable} />],
    ["Consent expiry", <TimeText value={item.expiresAt} fallback={VALUE_STATE_LABELS.unavailable} />],
    ["Last connection sync", <TimeText value={item.lastSyncedAt} fallback={VALUE_STATE_LABELS.unavailable} />],
    ["Transaction sync", item.incomplete === null ? VALUE_STATE_LABELS.unavailable
      : item.incomplete ? "Incomplete" : "Completion unverified"]
  ] as const;
  return (
    <div className="grid min-w-0 grid-cols-1 gap-2 text-xs leading-5 text-foreground [overflow-wrap:anywhere]">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <span className="text-sm font-medium">{item.name}</span>
        <Badge variant={item.status === "Linked" ? "outline" : "warning"}>{item.status}</Badge>
      </div>
      <dl className="grid grid-cols-[repeat(auto-fit,minmax(min(100%,12rem),1fr))] gap-2">
        {fields.map(([label, value]) => (
          <div key={label}>
            <dt className="text-muted-foreground">{label}</dt>
            <dd className="tabular-nums">{value}</dd>
          </div>
        ))}
      </dl>
      {expired || item.status !== "Linked" ? (
        <p className="font-medium text-[var(--severity-action-fg)]">
          {expired ? "Consent had expired at review time. " : ""}Check the connection and consent before syncing.
        </p>
      ) : null}
      {item.incomplete ? (
        <p className="font-medium text-[var(--severity-action-fg)]">Review Bank activity sync before reconciling transactions.</p>
      ) : null}
      {accounts === null ? <p role="alert">Account details could not be verified. Review saved Plaid connections.</p>
        : accounts ? <AccountMappings accounts={accounts} /> : null}
      <p className="text-muted-foreground">
        A mapping identifies a Meridian account. Verify balances and transaction coverage separately, even after a sync.
        Granted products and transfer permissions are not reported here.
      </p>
      <TechnicalDetails label="Connection references">
        <div>Item <span className="font-mono">{item.id}</span></div>
        {requestId ? <div>Request <span className="font-mono">{requestId}</span></div> : null}
      </TechnicalDetails>
    </div>
  );
}

function readError(error: unknown) {
  if (error instanceof ApiError && error.status === 401) return "Sign in again to review Plaid connections.";
  if (error instanceof ApiError && error.status === 403) return "You do not have permission to review this Plaid information.";
  if (error instanceof ApiResponseFormatError) return "The Plaid response was incomplete or could not be verified. Refresh to retry.";
  return "Meridian could not read the saved Plaid information. Refresh to retry.";
}

type ItemList = { items: PlaidItemSnapshot[]; readAt: Date };

export function PlaidConnections() {
  const panelId = useId();
  const timeZone = useDisplayTimeZone();
  const [list, setList] = useState<ItemList | null>(null);
  const [selection, setSelection] = useState("");
  const [accounts, setAccounts] = useState<PlaidAccountSnapshots>(null);
  const { status, start, succeed, fail, invalidate } = useRequestLifecycle({ operation: "review-plaid-connections" });
  const open = status.phase !== "idle";
  const item = list?.items.find(candidate => candidate.id === selection);

  function close() {
    invalidate({ resetStatus: true });
    setList(null);
    setSelection("");
    setAccounts(null);
  }

  async function review(itemId: string, refresh: boolean) {
    const token = start({ runningMessage: refresh ? "Reading saved Plaid connections…" : "Reading account mappings…" });
    if (!token) return;
    setAccounts(null);
    setSelection(itemId);
    if (refresh) setList(null);
    const options = { signal: token.signal, allowDevelopmentFallback: false, requireCompleteResponse: true };
    try {
      let items = list?.items;
      if (refresh) {
        const raw = await getJson<PlaidPublicTokenExchangeResult["item"][]>(UI_API_ROUTES.PlaidItems, options);
        if (!token.isCurrent()) return;
        const snapshots = plaidItemSnapshots(raw);
        if (!snapshots) throw new ApiResponseFormatError(UI_API_ROUTES.PlaidItems, null);
        items = snapshots;
        setList({ items, readAt: new Date() });
      }
      if (!itemId || !items?.some(candidate => candidate.id === itemId)) {
        setSelection("");
        succeed(token, { message: itemId ? "This connection is no longer in the saved list."
          : items?.length ? "Select a saved connection to review account mappings."
            : "No saved Plaid connections were returned. Use provider setup to link an institution." });
        return;
      }
      const path = `${UI_API_ROUTES.PlaidAccounts}?${new URLSearchParams({ itemId })}`;
      const raw = await getJson<PlaidPublicTokenExchangeResult["accounts"]>(path, options);
      if (!token.isCurrent()) return;
      const snapshots = plaidAccountSnapshots(raw, itemId);
      if (!snapshots) throw new ApiResponseFormatError(UI_API_ROUTES.PlaidAccounts, null);
      setAccounts(snapshots);
      succeed(token, { message: "Account mappings read" });
    } catch (error) {
      if (!token.isCurrent()) return;
      if (error instanceof ApiError && (error.status === 401 || error.status === 403)) {
        setList(null);
        setSelection("");
      }
      // Do not echo the server's error body, URL or identifiers into this financial review.
      const message = readError(error);
      fail(token, new Error(message), { message, retry: false });
    }
  }

  return (
    <section className="mt-3 grid min-w-0 grid-cols-1 gap-2 text-xs leading-5" aria-label="Saved Plaid connections">
      <div className="flex flex-wrap items-center gap-2">
        <Button variant="outline" size="sm" aria-expanded={open} aria-controls={panelId}
          onClick={open ? close : () => void review("", true)}>
          {open ? "Close Plaid review" : "Review Plaid connections"}
        </Button>
        {open ? (
          <Button variant="ghost" size="sm" onClick={() => void review(selection, true)}
            busy={status.inFlight} busyLabel="Reading Plaid connections">
            Refresh connections
          </Button>
        ) : null}
      </div>
      <div id={panelId} hidden={!open}>
        {open ? (
          <div className="grid min-w-0 grid-cols-1 gap-3 rounded-md border border-border bg-background/55 p-3">
            <p>Read-only review of all visible Plaid connections across accounts and environments. Refresh reads Meridian’s records without contacting your bank.</p>
            {list ? <p className="text-muted-foreground">Connections read {formatTimestamp(list.readAt, { timeZone, precision: "second" })}</p> : null}
            {list?.items.length ? (
              <label className="grid min-w-0 grid-cols-1 gap-1 font-medium">
                Saved Plaid connection
                <Select value={selection} placeholder="Choose an institution" onChange={event => void review(event.currentTarget.value, false)}>
                  {list.items.map((entry, index) => (
                    <option key={entry.id} value={entry.id}>
                      {index + 1}. {entry.name} · {entry.environment} · {entry.status} · {entry.linkedAt === null ? VALUE_STATE_LABELS.unavailable : formatTimestamp(entry.linkedAt, { timeZone })}
                    </option>
                  ))}
                </Select>
              </label>
            ) : null}
            <p role={status.phase === "failed" ? "alert" : "status"} className={status.phase === "failed" ? "text-[var(--severity-blocked-fg)]" : "text-muted-foreground"}>
              {status.message}{accounts && status.lastSucceededAt ? ` ${formatTimestamp(status.lastSucceededAt, { timeZone, precision: "second" })}` : ""}
            </p>
            {item ? <PlaidConnectionEvidence key={item.id} item={item} accounts={accounts ?? undefined} readAt={list?.readAt} /> : null}
          </div>
        ) : null}
      </div>
    </section>
  );
}
