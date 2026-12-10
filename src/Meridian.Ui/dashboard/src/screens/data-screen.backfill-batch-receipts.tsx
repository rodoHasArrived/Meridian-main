import { useMemo, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { BackfillAttribution, retainedSourceRows } from "@/screens/data-screen.backfill-attribution";
import type { BackfillBatchReceipt, BackfillBatchReceiptSummary, BackfillRoutingAttempt } from "@/types";

const receiptColumns: DenseDataTableColumn<BackfillBatchReceipt | BackfillBatchReceiptSummary>[] = [
  {
    id: "instrument", label: "Instrument", rowHeader: true, render: receipt => <>
      {receipt.instrument} · {receipt.granularity}
      <div className="text-xs font-normal">{receipt.from ?? "Earliest available"} to {receipt.to ?? "Latest available"}</div>
    </>
  },
  {
    id: "provider", label: "Serving provider", render: receipt => <>
      {receipt.servingProvider ?? "Unknown"}
      {receipt.servingProvider !== receipt.requestedProvider ? <div className="text-xs text-muted-foreground">
        Requested {receipt.requestedProvider}
      </div> : null}
    </>
  },
  {
    id: "coverage", label: "Coverage", render: receipt => {
      const [received, expected] = "receivedSessionCount" in receipt
        ? [receipt.receivedSessionCount, receipt.expectedSessionCount]
        : [receipt.receivedSessions.length, receipt.expectedSessions?.length];
      const intervalStatus = "receivedSessionCount" in receipt
        ? receipt.intradayCoverageStatus
        : receipt.intradayCoverage?.status;
      const granularity = receipt.granularity.toLowerCase();
      const showIntervalStatus = intervalStatus || /^(minute|hour|[0-9]+(?:min|hour|m|h)$)/.test(granularity);
      return <>{receipt.status}<div className="text-xs">
        {expected == null ? `${received} observed` : `${received} / ${expected}`} sessions
      </div>
      {showIntervalStatus && <div className="text-xs">Intraday intervals: {intervalStatus?.toLowerCase() ?? "unknown"}</div>}</>;
    }
  },
  {
    id: "evidence", label: "Evidence", render: receipt => <details>
      <summary className="cursor-pointer">{receipt.rowCount} rows</summary>
      <dl className="mt-1 space-y-1 text-xs">
        <div><dt>Calendar</dt><dd>{receipt.calendar ?? "Unknown"}</dd></div>
        <div><dt>Revision</dt><dd className="break-all font-mono">{receipt.revisionId}</dd></div>
        <div><dt>Content hash</dt><dd className="break-all font-mono">{receipt.contentHash}</dd></div>
      </dl>
    </details>
  }
];

export function BackfillBatchReceipts({ receipts, attempts }: {
  receipts: (BackfillBatchReceipt | BackfillBatchReceiptSummary)[];
  attempts?: BackfillRoutingAttempt[];
}) {
  const [open, setOpen] = useState(false);
  const sourceRows = useMemo(() => retainedSourceRows(receipts), [receipts]);
  return <div className="mt-4 space-y-2">
    <BackfillAttribution sources={sourceRows} attempts={attempts ?? []} />
    {receipts.length > 0 ? <details className="rounded border border-border p-3" onToggle={event => setOpen(event.currentTarget.open)}>
      <summary className="cursor-pointer text-sm font-semibold">Retained batch receipts ({receipts.length})</summary>
      {open ? <div className="mt-2 max-h-72 overflow-auto">
        <DenseDataTable columns={receiptColumns} rows={receipts} getRowId={receipt => receipt.revisionId}
          ariaLabel="Backfill batch evidence" emptyText="No retained batch receipts." />
      </div> : null}
    </details> : null}
  </div>;
}
