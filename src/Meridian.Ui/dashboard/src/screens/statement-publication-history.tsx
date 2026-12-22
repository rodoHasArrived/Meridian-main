import { useState } from "react";
import { FinancialValue } from "@/components/meridian/financial-value";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { useRequestLifecycle } from "@/hooks/use-request-lifecycle";
import { bankStatementPublications, publicationPageSize, type StatementDelivery } from "@/lib/api/bank-statement-publications.api";
import { ApiError } from "@/lib/api-errors";
import { formatEnumLabel } from "@/lib/display-labels";
import { VALUE_STATE_LABELS } from "@/lib/format";

const columns: DenseDataTableColumn<StatementDelivery>[] = [
  { id: "statement", label: "Statement", rowHeader: true, render: r => <>{r.statementDate} · Rev {r.revision}</> },
  { id: "channel", label: "Source", render: r => formatEnumLabel(r.channel, VALUE_STATE_LABELS.unavailable) },
  { id: "status", label: "Publication", render: r => formatEnumLabel(r.status, VALUE_STATE_LABELS.unavailable) },
  { id: "received", label: "Received", numeric: true, render: r => r.counts.received },
  { id: "accepted", label: "Accepted", numeric: true, render: r => r.counts.accepted },
  { id: "duplicates", label: "Duplicates", numeric: true, render: r => r.counts.duplicates },
  { id: "quarantined", label: "Quarantined", numeric: true, render: r => r.counts.quarantined },
  { id: "excluded", label: "Excluded", numeric: true, render: r => r.counts.excluded },
  { id: "balance", label: "Closing balance", numeric: true, render: r => r.closingBalance == null
    ? VALUE_STATE_LABELS.unavailable
    : <FinancialValue value={r.closingBalance} currency={r.currency} condition="provisional" reason="Bank evidence pending ledger reconciliation." decimals={6} inspectionLabel="Closing balance" /> }
];

function validDelivery(run: StatementDelivery, accountId: string) {
  const counts = run.counts;
  return run.accountId === accountId && Boolean(run.runId) && Number.isSafeInteger(run.version) && run.version > 0 &&
    (run.status !== "Published" || Boolean(run.batchId && run.receiptId)) && counts &&
    [counts.received, counts.accepted, counts.duplicates, counts.quarantined, counts.excluded].every(n => Number.isSafeInteger(n) && n >= 0)
    && counts.received === counts.accepted + counts.duplicates + counts.quarantined + counts.excluded;
}

export function StatementPublicationHistory({ accountId, service = bankStatementPublications }: {
  accountId: string;
  service?: typeof bankStatementPublications;
}) {
  const [page, setPage] = useState<{ rows: StatementDelivery[]; offset: number }>();
  const [selection, select] = useState<string>();
  const [reason, setReason] = useState("");
  const { status, start, finish, succeed, fail } = useRequestLifecycle({
    operation: "bank-statement-publications", runningMessage: "Checking bank statements…", successMessage: "Bank statement history loaded."
  });
  const current = page?.rows.find(r => r.runId === selection);
  const busy = status.inFlight;
  const load = async (offset: number, retry?: StatementDelivery) => {
    const token = start({ busyMode: "drop" });
    if (!token) return;
    try {
      if (retry) {
        const result = await service.retry(retry, reason, token.signal);
        if (!validDelivery(result, accountId) || result.runId !== retry.runId) throw new Error("Unconfirmed recovery.");
      }
      const rows = await service.list(accountId, offset, token.signal);
      if (!token.isCurrent()) return;
      if (!Array.isArray(rows) || rows.some(row => !validDelivery(row, accountId))) throw new Error("Incomplete bank statement history.");
      setPage({ rows, offset });
      select(retry?.runId);
      setReason("");
      succeed(token);
    } catch (error) {
      if (!token.isCurrent()) return;
      setPage(undefined);
      select(undefined);
      setReason("");
      const message = error instanceof ApiError && error.status === 403
        ? "Check your permissions for this bank account."
        : retry ? "The recovery outcome is unconfirmed. Reload the statement history before retrying."
          : "Statement history is unavailable. Check your connection and reload.";
      fail(token, new Error(message), { message, retry: false });
    } finally {
      finish(token);
    }
  };
  return <section className="space-y-3" aria-label="Bank statement delivery">
    <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => void load(0)}>
      {page ? "Refresh bank statement history" : "Load bank statement history"}
    </Button>
    {busy && <p role="status">{status.message}</p>}
    {status.phase === "failed" && <p role="alert">{status.message}</p>}
    {page && <>
      <DenseDataTable columns={columns} rows={page.rows} ariaLabel="Statement delivery history"
        caption="Select a statement for its receipt, mapping and recovery options." getRowId={r => r.runId}
        selectedRowId={current?.runId} getRowSelectAriaLabel={r => "Inspect statement delivery " + r.runId}
        onRowSelect={r => { if (!busy) { select(r.runId); setReason(""); } }}
        emptyText="No deliveries on this page." />
      <div className="flex gap-2">
        <Button type="button" size="sm" variant="outline" disabled={busy || page.offset === 0}
          onClick={() => void load(page.offset - publicationPageSize)}>Newer statements</Button>
        <Button type="button" size="sm" variant="outline" disabled={busy || page.rows.length < publicationPageSize}
          onClick={() => void load(page.offset + publicationPageSize)}>Older statements</Button>
      </div>
    </>}
    {current && <div className="space-y-2 text-sm">
      <p>Profile {current.profileId} · Version {current.profileVersion}</p>
      <p className="break-all">File digest {current.sourceDigest}</p>
      {current.receiptId && <p className="break-all">Receipt {current.receiptId} · Batch {current.batchId}</p>}
      {current.replacesBatchId && <p className="break-all">Replaces batch {current.replacesBatchId}</p>}
      {current.status === "ReviewOnly" && <p>Resolve excluded or quarantined rows before using this statement as closing evidence.</p>}
      {current.status === "Conflict" && <p>Another delivery claims this revision. Verify the correction with the bank.</p>}
      {(current.status === "Staged" || current.status === "Retryable") && <>
        <p>Retry from the retained file and reviewed mapping. Resume any interrupted reconciliation after publication.</p>
        <label className="block">Reason for retry
          <Input value={reason} maxLength={500} disabled={busy} onChange={event => setReason(event.target.value)} />
        </label>
        <Button type="button" size="sm" disabled={busy || !reason.trim()} onClick={() => void load(0, current)}>Retry publication</Button>
      </>}
    </div>}
  </section>;
}
