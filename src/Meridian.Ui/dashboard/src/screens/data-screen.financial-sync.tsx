import { BankAccessRenewal } from "./bank-access-renewal";
import { useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { formatEnumLabel } from "@/lib/display-labels";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { financialSync, type FinancialControl, type FinancialRun, type FinancialRunView } from "@/lib/api/financial-sync.api";
import { historySize, useFinancialSync, type SyncAction } from "./data-screen.financial-sync.view-model";

const label = (status: string) => formatEnumLabel(status, VALUE_STATE_LABELS.unavailable);
const verification = (status: string) => status === "Unavailable" ? "Unverified" : label(status);
const instant = (when: string | null | undefined) => when ? formatTimestamp(when) : VALUE_STATE_LABELS.unavailable;

const runs: DenseDataTableColumn<FinancialRun>[] = [
  { id: "when", label: "Started", rowHeader: true, render: r => instant(r.startedAt) },
  { id: "id", label: "Run ID", render: r => <span title={r.runId}>{r.runId.slice(0, 8)}</span> },
  { id: "status", label: "Run", render: r => label(r.status) },
  { id: "pages", label: "Pages", numeric: true, render: r => r.pageCount },
  { id: "rows", label: "Received", numeric: true, render: r => r.retrievalComplete ? r.counts.received : "Incomplete" },
  { id: "published", label: "Published", render: r => r.receiptId ? "Yes" : "No" },
  { id: "check", label: "At import", render: r => verification(r.verification) }
];

type ControlColumn = DenseDataTableColumn<FinancialControl>;
const totals = (names: Record<string, string>): ControlColumn[] => [
  { id: "account", label: "Bank account", rowHeader: true, render: c => names[c.accountId] || c.accountId },
  { id: "currency", label: "Currency", render: c => c.currency },
  { id: "dates", label: "Statement window", render: c => c.from && c.through ? c.from + " – " + c.through : "No comparable window" },
  { id: "opening", label: "Opening", numeric: true, render: c => c.opening ?? VALUE_STATE_LABELS.unavailable },
  { id: "in", label: "Inflows", numeric: true, render: c => c.inflows },
  { id: "out", label: "Outflows", numeric: true, render: c => c.outflows },
  { id: "expected", label: "Expected close", numeric: true, render: c => c.expectedClosing ?? VALUE_STATE_LABELS.unavailable },
  { id: "observed", label: "Statement close", numeric: true, render: c => c.observedClosing ?? VALUE_STATE_LABELS.unavailable },
  { id: "difference", label: "Variance", numeric: true, render: c => c.variance ?? VALUE_STATE_LABELS.unavailable },
  { id: "check", label: "Balance check", render: c => verification(c.verification) }
];

export function FinancialSyncPanel({ services = financialSync }: { services?: typeof financialSync }) {
  const { snapshot, status, load, apply } = useFinancialSync(services);
  const busy = status.inFlight;
  const connection = snapshot?.connection;
  const itemId = connection?.itemId;
  const offset = snapshot?.offset ?? 0;
  const view = snapshot?.view;
  return <section className="workspace-region min-w-0" aria-labelledby="bank-sync-title" aria-busy={busy}>
    <CardHeader>
      <CardTitle id="bank-sync-title">Bank activity sync</CardTitle>
      <p className="text-sm text-muted-foreground">Review Plaid transactions, publication receipts and statement differences.</p>
    </CardHeader>
    <CardContent className="min-w-0 space-y-3 text-sm">
      {busy && <p role="status">{status.message}</p>}
      {status.phase === "failed" && <div role="alert" className="space-y-2">
        <p>{status.message}</p>
        <Button size="sm" variant="outline" onClick={() => void load()}>Reload activity</Button>
      </div>}
      {snapshot && !connection && <p role="status">No governed bank connections are visible for this company. Check provider setup and account access.</p>}
      {snapshot && connection && <>
        <div className="flex flex-wrap items-end gap-3">
          <label className="min-w-0 grow space-y-1">Bank connection
            <Select className="w-full" disabled={busy} value={itemId} onChange={e => void load({ itemId: e.target.value })}>
              {snapshot.connections.map(c => <option key={c.itemId} value={c.itemId}>
                {c.institution} · {c.connectionId} · {c.environment}
              </option>)}
            </Select>
          </label>
          {connection.canSync && <Button disabled={busy} size="sm"
            onClick={() => void apply(signal => services.sync(connection.itemId, crypto.randomUUID(), signal), true)}>Sync bank activity</Button>}
        </div>
        <div className="flex flex-wrap items-center gap-x-5 gap-y-2 tabular-nums">
          <Badge variant={connection.accessStatus === "Linked" ? "outline" : "warning"}>{connection.accessStatus}</Badge>
          <span>Accounts {connection.accountIds.length}</span>
          <span>Last publication {instant(connection.lastSuccessfulAt)}</span>
          <span>Last attempt {connection.lastAttempt ? label(connection.lastAttempt.status) : "None"}</span>
          <span>Next scheduled check {instant(connection.nextDueAt)}</span>
        </div>
        {connection.delivery && <p role="status" className="text-sm tabular-nums">
          Reconciliation delivery · {connection.delivery.outstanding} waiting · {connection.delivery.pendingReviewDates} account dates for review
          {connection.delivery.exhausted > 0 && <strong className="ml-2 break-all">{connection.delivery.exhausted} failed. Inspect run {connection.delivery.suggestedRunId}.</strong>}
        </p>}
        {connection.accessStatus !== "Linked" && <div className="space-y-2">
          <p role="status">Bank access must be renewed before syncing. The bank keeps its accounts and history.</p>
          <BankAccessRenewal key={connection.itemId} itemId={connection.itemId} name={connection.institution} onRenewed={() => void load({ itemId, offset })} />
        </div>}
        <DenseDataTable columns={runs} rows={snapshot.runs} ariaLabel="Bank synchronization history"
          caption="Newest runs first. Select a run to inspect the source evidence."
          getRowId={r => r.runId} selectedRowId={view?.detail.run.runId}
          getRowSelectAriaLabel={r => "Inspect run " + r.runId} onRowSelect={r => { if (!busy) void load({ itemId, offset, runId: r.runId }); }}
          emptyText="No synchronization runs recorded for this connection." />
        {(offset > 0 || snapshot.hasMore) && <div className="flex items-center gap-2">
          <Button size="sm" variant="outline" disabled={!offset || busy} onClick={() => void load({ itemId, offset: offset - historySize })}>Newer runs</Button>
          <span>Page {offset / historySize + 1}</span>
          <Button size="sm" variant="outline" disabled={!snapshot.hasMore || busy} onClick={() => void load({ itemId, offset: offset + historySize })}>Older runs</Button>
        </div>}
        {view && <RunEvidence key={view.detail.run.runId + "-" + view.detail.run.version} view={view} names={connection.accountNames ?? {}} busy={busy} services={services} apply={apply} />}
      </>}
    </CardContent>
  </section>;
}

function RunEvidence({ view, names, busy, services, apply }: {
  names: Record<string, string>;
  view: FinancialRunView; busy: boolean; services: typeof financialSync; apply: (action: SyncAction) => Promise<void>;
}) {
  const { run, controls, attempts, pages, exceptions, decisions, revisions } = view.detail;
  const current = view.detail.balanceAssessments ?? [];
  const [reason, setReason] = useState("");
  const retry = view.retryableDelivery;
  const counts = run.counts;
  const open = exceptions.filter(issue => !issue.resolved);
  const actionable = view.canReview && open.some(i => view.excludableIssueIds.includes(i.issueId) || i.code === "balance-variance");
  const reasonMissing = busy || !reason.trim();
  return <div className="min-w-0 space-y-3 break-words rounded-md border border-border p-3">
    <div className="flex flex-wrap items-center gap-2">
      <h3 className="font-semibold">Selected run · {label(run.status)}</h3>
      <Badge variant="outline">{run.retrievalComplete ? "Retrieval complete" : "Retrieval incomplete"}</Badge>
      <Badge variant={run.receiptId ? "success" : "warning"}>{run.receiptId ? "Published" : "Unpublished"}</Badge>
      <Badge variant="outline">At import · {verification(run.verification)}</Badge>
    </div>
    <p role="status">{view.guidance}</p>
    {run.failureCode && <p>Failure · {run.failureCode.replaceAll("-", " ")}</p>}
    <p className="tabular-nums">Updated {instant(run.updatedAt)} · Attempt {run.attempt} · Pages {run.pageCount}</p>
    {run.retrievalComplete && <p className="tabular-nums">
      Received {counts.received} · Accepted {counts.accepted} · Duplicates {counts.duplicates} · Quarantined {counts.quarantined} · Excluded {counts.excluded}
      <br />Booked at bank {counts.posted} · Pending {counts.pending} · Removals {counts.removed}
    </p>}
    {(current.length > 0 || view.detail.balanceRefreshPending) && <section className="space-y-2" aria-label="Current balance checks">
      <h4 className="font-semibold">Current statement comparisons</h4>
      {view.detail.balanceRefreshPending && <p role="status">
        Bank evidence changed. Refresh shortly to see the updated comparisons.
      </p>}
      {current.length > 0 && <DenseDataTable ariaLabel="Current balances by statement window"
        columns={totals(names)} rows={current.map(a => a.control)}
        getRowId={c => c.accountId + c.currency + c.through} emptyText="No comparable statements."
        caption="Each window starts after the previous booked close. Only posted bank movements count. A variance equals the bank close less the expected close." />}
      {current.map(a => <div key={a.assessmentId} className="space-y-1">
        <p>{names[a.control.accountId] || a.control.accountId} · {a.control.through || "No closing statement"} · {a.movementCount} booked movements · {instant(a.recordedAt)}</p>
        {a.reason !== "Compared" && <p>Unverified · {label(a.reason)}. Check coverage and the latest bank statement revisions.</p>}
        <TechnicalDetails label="Statement and feed evidence">
          <p>Opening batch {a.control.openingBatchId || VALUE_STATE_LABELS.unavailable} · Revision {a.openingRevision ?? VALUE_STATE_LABELS.unavailable}</p>
          <p>Closing batch {a.control.closingBatchId || VALUE_STATE_LABELS.unavailable} · Revision {a.closingRevision ?? VALUE_STATE_LABELS.unavailable}</p>
          <p>Checkpoint {a.checkpointVersion} · Feed receipt {a.feedReceiptId}</p>
          <p>Assessment {a.assessmentId} · Evidence digest {a.evidenceDigest}</p>
          {a.previousAssessmentId && <p>Previous assessment {a.previousAssessmentId}</p>}
        </TechnicalDetails>
      </div>)}
    </section>}
    {controls.length > 0 && <h4 className="font-semibold">Original run controls</h4>}
    {controls.length > 0 && <DenseDataTable ariaLabel="Balance controls by account and currency" columns={totals(names)} rows={controls}
      getRowId={c => c.accountId + c.currency} emptyText="No control totals available."
      caption="Variance equals the statement close less the expected close. Without a comparable window, flows cover retained booked activity. Missing balances remain unknown." />}
    {view.detail.failedDeliveries?.map(f => <p key={f.accountId + f.currency} role="status">
      Delivery failed · {names[f.accountId] ?? f.accountId} · {f.currency} · {f.code.replaceAll("-", " ")} · Attempts {f.attempts}.
      {f.code === "invalid-evidence" && " Request a review of the retained receipt before reconciliation."}
    </p>)}
    {(actionable || view.canRefetch || retry) && <label className="block space-y-1">Review reason
      <Input required maxLength={500} value={reason} disabled={busy} onChange={e => setReason(e.target.value)} />
      <span className="text-xs text-muted-foreground">Required for a decision or fresh retrieval. Omit credentials and personal data.</span>
    </label>}
    {open.length > 0 && <ul className="max-h-56 space-y-2 overflow-auto">
      {open.map(i => <li key={i.issueId} className="flex flex-wrap items-center justify-between gap-2">
        <span>{i.blocking ? "Blocks publication" : "Review"} · {i.code.replaceAll("-", " ")}
          {i.sourceOrdinal > 0 && " · Source row " + i.sourceOrdinal}{i.accountId && " · " + (names[i.accountId] || i.accountId)}</span>
        {view.canReview && view.excludableIssueIds.includes(i.issueId) && <Button variant="outline" size="sm" disabled={reasonMissing}
          onClick={() => void apply(signal => services.decide(run, i.issueId, "Exclude", reason, signal))}>Exclude unknown removal</Button>}
        {view.canReview && i.code === "balance-variance" && <Button variant="outline" size="sm" disabled={reasonMissing}
          onClick={() => void apply(signal => services.decide(run, i.issueId, "AcknowledgeVariance", reason, signal))}>Acknowledge variance</Button>}
      </li>)}
    </ul>}
    {view.canRefetch && <p>Fetch corrected rows only after the bank fixes the source. This starts a new attempt from the last publication and preserves prior evidence.</p>}
    <div className="flex flex-wrap gap-2">
      {view.canRetry && <Button size="sm" disabled={busy} onClick={() => void apply(signal => services.recover(run, false, signal))}>Retry run</Button>}
      {retry && <Button size="sm" variant="outline" disabled={reasonMissing}
        onClick={() => void apply(signal => services.recover(run, false, signal, undefined, {
          accountId: retry.accountId, currency: retry.currency, cycle: retry.cycle, reason: reason.trim()
        }))}>Retry delivery · {names[retry.accountId] ?? retry.accountId} {retry.currency}</Button>}
      {view.canRevalidate && <Button size="sm" disabled={busy} onClick={() => void apply(signal => services.recover(run, true, signal))}>Revalidate saved rows</Button>}
      {view.canRefetch && <Button size="sm" disabled={reasonMissing} variant="outline"
        onClick={() => void apply(signal => services.recover(run, false, signal, reason))}>Fetch corrected rows</Button>}
    </div>
    <TechnicalDetails label="Audit details" contentClassName="max-h-80 space-y-2 overflow-auto tabular-nums">
      <p>Run {run.runId} · Receipt {run.receiptId ?? "None"}</p>
      {controls.map(c => <p key={c.accountId}>{names[c.accountId] || "Bank account"} · {c.accountId} · {c.currency}</p>)}
      {attempts.map(a => <p key={a.number}>Attempt {a.number} · {a.outcome ? label(a.outcome) : "In progress"} · Checkpoint {a.checkpointVersion} · {a.requestedBy} {a.refetchReason}</p>)}
      {pages.map(p => <p key={p.attempt + "-" + p.ordinal}>Attempt {p.attempt} · Page {p.ordinal} · Rows {p.received} · {p.hasMore ? "More expected" : "Final page"} · Request {p.requestId ?? VALUE_STATE_LABELS.unavailable} · Digest {p.digest}</p>)}
      {decisions.map(d => <p key={d.issueId}>{label(d.action)} · {d.actor} · {instant(d.decidedAt)} · {d.reason}</p>)}
      {exceptions.filter(i => i.resolved).map(i => <p key={i.issueId}>Prior issue · {i.code.replaceAll("-", " ")} · Row {i.sourceOrdinal}</p>)}
      {revisions.map((r, index) => <p key={index}>Account {r.accountId} · Revision {r.revision} · {label(r.operation)} · Previous date {r.previousDate ?? VALUE_STATE_LABELS.unavailable} · Booking date {r.bookingDate ?? VALUE_STATE_LABELS.unavailable} · Cash {r.cashMovement ?? VALUE_STATE_LABELS.unavailable} {r.currency}</p>)}
    </TechnicalDetails>
  </div>;
}
