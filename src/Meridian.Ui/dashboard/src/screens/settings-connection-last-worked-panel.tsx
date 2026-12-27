import { useEffect, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { getProviderRoutingConnections, getProviderRoutingTrustSnapshots } from "@/lib/api/provider-management.api";
import { getProviderConnectionEntitlements } from "@/lib/api/provider-ownership.api";
import { formatTimestamp } from "@/lib/format";
import type { ProviderRoutingConnection, ProviderRoutingTrustSnapshot } from "@/types";
import type { ProviderConnectionEntitlementReport } from "@/types/provider-ownership.types";

export interface ConnectionLastWorkedRow {
  connectionId: string;
  displayName: string;
  providerFamilyId: string;
  enabled: boolean;
  lastWorkedAt: string | null;
  basis: string;
  lastCheck: string;
}

const time = (value: string | null | undefined) => {
  const parsed = value ? Date.parse(value) : Number.NaN;
  return Number.isNaN(parsed) ? null : parsed;
};

/**
 * When each connection last gave evidence of working: a healthy check, or an account the broker
 * reported. The time of a failed check is never counted. Longest silent first; no record leads.
 */
export function buildConnectionLastWorkedRows(
  connections: ProviderRoutingConnection[],
  snapshots: ProviderRoutingTrustSnapshot[],
  entitlements: ProviderConnectionEntitlementReport[] | null
): ConnectionLastWorkedRow[] {
  const same = (left: string, right: string) => left.toLowerCase() === right.toLowerCase();
  return connections.map(connection => {
    const snapshot = snapshots.find(candidate => same(candidate.connectionId, connection.connectionId));
    const report = entitlements?.find(candidate => !candidate.source && same(candidate.connectionId, connection.connectionId));
    const evidence = [
      ...snapshot?.isHealthy ? [{ at: snapshot.healthCheckedAt, basis: "Healthy check" }] : [],
      ...(report?.accounts ?? []).map(account => ({ at: account.reportedAt, basis: `Broker reported account ${account.externalAccountId}` }))
    ].filter(item => time(item.at) !== null).sort((left, right) => time(right.at)! - time(left.at)!);
    return {
      connectionId: connection.connectionId,
      displayName: connection.displayName,
      providerFamilyId: connection.providerFamilyId,
      enabled: connection.enabled,
      lastWorkedAt: evidence[0]?.at ?? null,
      basis: evidence[0]?.basis ?? (entitlements ? "No healthy check or account report retained" : "No healthy check retained. Account reports not available"),
      lastCheck: snapshot && time(snapshot.healthCheckedAt) !== null
        ? `${snapshot.healthStatus} at ${formatTimestamp(snapshot.healthCheckedAt!)}` : "Not checked"
    };
  }).sort((left, right) => (time(left.lastWorkedAt) ?? -Infinity) - (time(right.lastWorkedAt) ?? -Infinity) || left.displayName.localeCompare(right.displayName));
}

const columns: DenseDataTableColumn<ConnectionLastWorkedRow>[] = [
  { id: "connection", label: "Connection", rowHeader: true, render: row => <>
    {row.displayName}
    <span className="block font-normal text-muted-foreground">{row.providerFamilyId}{row.enabled ? "" : " · disabled"}</span>
  </> },
  { id: "worked", label: "Last worked", render: row => <>
    <span className="font-medium">{row.lastWorkedAt ? formatTimestamp(row.lastWorkedAt) : "No success recorded"}</span>
    <span className="block text-muted-foreground">{row.basis}</span>
  </> },
  { id: "check", label: "Last check", render: row => row.lastCheck }
];

export interface ConnectionLastWorkedPanelProps {
  api?: {
    connections?: typeof getProviderRoutingConnections;
    snapshots?: typeof getProviderRoutingTrustSnapshots;
    entitlements?: typeof getProviderConnectionEntitlements;
  };
}

/** Read-only and loaded when opened. It reads retained evidence and contacts no provider. */
export function ConnectionLastWorkedPanel({ api = {} }: ConnectionLastWorkedPanelProps) {
  const connections = api.connections ?? getProviderRoutingConnections;
  const snapshots = api.snapshots ?? getProviderRoutingTrustSnapshots;
  const entitlements = api.entitlements ?? getProviderConnectionEntitlements;
  const [open, setOpen] = useState(false);
  const [rows, setRows] = useState<ConnectionLastWorkedRow[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    setRows(null);
    setError(null);
    if (!open) return;
    const controller = new AbortController();
    const options = { signal: controller.signal };
    // Account reports also need trade viewing. Health still answers without them.
    Promise.all([connections(options), snapshots(options), entitlements(options).catch(() => null)])
      .then(([all, health, reports]) => {
        if (!controller.signal.aborted) setRows(buildConnectionLastWorkedRows(all, health, reports));
      })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted) setError(describeApiError(reason, "The connections were not returned. Reload and try again.").summary);
      });
    return () => controller.abort();
  }, [open, connections, snapshots, entitlements]);

  return (
    <details className="rounded-md border p-3 text-xs" onToggle={event => setOpen((event.currentTarget as HTMLDetailsElement).open)}>
      <summary className="cursor-pointer font-medium">When each connection last worked</summary>
      <div className="mt-3 grid gap-3">
        {error ? <StatusBanner tone="danger" role="alert" title="Connections could not be loaded" detail={error} /> : null}
        {open && !rows && !error ? <p role="status" className="text-muted-foreground">Loading…</p> : null}
        {rows ? <>
          <p className="text-muted-foreground">Longest silent first. A past success does not show the connection works now.</p>
          <DenseDataTable<ConnectionLastWorkedRow>
            ariaLabel="When each connection last worked"
            emptyText="No connection is set up."
            rows={rows}
            getRowId={row => row.connectionId}
            getRowAriaLabel={row => row.displayName}
            columns={columns} />
        </> : null}
      </div>
    </details>
  );
}
