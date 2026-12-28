import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Link } from "react-router-dom";
import { formatTimestamp } from "@/lib/format";
import { WORKSTATION_ROUTE_CATALOG, workstationRouteWithQuery } from "@/lib/workspace";
import type { ProviderIntegrationReconciliationHandoffHistory as History } from "@/types";

/** The reviewed population may be a subset. Never total it or infer a zero from a missing observation. */
export function ProviderDeliveryHistory({ history }: { history: History }) {
  if (!history.records.length) return null;
  const groups = new Map<string, History["records"]>();
  for (const row of history.records) {
    const key = JSON.stringify([row.handoffId, row.syncRunId, row.destination?.name]);
    const bucket = groups.get(key) ?? [];
    bucket.push(row);
    groups.set(key, bucket);
  }
  return (
    <section aria-label="Delivery results" className="mt-4 grid gap-2">
      <h4 className="text-sm font-medium">Delivery results</h4>
      {Array.from(groups, ([key, rows]) => {
        const row = rows[0];
        const id = row.handoffId;
        const destination = row.destination;
        const cash = destination?.name === "Bank statement review" && row.internalAccountId;
        return (
          <details key={key} open={id === history.records[0].handoffId} className="border-t border-border py-2 text-xs">
            <summary className="cursor-pointer font-medium">
              {destination?.name ?? "Historical approval · consumption unknown"} · {formatTimestamp(row.requestedAt)} · {rows.length} rows
            </summary>
            <p className="mt-2 break-words text-muted-foreground">
              {row.requestedBy} · {row.syncRunId} · {row.approvalEvidenceId}
            </p>
            {cash ? <Link className="mt-2 inline-block text-primary underline"
              to={WORKSTATION_ROUTE_CATALOG.accountingStatementImport + "?" + new URLSearchParams({ inboxAccount: cash, delivery: id })}>
              Open bank statement review
            </Link> : destination ? <>
              <p className="my-2">Only approved observations appear here. These rows do not update portfolio totals.</p>
              <div className="max-h-64 overflow-auto">
                <DenseDataTable ariaLabel={"Reviewed positions " + id} rows={rows} getRowId={position => position.stagingRecordId}
                  emptyText="No reviewed positions." maxVisibleRows={null} columns={[
                    { id: "account", label: "Account", rowHeader: true, render: position => position.providerAccountId ?? position.internalAccountId },
                    { id: "security", label: "Security", render: position => position.internalSecurityId
                      ? <Link className="text-primary underline" to={workstationRouteWithQuery("accountingSecurityMaster",
                        { securityId: position.internalSecurityId })}>{position.internalSecurityId}</Link> : "Unresolved" },
                    { id: "asOf", label: "As of", render: position => position.destination?.asOfDate ?? "Unknown" },
                    { id: "quantity", label: "Quantity or face", numeric: true, render: position => position.destination?.quantity ?? "Unknown" },
                    { id: "row", label: "Source row", className: "font-mono", render: position => position.stagingRecordId }
                  ]} />
              </div>
            </> : <p>This record predates named destinations. Check the original account history.</p>}
          </details>
        );
      })}
    </section>
  );
}
