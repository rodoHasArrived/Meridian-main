import type { BondOpportunityChange } from "@/types/bond-opportunity.types";

/** What changed between two evaluations of the same criteria, with the server's reasons. */
export function BondOpportunityChanges({ joined, left, unresolved }: Record<"joined" | "left" | "unresolved", BondOpportunityChange[]>) {
  return <>
    <Changes title="Now qualify" empty="No bond newly qualifies." changes={joined} />
    <Changes title="No longer qualify" empty="No shortlisted bond dropped out." changes={left} />
    <Changes title="Can no longer be judged" empty="Every shortlisted bond could be judged." changes={unresolved} />
  </>;
}

function Changes({ title, empty, changes }: { title: string; empty: string; changes: BondOpportunityChange[] }) {
  return <div><h5 className="text-sm font-medium">{title} ({changes.length})</h5>{changes.length ? <ul className="space-y-1 text-xs">{changes.map((change) =>
    <li key={change.securityId}><strong>{change.displayName}</strong> <span className="break-all font-mono text-muted-foreground">{change.securityId}</span>
      <ul className="list-disc pl-4">{change.reasons.map((reason) => <li key={reason}>{reason}</li>)}</ul></li>)}</ul>
    : <p className="text-xs text-muted-foreground">{empty}</p>}</div>;
}
