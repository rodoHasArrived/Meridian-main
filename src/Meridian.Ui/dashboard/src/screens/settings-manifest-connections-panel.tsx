import { useEffect, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { getProviderConnectionCapabilities, setManifestConnectionLink } from "@/lib/api/provider-ownership.api";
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

/** Stands for a retained link whose routed connection is gone, so that "Not linked" is a change the operator can make. */
const unavailableTarget = "\u0000unavailable";

/**
 * Banks, custodians and other sources set up through an integration manifest. Loads when opened. The
 * only thing it changes is which routed connection each one is linked to.
 */
export function ManifestConnectionsPanel({ load = getProviderConnectionCapabilities, saveLink = setManifestConnectionLink }: {
  load?: typeof getProviderConnectionCapabilities;
  saveLink?: typeof setManifestConnectionLink;
}) {
  const [revision, setRevision] = useState(0);
  const [saving, setSaving] = useState<string | null>(null);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [message, setMessage] = useState("");
  const [open, setOpen] = useState(false);
  const [reports, setReports] = useState<ProviderConnectionCapabilityReport[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    setError(null);
    if (!open) {
      setReports(null);
      setMessage("");
      setSaveError(null);
      return;
    }
    const controller = new AbortController();
    load({ signal: controller.signal })
      .then(all => { if (!controller.signal.aborted) setReports(all); })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted) setError(describeApiError(reason, "The connections were not returned. Reload and try again.").summary);
      });
    return () => controller.abort();
  }, [open, load, revision]);

  async function link(row: ProviderConnectionCapabilityReport, target: string) {
    setSaving(row.connectionId);
    setSaveError(null);
    setMessage("");
    try {
      await saveLink(row.connectionId, { routingConnectionId: target || null });
      setMessage(target ? `${row.displayName} linked.` : `Link removed from ${row.displayName}.`);
      setRevision(previous => previous + 1);
    } catch (failure) {
      setSaveError(describeApiError(failure, "The link was not saved. Reload and try again.").summary);
    } finally {
      setSaving(null);
    }
  }

  const rows = reports?.filter(report => report.source === "IntegrationManifest") ?? [];
  const routed = reports?.filter(report => !report.source) ?? [];
  const linkColumn: DenseDataTableColumn<ProviderConnectionCapabilityReport> = {
    id: "link", label: "Same relationship as", render: row => (
      <Select aria-label={`Connection linked to ${row.displayName}`} value={row.linkTargetUnavailable ? unavailableTarget : row.routingConnectionId ?? ""} disabled={saving !== null}
        onChange={event => void link(row, event.target.value)}>
        <option value="">Not linked</option>
        {row.linkTargetUnavailable ? <option value={unavailableTarget} disabled>Linked connection no longer available</option> : null}
        {routed.map(option => <option key={option.connectionId} value={option.connectionId}>{option.displayName}</option>)}
      </Select>
    )
  };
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
          columns={[...columns, linkColumn]} /> : null}
        {rows.length > 0 ? <p className="text-muted-foreground">
          Linking says two connections are one relationship, so reports group them under one institution. It moves no records,
          credentials or permissions. Saving needs credential, provider and configuration administration.
        </p> : null}
        {saveError ? <StatusBanner tone="danger" role="alert" title="Link not saved" detail={saveError} /> : null}
        <p aria-live="polite" className="text-muted-foreground">{message}</p>
      </div>
    </details>
  );
}
