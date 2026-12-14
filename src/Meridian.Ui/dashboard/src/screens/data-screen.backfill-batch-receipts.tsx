import { useId, useMemo, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { BackfillSessionEvidence } from "@/screens/data-screen.backfill-session-evidence";
import { BackfillAttribution, retainedSourceRows } from "@/screens/data-screen.backfill-attribution";
import type { BackfillBatchReceipt, BackfillBatchReceiptSummary, BackfillRoutingAttempt } from "@/types";

type Receipt = BackfillBatchReceipt | BackfillBatchReceiptSummary;

const receiptColumns: DenseDataTableColumn<Receipt>[] = [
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
      const showIntervalStatus = intervalStatus || /^(minute|hour|[0-9]+(?:min|hour|m|h)$)/i.test(receipt.granularity);
      return <>{receipt.status}<div className="text-xs">
        {received} observed sessions · {expected == null ? "Expected count unknown" : `${expected} expected`}
      </div>
      {showIntervalStatus && <div className="text-xs">Intraday intervals: {intervalStatus?.toLowerCase() ?? "unknown"}</div>}</>;
    }
  }
];

export function BackfillBatchReceipts({ receipts, attempts, executionId }: {
  receipts: Receipt[];
  attempts?: BackfillRoutingAttempt[];
  executionId?: string;
}) {
  const [open, setOpen] = useState(false);
  const [selectedRevision, setSelectedRevision] = useState<string | null>(null);
  const selected = receipts.find(receipt => receipt.revisionId === selectedRevision);
  const inspectorId = useId();
  const origin = useRef<HTMLButtonElement | null>(null);
  const sourceRows = useMemo(() => retainedSourceRows(receipts), [receipts]);
  const columns: DenseDataTableColumn<Receipt>[] = [...receiptColumns, {
    id: "evidence", label: "Evidence", render: receipt => <div className="space-y-1">
      <div>{receipt.rowCount} rows</div>
      <Button type="button" size="sm" variant="outline"
        aria-label={`Inspect sessions for ${receipt.instrument}, ${receipt.servingProvider ?? "unknown provider"}, revision ${receipt.revisionId}`}
        aria-expanded={selectedRevision === receipt.revisionId}
        aria-controls={selectedRevision === receipt.revisionId ? inspectorId : undefined}
        onClick={event => {
          origin.current = event.currentTarget;
          setSelectedRevision(selectedRevision === receipt.revisionId ? null : receipt.revisionId);
        }}>Inspect sessions</Button>
    </div>
  }];

  return <div className="mt-4 space-y-2">
    <BackfillAttribution sources={sourceRows} attempts={attempts ?? []} />
    {receipts.length > 0 ? <details className="rounded border border-border p-3" onToggle={event => {
      setOpen(event.currentTarget.open);
      if (!event.currentTarget.open) setSelectedRevision(null);
    }}>
      <summary className="cursor-pointer text-sm font-semibold">Retained batch receipts ({receipts.length})</summary>
      {open && <>
        <div className="mt-2 max-h-72 overflow-auto">
          <DenseDataTable columns={columns} rows={receipts} getRowId={receipt => receipt.revisionId}
            ariaLabel="Backfill batch evidence" emptyText="No retained batch receipts." />
        </div>
        {selected && <div id={inspectorId}>
          <BackfillSessionEvidence key={`${executionId ?? ""}/${selected.revisionId}`} receipt={selected}
            executionId={executionId} onClose={() => {
              setSelectedRevision(null);
              origin.current?.focus();
            }} />
        </div>}
      </>}
    </details> : null}
  </div>;
}
