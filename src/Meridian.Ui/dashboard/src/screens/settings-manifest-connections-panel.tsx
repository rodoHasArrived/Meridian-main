import { useEffect, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { getProviderConnectionCapabilities } from "@/lib/api/provider-ownership.api";
import type { ProviderConnectionCapabilityReport } from "@/types/provider-ownership.types";
import { capabilityLabel } from "./settings-connection-capabilities-panel";

const columns: DenseDataTableColumn<ProviderConnectionCapabilityReport>[] = [
  { id: "connection", label: "Connection", rowHeader: true, render: row => row.displayName },
  { id: "provider", label: "Provider", render: row => row.providerFamilyId },
  { id: "status", label: "Import", render: row => row.enabled ? "Active" : "Not active" },
  { id: "capabilities", label: "Imports", render: row => row.capabilities.length > 0
    ? row.capabilities.map(capability => capabilityLabel(capability.capability)).join(", ")
    : "Nothing in Meridian's capability list" },
  { id: "notes", label: "Notes", render: row => <ul className="grid gap-1">{row.notes.map(note => <li key={note}>{note}</li>)}</ul> }
];

/** Banks, custodians and other sources set up through an integration manifest. Read-only; loads when opened. */
export function ManifestConnectionsPanel({ load = getProviderConnectionCapabilities }: { load?: typeof getProviderConnectionCapabilities }) {
  const [open, setOpen] = useState(false);
  const [reports, setReports] = useState<ProviderConnectionCapabilityReport[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    setReports(null);
    setError(null);
    if (!open) return;
    const controller = new AbortController();
    load({ signal: controller.signal })
      .then(all => { if (!controller.signal.aborted) setReports(all); })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted) setError(describeApiError(reason, "The connections were not returned. Reload and try again.").summary);
      });
    return () => controller.abort();
  }, [open, load]);

  const rows = reports?.filter(report => report.source === "IntegrationManifest") ?? [];
  // A read failure on the server is reported as a note on the routed connections.
  const unreadable = reports?.flatMap(report => report.source ? [] : report.notes).find(note => note.includes("integration manifests could not be read"));

  return (
    <details className="rounded-md border p-3 text-xs" onToggle={event => setOpen((event.currentTarget as HTMLDetailsElement).open)}>
      <summary className="cursor-pointer font-medium">Connections set up through an integration manifest</summary>
      <div className="mt-3 grid gap-3">
        {error ? <StatusBanner tone="danger" role="alert" title="Manifest connections could not be loaded" detail={error} /> : null}
        {unreadable ? <StatusBanner tone="warning" role="status" title="Manifest connections could not be read" detail={unreadable} /> : null}
        {open && !reports && !error ? <p role="status" className="text-muted-foreground">Loading…</p> : null}
        {reports && !unreadable && rows.length === 0 ? <p className="text-muted-foreground">No connection is set up through an integration manifest.</p> : null}
        {rows.length > 0 ? <DenseDataTable<ProviderConnectionCapabilityReport>
          ariaLabel="Connections set up through an integration manifest"
          emptyText="No connections."
          rows={rows}
          getRowId={row => row.connectionId}
          getRowAriaLabel={row => row.displayName}
          columns={columns} /> : null}
      </div>
    </details>
  );
}
