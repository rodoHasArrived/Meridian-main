// Explains the panel in focus: what context it uses and from where, what it shares, what it cannot
// do, and who may read it.
import { PanelRightClose, PanelRightOpen } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { dimensionLabel, type PanelCapability } from "./catalog";
import { describeContext, type ResolvedPanelContext } from "./context";
import { contextStateLabel, isOwnSelection } from "./panel-frame";
import { humanize } from "./content";
import type { ContextDimension, PanelGroup, PanelInstance } from "./model";

export interface InspectedPanel {
  panel: PanelInstance;
  title: string;
  capability: PanelCapability | null;
  group: PanelGroup | null;
  resolved: ResolvedPanelContext;
  followers: string[];
}

export function WorkspaceInspector({ inspected, collapsed, onToggle, onEditContext }: {
  inspected: InspectedPanel | null;
  collapsed: boolean;
  onToggle(): void;
  onEditContext(dimension: ContextDimension): void;
}) {
  if (collapsed) {
    return (
      <aside className="shrink-0 border-l border-border bg-secondary/40 p-1" aria-label="Panel details">
        <Button type="button" size="icon" variant="ghost" aria-expanded={false} aria-label="Show panel details" title="Show panel details" onClick={onToggle}>
          <PanelRightOpen className="h-4 w-4" aria-hidden="true" />
        </Button>
      </aside>
    );
  }
  return (
    <aside className="flex w-72 shrink-0 flex-col gap-4 overflow-auto border-l border-border p-3 text-sm" aria-label="Panel details">
      <div className="flex items-center justify-between gap-2">
        <h3 className="font-semibold text-foreground">{inspected?.title ?? "Panel details"}</h3>
        <Button type="button" size="icon" variant="ghost" aria-expanded aria-label="Hide panel details" title="Hide panel details" onClick={onToggle}>
          <PanelRightClose className="h-4 w-4" aria-hidden="true" />
        </Button>
      </div>
      {!inspected ? <p className="text-muted-foreground">Select a panel to see what it uses.</p> : (
        <>
          {inspected.capability ? <p className="text-muted-foreground">{inspected.capability.description}</p> : null}
          <section aria-label="Context in use" className="space-y-2">
            <h4 className="text-xs font-semibold text-muted-foreground">Context</h4>
            <ul className="space-y-2">
              {inspected.resolved.dimensions.filter((entry) => !isOwnSelection(entry, inspected.capability)).map((entry) => (
                <li key={entry.dimension} className="space-y-0.5">
                  <div className="flex items-center justify-between gap-2">
                    <Badge variant={entry.state === "unresolved" ? "danger" : "outline"}>{contextStateLabel(entry, inspected.group)}</Badge>
                    <Button type="button" size="sm" variant="ghost" aria-label={`Change ${dimensionLabel(entry.dimension).toLowerCase()}`} onClick={() => onEditContext(entry.dimension)}>Change</Button>
                  </div>
                  <p className="text-xs text-foreground">{describeContext(entry, inspected.group)}</p>
                </li>
              ))}
            </ul>
          </section>
          {inspected.capability ? <CapabilityDetails inspected={inspected} capability={inspected.capability} /> : null}
        </>
      )}
    </aside>
  );
}

function CapabilityDetails({ inspected, capability }: { inspected: InspectedPanel; capability: PanelCapability }) {
  const names = (dimensions: ContextDimension[]) => dimensions.map((dimension) => dimensionLabel(dimension)).join(", ");
  return (
    <dl className="space-y-2 text-xs">
      <Detail label="Shares" value={capability.emitsSelections.length ? names(capability.emitsSelections) : "Nothing"} />
      {capability.emitsSelections.length ? <Detail label="Panels that follow it" value={inspected.followers.length ? inspected.followers.join(", ") : "None"} /> : null}
      {capability.limitations.map((limitation) => <Detail key={limitation} label="Limit" value={limitation} />)}
      <Detail label="Authority" value="Reads only. It cannot place orders, post or approve." />
      <Detail label="Needs one of these permissions" value={capability.readPermissions.map(humanize).join(", ")} />
    </dl>
  );
}

function Detail({ label, value }: { label: string; value: string }) {
  return <div><dt className="text-muted-foreground">{label}</dt><dd className="text-foreground">{value}</dd></div>;
}
