import { useEffect, useId, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { bindProviderConnectionCapabilities, getProviderConnectionCapabilities, unbindProviderConnectionCapability } from "@/lib/api/provider-ownership.api";
import { capabilityLabel } from "@/lib/provider-capability-label";
import type { ProviderConnectionCapabilityReport, ProviderConnectionRouting } from "@/types/provider-ownership.types";

export interface ConnectionRoutingStatusProps {
  connectionId: string;
  /** Reads the routing again when it changes, for example after the synced accounts change. */
  revision?: number;
  /** Called after a binding is added or removed. */
  onChanged?: () => void | Promise<void>;
  api?: {
    load?: typeof getProviderConnectionCapabilities;
    bind?: typeof bindProviderConnectionCapabilities;
    unbind?: typeof unbindProviderConnectionCapability;
  };
}

const title: Record<ProviderConnectionRouting["state"], string> = {
  Bound: "Bound",
  BackupOnly: "Backup only",
  Blocked: "Bound, but unusable",
  NotRouted: "Saved, not routed",
  NothingToRoute: "Nothing to route",
  Disabled: "Disabled, not routed"
};

/**
 * Whether anything is bound to a saved connection, with the bindings setup may add or remove. Order
 * capabilities are never offered; the server decides what is.
 */
export function ConnectionRoutingStatus({ connectionId, revision = 0, onChanged, api = {} }: ConnectionRoutingStatusProps) {
  const load = api.load ?? getProviderConnectionCapabilities;
  const bind = api.bind ?? bindProviderConnectionCapabilities;
  const unbind = api.unbind ?? unbindProviderConnectionCapability;
  const [report, setReport] = useState<ProviderConnectionCapabilityReport | null>(null);
  const [state, setState] = useState<"loading" | "loaded" | "failed">("loading");
  const [skipped, setSkipped] = useState<string[]>([]);
  const [removing, setRemoving] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [reload, setReload] = useState(0);
  const listId = useId();
  const currentId = useRef(connectionId);
  currentId.current = connectionId;

  useEffect(() => {
    const controller = new AbortController();
    setReport(null);
    setSkipped([]);
    setRemoving(null);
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
  }, [connectionId, load, reload, revision]);

  const offered = report?.capabilities.filter(row => row.canBind) ?? [];
  const refused = report?.capabilities.filter(row => row.state === "NotBound" && !row.canBind) ?? [];
  const chosen = offered.map(row => row.capability).filter(capability => !skipped.includes(capability));

  async function change(request: () => Promise<ProviderConnectionCapabilityReport>) {
    if (busy) return;
    setBusy(true);
    setError(null);
    try {
      const updated = await request();
      if (currentId.current !== connectionId) return;
      setReport(updated);
      setSkipped([]);
      setRemoving(null);
      // The change is saved; a failed page refresh must not report otherwise.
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

  const { routing, bindings = [] } = report;
  const needsAttention = routing.state === "NotRouted" || routing.state === "Blocked";
  return <section aria-label={`Routing for ${report.displayName}`} className="grid gap-2 text-xs">
    {needsAttention
      ? <StatusBanner tone="warning" role="status" title={title[routing.state]} detail={routing.summary} />
      : <p><span className="font-medium">{title[routing.state] ?? routing.state}.</span> {routing.summary}</p>}
    {bindings.length > 0 ? <div className="grid gap-2">
      <p className="font-medium" id={`${listId}-bindings`}>Current bindings</p>
      <ul className="grid gap-2" aria-labelledby={`${listId}-bindings`}>
        {bindings.map(binding => {
          const label = capabilityLabel(binding.capability);
          return <li key={binding.bindingId} className="grid gap-1">
            <div className="flex flex-wrap items-center gap-2">
              <span>{label}{binding.enabled ? "" : " (turned off)"}</span>
              <span className="text-muted-foreground">Priority {binding.priority}, {binding.limit ? `limited to ${binding.limit}` : "no limit"}</span>
              {binding.canRemove ? <Button size="sm" variant="outline" disabled={busy} aria-expanded={removing === binding.bindingId}
                aria-label={`Remove binding for ${label}`} onClick={() => setRemoving(previous => previous === binding.bindingId ? null : binding.bindingId)}>Remove…</Button> : null}
            </div>
            {binding.notes ? <span className="text-muted-foreground">{binding.notes}</span> : null}
            {binding.canRemove ? null : <span className="text-muted-foreground">{binding.removeNote}</span>}
            {removing === binding.bindingId ? <div className="grid gap-2" role="group" aria-label={`Confirm removing ${label}`}>
              <StatusBanner tone="warning" role="status" title={`Remove the binding for ${label}?`} detail={binding.removeNote} />
              <div className="flex flex-wrap gap-2">
                <Button size="sm" variant="outline" disabled={busy} onClick={() => setRemoving(null)}>Keep it</Button>
                <Button size="sm" variant="outline" disabled={busy} aria-busy={busy}
                  onClick={() => void change(() => unbind(connectionId, binding.bindingId))}>{busy ? "Removing…" : "Remove binding"}</Button>
              </div>
            </div> : null}
          </li>;
        })}
      </ul>
    </div> : null}
    {offered.length > 0 ? <fieldset className="grid gap-2" disabled={busy}>
      <legend className="font-medium">Capabilities you can route to this connection</legend>
      {offered.map(row => <div key={row.capability}>
        <Checkbox checked={!skipped.includes(row.capability)} disabled={busy} label={capabilityLabel(row.capability)}
          onCheckedChange={value => setSkipped(previous => value ? previous.filter(name => name !== row.capability) : [...previous, row.capability])} />
        {row.bindNote ? <span className="block text-muted-foreground">{row.bindNote}</span> : null}
      </div>)}
      <Button size="sm" variant="outline" className="w-fit" disabled={busy || chosen.length === 0} aria-busy={busy}
        disabledReason={busy ? "Wait for the current request to finish." : "Choose at least one capability."}
        onClick={() => void change(() => bind(connectionId, chosen))}>{busy && !removing ? "Routing…" : "Route to this connection"}</Button>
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
