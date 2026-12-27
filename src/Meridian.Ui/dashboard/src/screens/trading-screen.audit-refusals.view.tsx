import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { TimeText } from "@/components/ui/time-text";
import { pluralizeCount } from "@/lib/format";
import type { RefusalSummary } from "@/screens/trading-screen.audit-refusals";

/** Which limits stop orders most often, with the exact window the counts cover. */
export function RefusalsByRule({ summary }: { summary: RefusalSummary }) {
  if (!summary.from || !summary.to) return null;
  return <section aria-label="Refusals by rule" className="space-y-2 rounded-sm border border-border p-3">
    <h4 className="text-sm font-medium">Refusals by rule</h4>
    <p role="status" className="text-xs text-muted-foreground">
      Orders and changes refused from <TimeText value={summary.from} precision="second" /> to <TimeText value={summary.to} precision="second" />, in the entries loaded below.
      {summary.partial ? " Older matching entries were not loaded, so these counts are partial." : ""}
      {summary.withoutRule > 0 ? ` ${pluralizeCount(summary.withoutRule, "more order")} refused with no rule named.` : ""}
      {" "}An order stopped by several rules counts once for each. A refused change left its order as it was.
    </p>
    <DenseDataTable rows={summary.counts} getRowId={(row) => row.rule} maxVisibleRows={null} ariaLabel="Refused orders and changes by rule"
      emptyText="No refusal in this window names a rule."
      columns={[
        { id: "rule", label: "Rule", render: (row) => row.label },
        { id: "orders", label: "Orders refused", align: "right", className: "tabular-nums", render: (row) => row.orders },
        { id: "changes", label: "Changes refused", align: "right", className: "tabular-nums", render: (row) => row.changes }
      ]} />
  </section>;
}
