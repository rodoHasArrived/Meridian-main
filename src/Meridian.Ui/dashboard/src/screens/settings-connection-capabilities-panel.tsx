import { useEffect, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { getProviderConnectionCapabilities } from "@/lib/api/provider-ownership.api";
import type { ProviderRoutingConnection } from "@/types";
import { BrokerReportedAccounts } from "./settings-broker-reported-accounts";
import type { getBrokerReportedAccountStates } from "@/lib/api/provider-ownership.api";
import type {
  ProviderCapabilityConfigurationState,
  ProviderCapabilitySupport,
  ProviderConnectionCapabilityReport,
  ProviderConnectionCapabilityRow
} from "@/types/provider-ownership.types";

export interface ConnectionCapabilitiesPanelProps {
  displayName: string;
  /** The owned connection selected in the credential editor; null until the operator selects one. */
  connection: ProviderRoutingConnection | null;
  api?: { load?: typeof getProviderConnectionCapabilities; loadBrokerReports?: typeof getBrokerReportedAccountStates };
}

const supportLabel: Record<ProviderCapabilitySupport, string> = {
  DeclaredByAdapter: "Registered by the provider adapter",
  AssumedFromConnectionType: "Assumed from the connection type",
  NotSupported: "Not offered",
  NotRequestedByTemplate: "Not requested by the template",
  RefusedByConnectionMode: "Refused by the connection mode"
};

export const stateLabel: Record<ProviderCapabilityConfigurationState, string> = {
  Configured: "Set up",
  NotBound: "No binding",
  BlockedByConnectionMode: "Not routed: connection mode",
  NeedsAccountScopedBinding: "Needs an account-specific binding",
  NotProductionReady: "Not routed: not production ready",
  ConnectionDisabled: "Connection disabled",
  BoundButNotSupported: "Binding skipped"
};

/** Capability names arrive as PascalCase kinds; the operator reads them as words. */
export function capabilityLabel(capability: string): string {
  if (capability === "PnLStream") return "P&L stream";
  const words = capability.replace(/([a-z])([A-Z])/g, "$1 $2").toLowerCase();
  return words.charAt(0).toUpperCase() + words.slice(1);
}

function bindingsLabel(row: ProviderConnectionCapabilityRow): string {
  if (row.enabledBindingCount === 0) return "None";
  return row.accountScopedBindingCount === row.enabledBindingCount
    ? `${row.enabledBindingCount}, all account-specific`
    : `${row.enabledBindingCount}, ${row.accountScopedBindingCount} account-specific`;
}

function certificationLabel(report: ProviderConnectionCapabilityReport): string {
  const certification = report.certification;
  if (!certification) return "None retained";
  const expiry = certification.expiresAt ? certification.expiresAt.slice(0, 10) : null;
  if (certification.expired) return `${certification.status}, expired ${expiry ?? ""}`.trim();
  return expiry ? `${certification.status}, expires ${expiry}` : certification.status;
}

const columns: DenseDataTableColumn<ProviderConnectionCapabilityRow>[] = [
  { id: "capability", label: "Capability", rowHeader: true, render: row => <>
    {capabilityLabel(row.capability)}
    {row.sendsInstructions ? <span className="block font-normal text-muted-foreground">Sends instructions to the institution</span> : null}
  </> },
  { id: "status", label: "Status", render: row => <>
    <span className="font-medium">{stateLabel[row.state] ?? row.state}</span>
    <span className="block text-muted-foreground">{row.reason}</span>
  </> },
  { id: "basis", label: "Offered because", render: row => supportLabel[row.support] ?? row.support },
  { id: "bindings", label: "Bindings", render: row => bindingsLabel(row) },
  { id: "policy", label: "Policy", render: row => <>
    {row.safetyMode}{row.policyIsDefault ? " (default)" : ""}
    {row.requiresExplicitBinding && row.isAccountCapability ? <span className="block text-muted-foreground">Needs an account-specific binding</span> : null}
    {row.requiresProductionReady ? <span className="block text-muted-foreground">Needs a production-ready connection</span> : null}
  </> }
];

/**
 * What the selected connection is configured to do, capability by capability, read from the same
 * rule the router applies. It shows configuration only and changes nothing.
 */
export function ConnectionCapabilitiesPanel({ displayName, connection, api = {} }: ConnectionCapabilitiesPanelProps) {
  const load = api.load ?? getProviderConnectionCapabilities;
  const connectionId = connection?.connectionId ?? "";
  const [open, setOpen] = useState(false);
  const [report, setReport] = useState<ProviderConnectionCapabilityReport | null>(null);
  const [state, setState] = useState<"idle" | "loading" | "loaded" | "missing" | "failed">("idle");
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    setReport(null);
    setError(null);
    if (!open || !connectionId) {
      setState("idle");
      return;
    }
    const controller = new AbortController();
    setState("loading");
    load({ signal: controller.signal })
      .then(reports => {
        if (controller.signal.aborted) return;
        // Connection identities are compared as the server compares them, without regard to case.
        const match = reports.find(candidate => candidate.connectionId.toLowerCase() === connectionId.toLowerCase()) ?? null;
        setReport(match);
        setState(match ? "loaded" : "missing");
      })
      .catch((reason: unknown) => {
        if (controller.signal.aborted) return;
        setError(describeApiError(reason, "The capability report was not returned. Reload and try again.").summary);
        setState("failed");
      });
    return () => controller.abort();
  }, [open, connectionId, load]);

  return (
    <details className="rounded-md border p-3 text-xs" onToggle={event => setOpen((event.currentTarget as HTMLDetailsElement).open)}>
      <summary className="cursor-pointer font-medium">What this connection is set up to do</summary>
      <div className="mt-3 grid gap-3">
        {!connectionId ? <p className="text-muted-foreground">Select an owned connection above.</p> : null}
        {state === "loading" ? <p role="status" className="text-muted-foreground">Loading capabilities for {connection?.displayName}…</p> : null}
        {state === "failed" ? <StatusBanner tone="danger" role="alert" title="Capabilities could not be loaded" detail={error ?? "The request failed."} /> : null}
        {state === "missing" ? <StatusBanner tone="warning" role="status" title="No capability report for this connection"
          detail="The server did not report this connection. It may have been retired, or its identity may be configured more than once." /> : null}
        {report ? <>
          <dl className="grid grid-cols-2 gap-2 md:grid-cols-4" aria-label={`${displayName} connection summary`}>
            <div><dt className="text-muted-foreground">Type</dt><dd>{report.connectionType}</dd></div>
            <div><dt className="text-muted-foreground">Mode</dt><dd>{report.connectionMode}</dd></div>
            <div><dt className="text-muted-foreground">Production ready</dt><dd>{report.productionReady ? "Yes" : "No"}</dd></div>
            <div><dt className="text-muted-foreground">Certification</dt><dd>{certificationLabel(report)}</dd></div>
          </dl>
          {report.capabilities.length === 0
            ? <p className="text-muted-foreground">This connection offers no capability and nothing is bound to it.</p>
            : <DenseDataTable<ProviderConnectionCapabilityRow>
              ariaLabel={`Capabilities of ${report.displayName}`}
              emptyText="No capabilities."
              rows={report.capabilities}
              getRowId={row => row.capability}
              getRowAriaLabel={row => capabilityLabel(row.capability)}
              columns={columns} />}
          <ul className="grid gap-1 text-muted-foreground" aria-label={`${displayName} capability notes`}>
            {report.notes.map(note => <li key={note}>{note}</li>)}
          </ul>
          {report.connectionType === "Brokerage"
            ? <BrokerReportedAccounts displayName={displayName} connectionId={report.connectionId} providerFamilyId={report.providerFamilyId}
              externalAccountId={report.externalAccountId} api={{ load: api.loadBrokerReports }} />
            : null}
        </> : null}
      </div>
    </details>
  );
}
