import { DenseRowDetailPanel } from "@/components/meridian/dense-row-detail-accessibility";
import { DenseDataTable, EntitySummary } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import type { StrategyDiffDetailState } from "./strategy-screen.view-model";

export function StrategyDiffDetailPanel({
  id,
  detail,
  emptyText
}: {
  id: string;
  detail: StrategyDiffDetailState | null;
  emptyText: string;
}) {
  if (!detail) {
    return (
      <div
        id={id}
        role="status"
        className="row-detail-panel h-fit min-w-0 border-dashed text-sm text-muted-foreground"
      >
        {emptyText}
      </div>
    );
  }

  return (
    <DenseRowDetailPanel id={detail.panelId} ariaLabel={detail.ariaLabel} className="min-w-0">
      <EntitySummary
        eyebrow={detail.eyebrow}
        title={detail.title}
        subtitle={detail.subtitle}
        description={detail.description}
        fields={detail.fields}
        ariaLabel={`${detail.title} snapshot details`}
        status={<Badge variant={detail.statusVariant}>{detail.statusLabel}</Badge>}
      />
      {detail.observations && (
        <DenseDataTable
          ariaLabel="Retained position observations"
          tableClassName="table-fixed"
          columns={[
            { id: "field", label: "Field", rowHeader: true, render: row => <span className="whitespace-normal">{row.label}</span> },
            { id: "base", label: "Base", align: "right", className: "font-mono", render: row => <span className="whitespace-normal [overflow-wrap:anywhere]">{row.base}</span> },
            { id: "target", label: "Target", align: "right", className: "font-mono", render: row => <span className="whitespace-normal [overflow-wrap:anywhere]">{row.target}</span> }
          ]}
          rows={detail.observations}
          getRowId={row => row.label}
          emptyText="Position evidence unavailable."
        />
      )}
    </DenseRowDetailPanel>
  );
}
