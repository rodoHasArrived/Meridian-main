import { Badge } from "@/components/ui/badge";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { ownershipPathEdges } from "./ownership-graph-layout";
import type { FamilyOfficeOwnershipEdge, FamilyOfficeOwnershipGraphViewModel } from "./family-office-screen.view-model";

/** Keep every retained reference available beside the canonical graph, including missing endpoints. */
export function FamilyOfficeRelationshipTable({ graph, scopeKey = "" }: { graph: FamilyOfficeOwnershipGraphViewModel; scopeKey?: string }) {
  const highlighted = ownershipPathEdges(graph.selectedNodeId, graph.edges);
  const labels = new Map(graph.nodes.map((node) => [node.id, node.label]));
  const missing = graph.edges.filter((edge) => !labels.has(edge.fromId) || !labels.has(edge.toId));
  const source = (edge: FamilyOfficeOwnershipEdge) => labels.get(edge.fromId) ?? `Unavailable node: ${edge.fromId}`;
  const target = (edge: FamilyOfficeOwnershipEdge) => labels.get(edge.toId) ?? `Unavailable node: ${edge.toId}`;
  const percent = (edge: FamilyOfficeOwnershipEdge) => edge.relationshipType === "Owns"
    ? edge.ownershipPercent == null || !Number.isFinite(edge.ownershipPercent) ? VALUE_STATE_LABELS.unavailable : `${edge.ownershipPercent}%`
    : "Not a legal ownership percentage";
  const columns: TableWorkbenchColumn<FamilyOfficeOwnershipEdge>[] = [
    { id: "source-target", label: "Source → target", wrap: true, render: edge => <span>{source(edge)} → {target(edge)}<span className="mt-1 block text-muted-foreground">{edge.id}</span></span>, exportValue: edge => `${source(edge)} → ${target(edge)}`, sortValue: source },
    { id: "relationship", label: "Relationship", render: edge => <span>{edge.relationshipType}{highlighted.has(edge.id) ? <Badge variant="outline" className="ml-2">Connected path</Badge> : null}</span>, exportValue: edge => edge.relationshipType, sortValue: edge => edge.relationshipType },
    { id: "percent", label: "Legal ownership", render: percent, exportValue: percent },
    { id: "from", label: "Effective from", render: edge => edge.effectiveFrom || VALUE_STATE_LABELS.unavailable, exportValue: edge => edge.effectiveFrom ?? "", sortValue: edge => edge.effectiveFrom ?? "" },
    { id: "to", label: "Effective to", render: edge => edge.effectiveTo || "No end date retained", exportValue: edge => edge.effectiveTo ?? "", sortValue: edge => edge.effectiveTo ?? "" },
    { id: "document", label: "Source document", priority: "medium", render: edge => edge.sourceDocumentId || VALUE_STATE_LABELS.unavailable, exportValue: edge => edge.sourceDocumentId ?? "" },
    { id: "notes", label: "Notes", priority: "low", wrap: true, render: edge => edge.notes || VALUE_STATE_LABELS.unavailable, exportValue: edge => edge.notes ?? "" },
    { id: "source-id", label: "Source node ID", defaultHidden: true, render: edge => edge.fromId, exportValue: edge => edge.fromId },
    { id: "target-id", label: "Target node ID", defaultHidden: true, render: edge => edge.toId, exportValue: edge => edge.toId },
    { id: "relationship-id", label: "Relationship ID", defaultHidden: true, render: edge => edge.id, exportValue: edge => edge.id }
  ];
  return <section className="flex flex-col gap-2" data-testid="family-office-relationship-evidence" aria-label="Retained relationship evidence">
    <p className="text-xs text-muted-foreground">Relationships as of {graph.asOfDate || VALUE_STATE_LABELS.unavailable}. Percentages describe individual legal ownership links; other associations do not establish legal title.</p>
    {missing.length ? <p role="status" className="text-sm text-warning">{missing.length} retained relationships have unavailable endpoints. Their exact references remain in this table.</p> : null}
    <TableWorkbench workbenchId="family-office-relationship-evidence" sourceKey={`${scopeKey}:${graph.asOfDate || "undated"}`}
      columns={columns} rows={graph.edges} getRowId={edge => edge.id}
      getRowClassName={edge => highlighted.has(edge.id) ? "bg-primary/5" : ""}
      getSearchText={edge => `${source(edge)} ${target(edge)} ${edge.id} ${edge.relationshipType} ${edge.sourceDocumentId ?? ""} ${edge.notes ?? ""}`}
      ariaLabel="Recorded ownership relationships" tableId="recorded-ownership-relationships"
      sourceDescription="Retained family-office relationships and asset associations"
      exportLabel="Export supplied relationships CSV" exportContext={{ "Ownership structure as of": graph.asOfDate || VALUE_STATE_LABELS.unavailable }}
      maxVisibleRows={null} emptyText="No relationships supplied. Unlinked records remain inspectable." />
  </section>;
}
