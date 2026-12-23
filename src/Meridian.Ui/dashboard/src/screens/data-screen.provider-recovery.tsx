import { Link } from "react-router-dom";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { useState } from "react";
import { Button } from "@/components/ui/button";
import { ReviewFilters } from "@/components/meridian/review-filters";
import { WorkflowJumps, focusWorkflowSection } from "@/components/meridian/workflow-jumps";
import { PausedConnections } from "./data-screen.paused-connections";
import type { DataOperationsProviderRow, DataOperationsProviderTabId } from "./data-screen.view-model";

type Filter = "attention" | "stale" | "all";

export function ProviderRecovery({ rows, selectedId, select, selectTab }: {
  rows: DataOperationsProviderRow[];
  selectedId: string | null;
  select: (id: string) => void;
  selectTab: (id: DataOperationsProviderTabId) => void;
}) {
  const [filter, setFilter] = useState<Filter>("attention");
  const all = rows.filter(row => row.inUse);
  const attention = all.filter(row => row.statusTone !== "success" || row.evidenceStale)
    .sort((a, b) => Number(b.statusTone === "danger") - Number(a.statusTone === "danger"));
  const queues = { all, attention, stale: attention.filter(row => row.evidenceStale) };
  const selected = rows.find(row => row.rowId === selectedId);

  function inspect(row: DataOperationsProviderRow, tab: DataOperationsProviderTabId) {
    select(row.rowId);
    selectTab(tab);
    requestAnimationFrame(() => focusWorkflowSection("provider-inspection"));
  }

  return <section aria-label="Provider recovery" className="space-y-3 rounded-lg border border-border p-3">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h2 className="text-base font-semibold">Provider recovery</h2>
      <ReviewFilters<Filter> label="Provider triage" value={filter} onChange={setFilter} options={[
        { id: "attention", label: "Needs review", count: attention.length, urgent: true },
        { id: "stale", label: "Stale evidence", count: queues.stale.length },
        { id: "all", label: "In use", count: all.length }
      ]} />
    </div>
    <div className="grid gap-3 lg:grid-cols-2">
      <div className="max-h-48 overflow-auto space-y-1">
        {queues[filter].map(row => <Button type="button" variant="ghost" key={row.rowId}
          aria-pressed={row.selected} onClick={() => select(row.rowId)}
          className="flex h-auto w-full whitespace-normal items-center justify-between gap-2 rounded-md border border-border p-2 text-left text-sm aria-pressed:border-primary aria-pressed:bg-primary/10 focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-primary">
          <span className="min-w-0 break-words font-medium">{row.provider}</span>
          <span className="text-xs">{row.status}{row.evidenceStale && " · Stale evidence"}</span>
        </Button>)}
        {!queues[filter].length && <p role="status" className="text-sm text-muted-foreground">
          {all.length ? "No matching providers in the loaded snapshot." : "No providers in use in this snapshot."}
        </p>}
      </div>
      {selected ? <div className="min-w-0 space-y-2 break-words text-sm">
        <h3 className="font-semibold">{selected.provider} · {selected.status}</h3>
        {!queues[filter].includes(selected) && <p className="text-xs">Selection outside this filter</p>}
        {selected.evidenceStale && <p className="text-warning">{selected.staleEvidenceReason || "Review stale provider evidence."}</p>}
        <p>{selected.reasonLabelText} · {selected.gateImpactText}</p>
        <p>{selected.note}</p>
        <p className="text-xs text-muted-foreground">Last good response · {selected.lastSuccessfulText} · {selected.verificationText}</p>
        <div className="flex flex-wrap gap-2">
          <Button size="sm" onClick={() => inspect(selected, "diagnostics")}>Inspect and verify</Button>
          <Button size="sm" variant="outline" onClick={() => inspect(selected, "credentials")}>Review credentials</Button>
          <Button size="sm" variant="outline" onClick={() => inspect(selected, "quality-rules")}>Review quality rules</Button>
          <Button size="sm" variant="outline" asChild>
            <Link to={WORKSTATION_ROUTE_CATALOG.settingsProviders}>Manage connections</Link>
          </Button>
        </div>
      </div> : <p>Select a provider to review its impact and verification target.</p>}
    </div>
    <PausedConnections />
    <p className="text-xs text-muted-foreground">Workspace tools have their own targets. Check each connection before making changes, then refresh provider health.</p>
    <WorkflowJumps label="Provider recovery tools" destinations={{
      "provider-activation": "Activation and failover", "provider-routing": "Routing and limits",
      "provider-accounting": "Provider accounting", "provider-symbols": "Symbol registry"
    }} />
  </section>;
}
