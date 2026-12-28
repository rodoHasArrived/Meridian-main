import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Select } from "@/components/ui/select";
import { PanelReload } from "@/components/ui/panel-reload";
import { StatusBanner } from "@/components/ui/status-banner";
import { getAccountingSystemProviders, getLatestAccountingSystemImport, getProviderConnections, getRobinhoodConnectionStatus, listStatementFetchSchedules } from "@/lib/api";
import { getBankConnectionAccounts, getBankConnections } from "@/lib/api/bank-connections.api";
import { getProviderConnectionCapabilities, getProviderConnectionEntitlements } from "@/lib/api/provider-ownership.api";
import { refreshFirstSyncProgress } from "@/lib/first-run/activation";
import { BrokerageRefresh } from "./brokerage-refresh";
import { formatCount, formatTimestamp } from "@/lib/format";
import { settingsProviderSetupRoute } from "@/lib/workspace";
import { PlaidInvestmentReviews } from "./plaid-investment-review";
import { PendingBankLinks } from "./pending-bank-links";
import { BankAccessRenewal } from "./bank-access-renewal";
import { BANK_SETUP_ROUTE } from "./data-screen.bank-setup-link";
import { buildYourConnections, readSource, sourceGaps, type ConnectionPermission, type ConnectionSources, type YourConnection } from "./settings-your-connections.view-model";

/** Read-only composition of the existing connection reads. Nothing here contacts a provider. */
export async function loadConnectionSources(signal: AbortSignal): Promise<ConnectionSources> {
  const options = { signal, allowDevelopmentFallback: false };
  const [capabilities, entitlements, credentials, robinhood, bankItems, bankAccounts, accountingSystems, accountingImport, schedules] = await Promise.all([
    readSource(async () => getProviderConnectionCapabilities(options)),
    readSource(async () => getProviderConnectionEntitlements(options)),
    readSource(async () => getProviderConnections(options)),
    readSource(async () => getRobinhoodConnectionStatus(options)),
    readSource(async () => getBankConnections(options)),
    readSource(async () => getBankConnectionAccounts(options)),
    readSource(async () => getAccountingSystemProviders(options)),
    readSource(async () => getLatestAccountingSystemImport(options)),
    readSource(async () => listStatementFetchSchedules(options))
  ]);
  // Two connections to one provider can hold different credentials, so each is read by its own id.
  const connectionCredentials = new Map(await Promise.all((capabilities.value ?? [])
    .filter(report => !report.source && report.externalAccountId)
    .map(async report => [report.connectionId, await readSource(async () => getProviderConnections({ ...options, connectionId: report.connectionId }))] as const)));
  return { capabilities, entitlements, credentials, connectionCredentials, robinhood, bankItems, bankAccounts, accountingSystems, accountingImport, schedules };
}

const connectChoices = [
  { kind: "Broker", links: [
    { label: "Alpaca", to: settingsProviderSetupRoute("alpaca") },
    { label: "Interactive Brokers", to: settingsProviderSetupRoute("ibkr") },
    { label: "Robinhood", to: settingsProviderSetupRoute("robinhood") }
  ] },
  { kind: "Broker comparison · read only", links: [
    { label: "SnapTrade", to: settingsProviderSetupRoute("snaptrade") },
    { label: "Charles Schwab", to: settingsProviderSetupRoute("schwab") },
    { label: "IBKR Client Portal", to: settingsProviderSetupRoute("ibkr-web") }
  ] },
  { kind: "Bank", links: [{ label: "Link a bank", to: BANK_SETUP_ROUTE }] },
  { kind: "Market data", links: [{ label: "Add market data", to: settingsProviderSetupRoute("data") }] },
  { kind: "Accounting system", links: [
    { label: "QuickBooks Online", to: settingsProviderSetupRoute("quickbooks") },
    { label: "Xero", to: settingsProviderSetupRoute("xero") },
    { label: "NetSuite", to: settingsProviderSetupRoute("netsuite") }
  ] }
];

const linkClass = "text-foreground underline decoration-dotted underline-offset-4";

function Permission({ value }: { value: ConnectionPermission }) {
  return <>
    <span className="block">{value.can}</span>
    <span className="block text-muted-foreground">Allowed: {value.allowed}</span>
  </>;
}

type Columns = DenseDataTableColumn<YourConnection>[];

const columnsFor = (reload: () => void): Columns => [
  { id: "name", label: "Connection", rowHeader: true, render: row => <>
    {row.name}<span className="block font-normal text-muted-foreground">{row.kind}</span>
  </> },
  { id: "status", label: "Status", render: row => <Badge variant={row.tone}>{row.status}</Badge> },
  { id: "accounts", label: "Accounts", render: row => row.accounts },
  { id: "read", label: "Read data", render: row => <Permission value={row.read} /> },
  { id: "trade", label: "Permission to trade", render: row => <Permission value={row.trade} /> },
  { id: "sync", label: "Last good sync", render: row => <>
    {row.lastGoodSync ? <span className="block">{formatTimestamp(row.lastGoodSync)}</span> : null}
    {row.syncNote ? <span className="block text-muted-foreground">{row.syncNote}</span> : null}
  </> },
  { id: "expiry", label: "Access ends", render: row => <>
    <span className={row.expiry && row.expiry.state !== "ok" ? "block font-medium" : "block"}>{row.expiry?.text ?? "Not reported"}</span>
    <span className="block text-muted-foreground">{row.ifItLapses}</span>
  </> },
  { id: "edit", label: "", srLabel: "Edit", render: row => <div className="grid gap-2">
    {row.renewItemId ? <BankAccessRenewal itemId={row.renewItemId} name={row.name} onRenewed={reload} /> : null}
    <Link className={linkClass} to={row.editHref} aria-label={`${row.editLabel}: ${row.name}`}>{row.editLabel}</Link>
  </div> }
];

/** Everything the operator connected, in one list, above the catalogue of providers they could connect. */
export function SettingsYourConnections({ load = loadConnectionSources, now = () => new Date() }: {
  load?: (signal: AbortSignal) => Promise<ConnectionSources>;
  now?: () => Date;
}) {
  const [view, setView] = useState<{ rows: YourConnection[]; gaps: string[] } | null>(null);
  const [busy, setBusy] = useState(false);
  const [bankEpoch, setBankEpoch] = useState(0);
  const [investmentEpoch, setInvestmentEpoch] = useState(0);
  const [connecting, setConnecting] = useState(false);
  const request = useRef<AbortController | null>(null);
  const clock = useRef(now);
  const [selectedStatus, setSelectedStatus] = useState("");
  const counts = useMemo(() => {
    const byStatus = new Map<string, number>();
    for (const row of view?.rows ?? []) byStatus.set(row.status, (byStatus.get(row.status) ?? 0) + 1);
    return byStatus;
  }, [view]);
  const rows = useMemo(() => selectedStatus ? view?.rows.filter(row => row.status === selectedStatus) ?? [] : view?.rows ?? [],
    [view, selectedStatus]);

  const reload = useCallback(async () => {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    setBusy(true);
    const sources = await load(controller.signal);
    if (controller.signal.aborted) return;
    const rows = buildYourConnections(sources, clock.current());
    setView({ rows, gaps: sourceGaps(sources) });
    // A reload may introduce a new access problem. Show every current status again.
    setSelectedStatus("");
    setBusy(false);
    if (rows.some(row => row.lastGoodSync)) void refreshFirstSyncProgress();
  }, [load]);

  const columns = useMemo(() => columnsFor(() => void reload()), [reload]);

  useEffect(() => {
    void reload();
    return () => request.current?.abort();
  }, [reload]);

  return (
    <Card id="your-connections" className="panel-surface scroll-mt-6 border border-border/70" role="region" aria-labelledby="your-connections-title">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle id="your-connections-title" className="text-base">Your connections</CardTitle>
            <CardDescription className="mt-2">
              Synced means data arrived. It does not mean the records were reconciled. Every order still goes through its own checks.
            </CardDescription>
          </div>
          <details className="rounded-md border border-border/70 px-3 py-2 text-sm" onToggle={event => setConnecting(event.currentTarget.open)}>
            <summary className="cursor-pointer font-medium">+ Connect</summary>
            {connecting ? <dl className="mt-2 grid gap-2">
              {connectChoices.map(choice => <div key={choice.kind}>
                <dt className="text-xs text-muted-foreground">{choice.kind}</dt>
                <dd className="flex flex-wrap gap-3">{choice.links.map(link => <Link key={link.to} className={linkClass} to={link.to}>{link.label}</Link>)}</dd>
              </div>)}
            </dl> : null}
          </details>
        </div>
      </CardHeader>
      <CardContent className="grid gap-3">
        {!view ? <p role="status" className="text-sm text-muted-foreground">Loading connections…</p> : <>
          {view.gaps.length ? <StatusBanner tone="warning" role="status" title="This list may be incomplete"
            detail={<ul className="grid gap-1">{view.gaps.map(gap => <li key={gap}>{gap}</li>)}</ul>} /> : null}
          {counts.size > 1 ? <label className="flex flex-wrap items-center gap-2 text-sm">
            Filter connections by status
            <Select value={selectedStatus} onChange={event => setSelectedStatus(event.target.value)}>
              <option value="">All statuses ({formatCount(view.rows.length)})</option>
              {Array.from(counts, ([status, count]) =>
                <option key={status} value={status}>{status} ({formatCount(count)})</option>)}
            </Select>
          </label> : null}
          <DenseDataTable<YourConnection> ariaLabel="Your connections" rows={rows} columns={columns}
            getRowId={row => row.id} getRowAriaLabel={row => row.name} maxVisibleRows={null}
            emptyText={view.gaps.length ? "No connections found in the sources that loaded." : "Nothing is connected yet. Choose Connect to add the first one."} />
        </>}
        <PendingBankLinks key={"pending-" + bankEpoch} onChange={() => { setInvestmentEpoch(value => value + 1); return reload(); }} />
        <PlaidInvestmentReviews key={"investments-" + investmentEpoch} onChange={() => { setBankEpoch(value => value + 1); return reload(); }} />
        <PanelReload what="your connections" failed={Boolean(view?.gaps.length)} busy={busy} reload={reload} />
        <BrokerageRefresh />
      </CardContent>
    </Card>
  );
}
