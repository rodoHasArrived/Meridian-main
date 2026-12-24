import { useState } from "react";
import { FinancialValue } from "@/components/meridian/financial-value";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { useRequestLifecycle } from "@/hooks/use-request-lifecycle";
import { bankStatementPublications, publicationPageSize, type StatementDelivery } from "@/lib/api/bank-statement-publications.api";
import { isIsoDate } from "@/lib/reporting-periods";
import { parseExactDecimal, subtractExactDecimals } from "@/lib/exact-financial-value";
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
  return run.accountId === accountId && Boolean(run.runId?.trim()) && isIsoDate(run.statementDate) &&
    Number.isSafeInteger(run.revision) && run.revision > 0 && /^[A-Z]{3}$/.test(run.currency) &&
    Boolean(run.profileId?.trim() && run.sourceDigest?.trim()) && Number.isSafeInteger(run.profileVersion) && run.profileVersion > 0 &&
    (run.closingBalance == null || (typeof run.closingBalance === "string" && parseExactDecimal(run.closingBalance) !== null)) && Number.isSafeInteger(run.version) && run.version > 0 &&
    (run.status !== "Published" || Boolean(run.batchId?.trim() && run.receiptId?.trim())) && counts &&
    [counts.received, counts.accepted, counts.duplicates, counts.quarantined, counts.excluded].every(n => Number.isSafeInteger(n) && n >= 0)
    && counts.received === counts.accepted + counts.duplicates + counts.quarantined + counts.excluded;
}

export function StatementPublicationHistory({ accountId, service = bankStatementPublications }: {
  accountId: string;
  service?: typeof bankStatementPublications;
}) {
  return <AccountHistory key={accountId} accountId={accountId} service={service} />;
}

function AccountHistory({ accountId, service }: { accountId: string; service: typeof bankStatementPublications }) {
  const [pinned, setPinned] = useState<StatementDelivery>();
  const [page, setPage] = useState<{ rows: StatementDelivery[]; offset: number }>();
  const [selection, select] = useState<string>();
  const [reason, setReason] = useState("");
  const { status, start, finish, succeed, fail } = useRequestLifecycle({
    operation: "bank-statement-publications", runningMessage: "Checking bank statements…", successMessage: "Bank statement history loaded."
  });
  const current = page?.rows.find(r => r.runId === selection);
  const busy = status.inFlight;
  const load = async (offset: number, retry?: StatementDelivery, paging = false) => {
    const token = start({ busyMode: "drop" });
    if (!token) return;
    if (!paging) setPinned(undefined);
    try {
      if (retry) {
        const result = await service.retry(retry, reason, token.signal);
        if (!validDelivery(result, accountId) || result.runId !== retry.runId) throw new Error("Unconfirmed recovery.");
      }
      const rows = await service.list(accountId, offset, token.signal);
      if (!token.isCurrent()) return;
      if (!Array.isArray(rows) || rows.some(row => !validDelivery(row, accountId)) || new Set(rows.map(row => row.runId)).size !== rows.length) throw new Error("Incomplete bank statement history.");
      setPage({ rows, offset });
      select(retry?.runId);
      setReason("");
      succeed(token);
    } catch (error) {
      if (!token.isCurrent()) return;
      setPinned(undefined);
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
          onClick={() => void load(page.offset - publicationPageSize, undefined, true)}>Newer statements</Button>
        <Button type="button" size="sm" variant="outline" disabled={busy || page.rows.length < publicationPageSize}
          onClick={() => void load(page.offset + publicationPageSize, undefined, true)}>Older statements</Button>
      </div>
    </>}
    {pinned && <div className="flex flex-wrap items-center gap-2 text-sm">
      <p>Comparing {pinned.statementDate} · Rev {pinned.revision} · {pinned.currency}. Select another published revision.</p>
      <Button type="button" size="sm" variant="ghost" onClick={() => setPinned(undefined)}>Clear comparison</Button>
    </div>}
    {pinned && current && current.runId !== pinned.runId &&
      <StatementComparison first={pinned} second={current} />}
    {current && <div className="space-y-2 text-sm">
      {!pinned && current.status === "Published" &&
        <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => setPinned(current)}>Compare revisions</Button>}
      <p>Profile {current.profileId} · Version {current.profileVersion}</p>
      <p className="break-all">File digest {current.sourceDigest}</p>
      {current.receiptId && <p className="break-all">Receipt {current.receiptId} · Batch {current.batchId}</p>}
      {current.replacesBatchId && <p className="break-all">Replaces batch {current.replacesBatchId}</p>}
      {current.status === "ReviewOnly" && <p>Resolve excluded or quarantined rows before using this statement as closing evidence.</p>}
      {current.status === "Conflict" && <p>{current.failureCode === "MinorCurrencyUnit"
        ? "This file states amounts in a minor unit such as pence, so nothing was published. Ask the bank for a statement in the account currency."
        : "Another delivery claims this revision. Verify the correction with the bank."}</p>}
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

/** A comparison of retained receipts. No row identities or contents are projected by this endpoint. */
function StatementComparison({ first, second }: { first: StatementDelivery; second: StatementDelivery }) {
  if (first.accountId !== second.accountId || first.statementDate !== second.statementDate || first.currency !== second.currency
    || second.status !== "Published" || first.revision === second.revision || first.batchId === second.batchId
    || first.receiptId === second.receiptId) {
    return <p role="status">Incompatible statements. Choose distinct published revisions for the same account, statement date and currency.</p>;
  }
  const [prior, later] = first.revision < second.revision ? [first, second] : [second, first];
  const change = subtractExactDecimals(later.closingBalance, prior.closingBalance);
  const fields: [string, (row: StatementDelivery) => string | number | null | undefined][] = [
    ["Closing balance", row => row.closingBalance],
    ["Received", row => row.counts.received], ["Accepted", row => row.counts.accepted],
    ["Duplicates", row => row.counts.duplicates], ["Quarantined", row => row.counts.quarantined],
    ["Excluded", row => row.counts.excluded], ["Source", row => formatEnumLabel(row.channel, VALUE_STATE_LABELS.unavailable)],
    ["Mapping", row => `${row.profileId} · v${row.profileVersion}`], ["File digest", row => row.sourceDigest],
    ["Run", row => row.runId], ["Receipt", row => row.receiptId], ["Batch", row => row.batchId],
    ["Replaces batch", row => row.replacesBatchId]
  ];
  return <section className="space-y-2 text-sm" aria-label="Statement revision comparison">
    <h4 className="break-words font-semibold">Published revisions · {later.accountId} · {later.statementDate} · {later.currency}</h4>
    <p role="status">Closing balance change · {change == null ? VALUE_STATE_LABELS.unavailable : `${change} ${later.currency}`}</p>
    <DenseDataTable ariaLabel="Retained statement metadata" rows={fields} getRowId={field => field[0]}
      columns={[
        { id: "field", label: "Field", rowHeader: true, render: ([name]) => name },
        ...[prior, later].map((row, index) => ({
          id: row.runId, label: `${index === 0 ? "Prior" : "Later"} · Rev ${row.revision}`,
          className: "max-w-xs whitespace-normal break-all tabular-nums",
          render: ([, read]: typeof fields[number]) => read(row) ?? VALUE_STATE_LABELS.unavailable
        }))
      ]} emptyText="Statement metadata unavailable" />
    <p className="text-xs text-muted-foreground">Row differences unavailable. Retained receipts provide counts and balances only.</p>
  </section>;
}
