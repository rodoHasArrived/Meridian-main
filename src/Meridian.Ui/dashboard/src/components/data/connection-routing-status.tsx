import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { bindProviderConnectionCapabilities, getProviderConnectionCapabilities } from "@/lib/api/provider-ownership.api";
import { capabilityLabel } from "@/lib/provider-capability-label";
import type { ProviderConnectionCapabilityReport, ProviderConnectionRouting } from "@/types/provider-ownership.types";

export interface ConnectionRoutingStatusProps {
  connectionId: string;
  /** Called after a binding is added. */
  onChanged?: () => void | Promise<void>;
  api?: { load?: typeof getProviderConnectionCapabilities; bind?: typeof bindProviderConnectionCapabilities };
}

const title: Record<ProviderConnectionRouting["state"], string> = {
  Routed: "Routed",
  BackupOnly: "Backup only",
  Blocked: "Bound, but not routed",
  NotRouted: "Saved, not routed",
  NothingToRoute: "Nothing to route",
  Disabled: "Disabled, not routed"
};

/**
 * Whether anything is routed to a saved connection, with the missing bindings setup may add. Order
 * capabilities are never offered; the server decides what is.
 */
export function ConnectionRoutingStatus({ connectionId, onChanged, api = {} }: ConnectionRoutingStatusProps) {
  const load = api.load ?? getProviderConnectionCapabilities;
  const bind = api.bind ?? bindProviderConnectionCapabilities;
  const [report, setReport] = useState<ProviderConnectionCapabilityReport | null>(null);
  const [state, setState] = useState<"loading" | "loaded" | "failed">("loading");
  const [skipped, setSkipped] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [reload, setReload] = useState(0);
  const currentId = useRef(connectionId);
  currentId.current = connectionId;

  useEffect(() => {
    const controller = new AbortController();
    setReport(null);
    setSkipped([]);
    setBusy(false);
    setError(null);
    setState("loading");
    load({ signal: controller.signal })
      .then(reports => {
        if (controller.signal.aborted) return;
        // Compared as the server compares identities. A manifest connection with the same identifier is another connection.
        const match = reports.find(candidate => !candidate.source && candidate.connectionId.toLowerCase() === connectionId.toLowerCase());
        setReport(match ?? null);
        setState(match?.routing ? "loaded" : "failed");
      })
      .catch(() => { if (!controller.signal.aborted) setState("failed"); });
    return () => controller.abort();
  }, [connectionId, load, reload]);

  const offered = report?.capabilities.filter(row => row.canBind) ?? [];
  const refused = report?.capabilities.filter(row => row.state === "NotBound" && !row.canBind) ?? [];
  const chosen = offered.map(row => row.capability).filter(capability => !skipped.includes(capability));

  async function addBindings() {
    if (busy || chosen.length === 0) return;
    setBusy(true);
    setError(null);
    try {
      const updated = await bind(connectionId, chosen);
      if (currentId.current !== connectionId) return;
      setReport(updated);
      setSkipped([]);
      // The binding is saved; a failed page refresh must not report otherwise.
      void Promise.resolve(onChanged?.()).catch(() => undefined);
    } catch (reason) {
      if (currentId.current === connectionId) setError(describeApiError(reason, "The routing was not confirmed. Reload it before trying again.").summary);
    } finally {
      if (currentId.current === connectionId) setBusy(false);
    }
  }

  if (state === "loading") return <p className="text-xs text-muted-foreground">Checking whether this connection is routed…</p>;
  if (state === "failed" || !report?.routing) {
    return <div className="flex flex-wrap items-center gap-2 text-xs">
      <p>Whether this connection is routed could not be read.</p>
      <Button size="sm" variant="outline" onClick={() => setReload(previous => previous + 1)}>Check routing again</Button>
    </div>;
  }

  const { routing } = report;
  const needsAttention = routing.state === "NotRouted" || routing.state === "Blocked";
  return <section aria-label={`Routing for ${report.displayName}`} className="grid gap-2 text-xs">
    {needsAttention
      ? <StatusBanner tone="warning" role="status" title={title[routing.state]} detail={routing.summary} />
      : <p><span className="font-medium">{title[routing.state] ?? routing.state}.</span> {routing.summary}</p>}
    {offered.length > 0 ? <fieldset className="grid gap-2" disabled={busy}>
      <legend className="font-medium">Capabilities you can route to this connection</legend>
      {offered.map(row => <div key={row.capability}>
        <Checkbox checked={!skipped.includes(row.capability)} disabled={busy} label={capabilityLabel(row.capability)}
          onCheckedChange={value => setSkipped(previous => value ? previous.filter(name => name !== row.capability) : [...previous, row.capability])} />
        {row.bindNote ? <span className="block text-muted-foreground">{row.bindNote}</span> : null}
      </div>)}
      <Button size="sm" variant="outline" className="w-fit" disabled={busy || chosen.length === 0} aria-busy={busy}
        disabledReason={busy ? "Wait for the current request to finish." : "Choose at least one capability."}
        onClick={() => void addBindings()}>{busy ? "Routing…" : "Route to this connection"}</Button>
    </fieldset> : null}
    {error ? <div className="grid gap-2">
      <StatusBanner tone="danger" role="alert" title="Routing not changed" detail={error} />
      <Button size="sm" variant="outline" className="w-fit" onClick={() => setReload(previous => previous + 1)}>Reload routing</Button>
    </div> : null}
    {refused.length > 0 ? <details>
      <summary className="cursor-pointer text-muted-foreground">Not offered here ({refused.length})</summary>
      <ul className="mt-1 grid gap-1 text-muted-foreground">
        {refused.map(row => <li key={row.capability}><span className="font-medium">{capabilityLabel(row.capability)}:</span> {row.bindNote ?? row.reason}</li>)}
      </ul>
    </details> : null}
  </section>;
}
