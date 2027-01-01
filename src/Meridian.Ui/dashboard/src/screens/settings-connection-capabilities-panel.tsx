import { useEffect, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { StatusBanner } from "@/components/ui/status-banner";
import { formatTimestamp } from "@/lib/format";
import { describeApiError } from "@/lib/api-errors";
import { getProviderConnectionCapabilities, getProviderConnectionEntitlements } from "@/lib/api/provider-ownership.api";
import { capabilityLabel } from "@/lib/provider-capability-label";
import type { ProviderRoutingConnection } from "@/types";
import { BrokerReportedAccounts } from "./settings-broker-reported-accounts";
import type { getBrokerReportedAccountStates } from "@/lib/api/provider-ownership.api";
import type {
  ProviderCapabilityConfigurationState,
  ProviderCapabilityEntitlement,
  ProviderCapabilitySupport,
  ProviderConnectionCapabilityEntitlement,
  ProviderConnectionCapabilityReport,
  ProviderConnectionCapabilityRow,
  ProviderConnectionEntitlementReport,
  ProviderConnectionRuntimePath,
  ProviderConnectionRuntimeState
} from "@/types/provider-ownership.types";

export interface ConnectionCapabilitiesPanelProps {
  displayName: string;
  /** The owned connection selected in the credential editor; null until the operator selects one. */
  connection: ProviderRoutingConnection | null;
  /** Changes when the connection's routing changed, so an open report is read again. */
  revision?: number;
  api?: {
    load?: typeof getProviderConnectionCapabilities;
    loadBrokerReports?: typeof getBrokerReportedAccountStates;
    loadEntitlements?: typeof getProviderConnectionEntitlements;
  };
}

const supportLabel: Record<ProviderCapabilitySupport, string> = {
  DeclaredByAdapter: "Declared by the provider adapter",
  AssumedFromConnectionType: "Assumed from the connection type",
  NotSupported: "Not offered",
  NotRequestedByTemplate: "Not requested by the template",
  RefusedByConnectionMode: "Refused by the connection mode",
  DeclaredByManifest: "Declared by the integration manifest"
};

export const stateLabel: Record<ProviderCapabilityConfigurationState, string> = {
  Configured: "Set up",
  NotBound: "No binding",
  BlockedByConnectionMode: "Not routed: connection mode",
  NeedsAccountScopedBinding: "Needs an account-specific binding",
  NotProductionReady: "Not routed: not production ready",
  ConnectionDisabled: "Connection disabled",
  BoundButNotSupported: "Binding skipped",
  BoundToUnavailableAccount: "Binding skipped: account not available",
  ReportedOnly: "Reported only",
  NotOffered: "Not offered",
  NotRouted: "Imported, not routed"
};

export const entitlementLabel: Record<ProviderCapabilityEntitlement, string> = {
  NotApplicable: "No permission reported for this capability",
  NoAccountObserved: "No linked account observed",
  NotReported: "Not reported",
  ReportedAllowed: "Reported not blocked",
  ReportedBlocked: "Reported blocked",
  ReportedMixed: "Reported blocked on some accounts",
  Reported: "Reported by broker",
  ReportedForSome: "Reported by broker for some accounts",
  VendorAnswered: "Vendor last answered",
  VendorRefused: "Vendor last refused",
  VendorRefusedSome: "Vendor refused some requests",
  NotOffered: "Not offered"
};

export const runtimePathLabel: Record<ProviderConnectionRuntimePath["path"], string> = {
  MarketData: "Market data",
  AccountSync: "Account sync",
  OrderRouting: "Orders",
  AccountingImport: "Accounting import",
  StatementDownload: "Statement download",
  BankSync: "Bank linking and sync",
  BankTransfer: "Bank transfers"
};

export const runtimeStateLabel: Record<ProviderConnectionRuntimeState, string> = {
  Serving: "In use",
  ConfiguredNotServed: "Not in use",
  NotConfirmed: "Not confirmed",
  NotApplicable: "Not run by this host"
};

const runtimeColumns: DenseDataTableColumn<ProviderConnectionRuntimePath>[] = [
  { id: "path", label: "Used for", rowHeader: true, render: row => runtimePathLabel[row.path] ?? row.path },
  { id: "state", label: "In this running host", render: row => <>
    <span className="font-medium">{runtimeStateLabel[row.state] ?? row.state}</span>
    {row.environment ? <span className="block text-muted-foreground">Environment: {row.environment}</span> : null}
  </> },
  { id: "reason", label: "Why", render: row => row.reason }
];

/** Why the institution column has nothing to show, when the entitlement report is not on screen. */
type EntitlementLoad = "loading" | "loaded" | "unavailable";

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

const vendorRefused = (match: ProviderConnectionCapabilityEntitlement) =>
  match.entitlement === "VendorRefused" || match.entitlement === "VendorRefusedSome";

/** The verdict, with the broker's own time when the verdict is that it reported the figures. */
function entitlementText(match: ProviderConnectionCapabilityEntitlement): string {
  const label = entitlementLabel[match.entitlement] ?? match.entitlement;
  const reported = match.entitlement === "Reported" || match.entitlement === "ReportedForSome";
  if (!reported || !match.lastAnsweredAt) return label;
  return `${label} at ${new Date(match.lastAnsweredAt).toISOString().slice(0, 16).replace("T", " ")} UTC`;
}

function institutionCell(row: ProviderConnectionCapabilityRow, entitlements: ProviderConnectionEntitlementReport | null, load: EntitlementLoad) {
  if (load === "loading") return <span className="text-muted-foreground">Loading…</span>;
  if (load === "unavailable" || !entitlements) return <span className="text-muted-foreground">Not available</span>;
  const match: ProviderConnectionCapabilityEntitlement | undefined =
    entitlements.capabilities.find(candidate => candidate.capability === row.capability);
  if (!match) return <span className="text-muted-foreground">Not available</span>;
  const observations = entitlements.accounts.flatMap(account => {
    const evidence = account.capabilities?.find(item => item.capability === row.capability);
    return evidence ? [{ account, evidence }] : [];
  });
  return <>
    <span className="font-medium">{entitlementText(match)}</span>
    {match.staleEvidence ? <span className="block font-medium">Stale: last said, not current</span> : null}
    <span className="block text-muted-foreground">{match.entitlementReason}</span>
    {observations.length > 0 ? (
      <details className="mt-1">
        <summary className="cursor-pointer font-medium" aria-label={`Account evidence for ${capabilityLabel(row.capability)}`}>By account</summary>
        <ul className="mt-1 grid gap-2">
          {observations.map(({ account, evidence }) => (
            <li key={account.fundAccountId}>
              <span className="font-medium">{account.externalAccountId} · {evidence.state}</span>
              {evidence.reportedFacts.length > 0 ? <span className="block">{evidence.reportedFacts.join(", ")}</span> : null}
              <span className="block text-muted-foreground">
                {account.reportedAt ? <time dateTime={account.reportedAt}>{formatTimestamp(account.reportedAt)}</time> : "No dated report"}
                {account.reportedAt && !account.readComplete ? " · Partial read" : null}
              </span>
            </li>
          ))}
        </ul>
      </details>
    ) : null}
  </>;
}

const buildColumns = (
  entitlements: ProviderConnectionEntitlementReport | null,
  load: EntitlementLoad
): DenseDataTableColumn<ProviderConnectionCapabilityRow>[] => [
  { id: "capability", label: "Capability", rowHeader: true, render: row => <>
    {capabilityLabel(row.capability)}
    {row.sendsInstructions ? <span className="block font-normal text-muted-foreground">Sends instructions to the institution</span> : null}
  </> },
  { id: "status", label: "Status", render: row => <>
    <span className="font-medium">{stateLabel[row.state] ?? row.state}</span>
    <span className="block text-muted-foreground">{row.reason}</span>
  </> },
  { id: "basis", label: "Offered because", render: row => <>
    {supportLabel[row.support] ?? row.support}
    {row.declaredBy ? <span className="block text-muted-foreground">{row.declaredBy}</span> : null}
  </> },
  { id: "institution", label: "Institution last reported", render: row => institutionCell(row, entitlements, load) },
  { id: "bindings", label: "Bindings", render: row => bindingsLabel(row) },
  { id: "policy", label: "Policy", render: row => <>
    {row.safetyMode}{row.policyIsDefault ? " (default)" : ""}
    {row.requiresExplicitBinding && row.isAccountCapability ? <span className="block text-muted-foreground">Needs an account-specific binding</span> : null}
    {row.requiresProductionReady ? <span className="block text-muted-foreground">Needs a production-ready connection</span> : null}
  </> }
];

/**
 * What the selected connection is configured to do, capability by capability, read from the same
 * rule the router applies, and whether the running host uses the connection. It changes nothing.
 */
export function ConnectionCapabilitiesPanel({ displayName, connection, revision = 0, api = {} }: ConnectionCapabilitiesPanelProps) {
  const load = api.load ?? getProviderConnectionCapabilities;
  const loadEntitlements = api.loadEntitlements ?? getProviderConnectionEntitlements;
  const connectionId = connection?.connectionId ?? "";
  const [open, setOpen] = useState(false);
  const [report, setReport] = useState<ProviderConnectionCapabilityReport | null>(null);
  const [state, setState] = useState<"idle" | "loading" | "loaded" | "missing" | "failed">("idle");
  const [error, setError] = useState<string | null>(null);
  const [entitlements, setEntitlements] = useState<ProviderConnectionEntitlementReport | null>(null);
  const [entitlementLoad, setEntitlementLoad] = useState<EntitlementLoad>("loading");

  useEffect(() => {
    setReport(null);
    setError(null);
    setEntitlements(null);
    setEntitlementLoad("loading");
    if (!open || !connectionId) {
      setState("idle");
      return;
    }
    const controller = new AbortController();
    setState("loading");
    // The institution's side needs trade viewing as well as credential administration, and a host
    // with brokerage sync. When it does not load, the configuration table still shows and the
    // column says the reports are not available.
    loadEntitlements({ signal: controller.signal })
      .then(reports => {
        if (controller.signal.aborted) return;
        setEntitlements(reports.find(candidate => !candidate.source && candidate.connectionId.toLowerCase() === connectionId.toLowerCase()) ?? null);
        setEntitlementLoad("loaded");
      })
      .catch(() => {
        if (controller.signal.aborted) return;
        setEntitlementLoad("unavailable");
      });
    load({ signal: controller.signal })
      .then(reports => {
        if (controller.signal.aborted) return;
        // Connection identities are compared as the server compares them, without regard to case. A
        // manifest connection can carry the same identifier; it is not this connection.
        const match = reports.find(candidate => !candidate.source && candidate.connectionId.toLowerCase() === connectionId.toLowerCase()) ?? null;
        setReport(match);
        setState(match ? "loaded" : "missing");
      })
      .catch((reason: unknown) => {
        if (controller.signal.aborted) return;
        setError(describeApiError(reason, "The capability report was not returned. Reload and try again.").summary);
        setState("failed");
      });
    return () => controller.abort();
  }, [open, connectionId, revision, load, loadEntitlements]);

  const conflicts = entitlements?.capabilities.filter(capability => capability.conflict) ?? [];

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
          {report.runtime && report.runtime.length > 0
            ? <DenseDataTable<ProviderConnectionRuntimePath>
              ariaLabel={`Where this host uses ${report.displayName}`}
              emptyText="No paths."
              rows={report.runtime}
              getRowId={row => row.path}
              getRowAriaLabel={row => runtimePathLabel[row.path] ?? row.path}
              columns={runtimeColumns} />
            : <p className="text-muted-foreground">This host does not report whether it is using this connection.</p>}
          {conflicts.map(conflict => (
            <StatusBanner key={conflict.capability} tone="danger" role="alert"
              title={`${capabilityLabel(conflict.capability)} is set up here, but ${vendorRefused(conflict)
                ? "the vendor last refused it" : "the institution reports it blocked"}`}
              detail={vendorRefused(conflict)
                ? `${conflict.entitlementReason} The configuration is unchanged. Check the plan and the key with the vendor.`
                : `${conflict.entitlementReason} The configuration is unchanged; this is the institution's last retained report.`} />
          ))}
          {entitlementLoad === "unavailable"
            ? <p className="text-muted-foreground">What the institution reported could not be loaded for this view. It needs trade viewing as well as credential administration, and a host with brokerage sync.</p>
            : null}
          {entitlements?.unmatchedAccounts.map(account => (
            <StatusBanner key={account.fundAccountId} tone="warning" role="status"
              title={`A linked account names this connection but is not used as evidence for it`} detail={account.reason} />
          ))}
          {report.capabilities.length === 0
            ? <p className="text-muted-foreground">This connection offers no capability and nothing is bound to it.</p>
            : <DenseDataTable<ProviderConnectionCapabilityRow>
              ariaLabel={`Capabilities of ${report.displayName}`}
              emptyText="No capabilities."
              rows={report.capabilities}
              getRowId={row => row.capability}
              getRowAriaLabel={row => capabilityLabel(row.capability)}
              columns={buildColumns(entitlements, entitlementLoad)} />}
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
