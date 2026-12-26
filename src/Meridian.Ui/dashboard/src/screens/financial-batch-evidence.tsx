import { useEffect, useRef, useState } from "react";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { financialBatchApi, type BatchRow, type BatchRows, type BatchSource, type FinancialBatch } from "@/lib/api/financial-batches.api";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";

export function FinancialBatchEvidence({ source, batch }: { source: BatchSource; batch: FinancialBatch }) {
  const [page, setPage] = useState<BatchRows>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const current = useRef<AbortController | null>(null);
  useEffect(() => () => current.current?.abort(), []);

  async function load(offset: number) {
    current.current?.abort();
    const controller = new AbortController();
    current.current = controller;
    setBusy(true);
    setError("");
    try {
      const rows = await financialBatchApi.rows(source, batch, offset, controller.signal);
      if (!controller.signal.aborted) setPage(rows);
    } catch (failure) {
      if (!controller.signal.aborted) setError(describeApiError(failure, "Refresh the batch to inspect its rows.").summary);
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  return <div className="flex min-w-0 flex-col gap-3 text-sm">
    {batch.segments.length > 0 && <>
      <TableWorkbench<FinancialBatch["segments"][number]>
        getRowId={s => s.id} ariaLabel="Statement segments" emptyText="No segments staged"
        sourceDescription="Retained deliveries and their declared dates" workbenchId="statement-batch-segments" sourceKey={`${batch.batchId}-${batch.version}`} rows={batch.segments} maxVisibleRows={null}
        columns={[
          { id: "file", label: "Source", render: s => <span className="break-all">{s.name}</span>, exportValue: s => s.name },
          { id: "dates", label: "Inclusive dates", render: s => `${s.start} – ${s.end}`, exportValue: s => `${s.start} – ${s.end}` },
          { id: "state", label: "Status", render: s => s.replacedBy ? "Replaced" : "Active", exportValue: s => s.replacedBy ? "Replaced" : "Active" },
          { id: "rows", label: "Rows", render: s => s.records, exportValue: s => s.records },
          { id: "mapping", label: "Connector and mapping", render: s => <>{s.connectorId} · {s.mappingProfileId || "Built in"}</>, exportValue: s => s.mappingRevision },
          { id: "origin", label: "Delivery", render: s => s.provider ? <>{s.pages} pages · {formatTimestamp(s.provider.retrievedAt)}</> : "File", exportValue: s => s.provider?.scheduleId ?? "File" }
        ]} />
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" size="sm" variant="outline" busy={busy} onClick={() => void load(0)}>Inspect source rows</Button>
        {page && <>
          <p role="status">{page.offset + 1}–{page.offset + page.rows.length} of {page.total} rows in active segments</p>
          <Button size="sm" type="button" variant="outline" disabled={busy || page.offset === 0}
            onClick={() => void load(Math.max(0, page.offset - 50))}>Previous rows</Button>
          <Button size="sm" type="button" variant="outline" disabled={busy || page.offset + page.rows.length >= page.total}
            onClick={() => void load(page.offset + 50)}>Next rows</Button>
        </>}
      </div>
      {error && <StatusBanner role="alert" tone="danger" title={error} />}
      {page && <TableWorkbench<BatchRow> sourceDescription="Current page of original and excluded source rows" workbenchId="statement-batch-rows" sourceKey={`${batch.batchId}-${batch.version}-${page.offset}`}
        getRowId={r => JSON.stringify([r.segmentId, r.number])} ariaLabel="Source row selection" emptyText="No rows in this page"
        rows={page.rows} maxVisibleRows={null}
        columns={[
          { id: "row", label: "File and row", render: r => <>{batch.segments.find(s => s.id === r.segmentId)?.name} · {r.number}</>, exportValue: r => `${r.segmentId} / ${r.number}` },
          { id: "status", label: "Outcome", render: r => r.outcome, exportValue: r => r.outcome },
          { id: "date", label: "Date", render: r => r.record.tradeDate, exportValue: r => r.record.tradeDate },
          { id: "type", label: "Activity", render: r => r.record.activityType, exportValue: r => r.record.activityType },
          { id: "cash", label: "Net cash", render: r => `${r.record.cashAmount} ${r.record.currency}`, exportValue: r => `${r.record.cashAmount} ${r.record.currency}` },
          { id: "quantity", label: "Quantity", render: r => r.record.symbol ? `${r.record.quantity} ${r.record.symbol}` : VALUE_STATE_LABELS.notApplicable, exportValue: r => r.record.quantity },
          { id: "id", label: "Provider and lineage", render: r => <details className="max-w-72 whitespace-normal break-all">
            <summary className="cursor-pointer">{r.record.externalTransactionId || "No provider ID"}</summary>
            <p>{r.record.description || "No description"}</p>
            {r.economicId && <p>Event {r.economicId}</p>}{r.revisionId && <p>Revision {r.revisionId}</p>}
            {r.priorRevision && <p>Changes {r.priorRevision}</p>}{r.reverses && <p>Reverses {r.reverses}</p>}
          </details>, exportValue: r => r.economicId ?? "" }
        ]} />}
    </>}
    <details className="break-all border-t pt-2 text-xs">
      <summary className="cursor-pointer font-semibold">Review history and evidence references</summary>
      <ol className="mt-2 flex flex-col gap-1">
        {batch.history.map(h => <li key={h.version}>{formatTimestamp(h.at)} · {h.actor} · {h.action} · {h.status} · v{h.version}
          {h.evidence && <span className="font-mono"> · {h.evidence}</span>}</li>)}
      </ol>
      {batch.reviews.map(r => <p key={r.candidateId}>{formatTimestamp(r.at)} · {r.actor} · {r.decision} · {r.rationale}</p>)}
      {batch.segments.map(s => <div key={s.id} className="mt-2 font-mono">
        <p>{s.name} · {formatTimestamp(s.stagedAt)} · {s.id}</p>
        <p>Source {s.sourceDigest}</p><p>Canonical {s.canonicalDigest}</p><p>Mapping {s.mappingRevision}</p>
        {s.replacedBy && <p>Replaced by {s.replacedBy}</p>}
      </div>)}
      {batch.assessment && <p className="mt-2 font-mono">Population {batch.assessment.populationId}</p>}
    </details>
  </div>;
}
