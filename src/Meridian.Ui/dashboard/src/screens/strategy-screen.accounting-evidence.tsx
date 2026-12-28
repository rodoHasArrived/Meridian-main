import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { equalExactDecimals, subtractExactDecimals, sumExactDecimals } from "@/lib/exact-financial-value";
import { formatTimestamp } from "@/lib/format";
import { apiGetJson } from "@/lib/api";
import { workstationAccountingEvidenceEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type { StrategyRunMonitoring } from "@/types";

interface Page {
  runId: string; strategyId: string; runMode: string; accountId: string;
  asOf: string | null; observationId: string | null; activationId: string | null; sequence: number | null;
  nextCursor: string | null;
  coverage: { source: string; status: string; reason: string; ended: string }[];
  orders: {
    orderId: string; attemptId: string; environment: string; symbol: string; side: string; status: string;
    ordered: string; executed: string | null; potentiallyWorking: string | null; cancelled: string | null;
    admissionEventId: string; recordedAt: string; obligations: string[];
    fills: {
      fillId: string | null; eventId: string; recordedAt: string; quantity: string; unit: string | null;
      price: string | null; commission: string | null; fees: string | null;
      currentHandoff?: {
        status: string; bookId: string; periodId: string; acceptedAt: string;
        acknowledgedAt: string | null; confirmedJournalIds: string[];
        outstandingCommission: string | null; currency: string | null;
      } | null;
    }[];
  }[];
  currentCommissions: {
    fillId: string; bookId: string; periodId: string; tradeJournalId: string; commissionJournalId: string | null;
    orderId: string | null; attemptId: string | null; handoff: string; lastAttempt: string | null;
    tradeShares: string; fullyBookedShares: string | null; currency: string; expectedCommission: string;
    postedCommission: string; outstandingCommission: string; expectedCash: string | null; journalCash: string;
  }[];
  currentRunJournals: { bookId: string; periodId: string; journalId: string; activity: string | null; createdAt: string }[];
}

function AttemptAmounts({ order, page }: { order: Page["orders"][number]; page: Page }) {
  const rows = page.currentCommissions.filter(row => row.attemptId === order.attemptId && row.orderId === order.orderId);
  if (!rows.length || rows.length !== order.fills.length || !order.executed ||
      new Set(rows.map(row => row.tradeJournalId)).size !== rows.length ||
      rows.some(row => row.currency !== "USD" || row.bookId !== rows[0].bookId || row.periodId !== rows[0].periodId) ||
      order.fills.some(fill => rows.filter(row => row.fillId === fill.fillId && equalExactDecimals(row.tradeShares, fill.quantity)).length !== 1)) return null;

  const shares = sumExactDecimals(rows.map(row => row.tradeShares));
  if (!equalExactDecimals(shares, order.executed)) return null;
  const booked = rows.every(row => row.fullyBookedShares != null) ? sumExactDecimals(rows.map(row => row.fullyBookedShares!)) : null;
  const expected = rows.every(row => row.expectedCash != null) ? sumExactDecimals(rows.map(row => row.expectedCash!)) : null;
  return <>
    <p>Effective trade shares {shares} · Fully booked {booked ?? "unknown"} · Posting incomplete {subtractExactDecimals(shares, booked) ?? "unknown"}</p>
    <p>Expected cash {expected ?? "unknown"} · Journal cash {sumExactDecimals(rows.map(row => row.journalCash)) ?? "unknown"} USD</p>
    <p>Outstanding commission {sumExactDecimals(rows.map(row => row.outstandingCommission)) ?? "unknown"} USD</p>
  </>;
}

export function AccountingEvidence({ run }: { run: StrategyRunMonitoring }) {
  const [selection, select] = useState("");
  const [request, read] = useState<{ cursor: string | null } | null>(null);
  const [page, show] = useState<Page | null>(null);
  const [failed, fail] = useState(false);
  const observation = run.observations.find(o => "o:" + o.observationId === selection);
  const finding = run.findings.find(f => "f:" + f.code === selection);
  const cut = observation?.observedAt ?? finding?.since ?? null;
  const observationId = observation?.observationId ?? null;
  useEffect(() => {
    if (!request) return;
    const controller = new AbortController();
    const { signal } = controller;
    const url = workstationAccountingEvidenceEndpoint(run.runId, cut, observationId, request.cursor);
    void apiGetJson<Page>(url, { signal, allowDevelopmentFallback: false }).then(result => {
      if (signal.aborted) return;
      if (result.runId !== run.runId || result.strategyId !== run.strategyId || result.runMode !== run.runMode ||
          result.asOf !== cut || result.observationId !== observationId ||
          result.activationId !== (observation?.activationId ?? null) || result.sequence !== (observation?.sequence ?? null) ||
          !Array.isArray(result.currentCommissions) || (cut !== null && result.currentCommissions.length > 0) ||
          !Array.isArray(result.orders) || !Array.isArray(result.coverage) || !Array.isArray(result.currentRunJournals)) {
        fail(true);
        return;
      }
      show(result);
    }).catch(() => { if (!signal.aborted) fail(true); });
    return () => controller.abort();
  }, [run, request, cut, observationId, observation]);

  function load(cursor: string | null) {
    show(null);
    fail(false);
    read({ cursor });
  }

  return <section className="space-y-2 border-t border-border pt-2" aria-label="Accounting evidence">
    <h5 className="font-semibold">Accounting evidence</h5>
    <div className="flex flex-wrap items-center gap-2">
      <label className="max-w-full">Investigate <Select value={selection}
        onChange={e => { select(e.target.value); read(null); show(null); fail(false); }}>
        <option value="">Current orders</option>
        {run.findings.map(f => <option key={f.code} value={"f:" + f.code}>{f.summary} · {f.since ? formatTimestamp(f.since) : "Current"}</option>)}
        {run.observations.map(o => <option key={o.observationId} value={"o:" + o.observationId}>{formatTimestamp(o.observedAt)} · {o.activationId} · {o.sequence}</option>)}
      </Select></label>
      <Button type="button" size="sm" variant="outline" onClick={() => load(null)}>{request ? "Refresh evidence" : "Read evidence"}</Button>
    </div>
    {failed ? <p role="alert">Evidence unavailable or changed. Refresh to start again.</p>
      : request && !page ? <p role="status">Reading retained orders…</p> : null}
    {page && <>
      <p>{page.runMode} · {page.runId} · Account {page.accountId} · {cut ? "Orders recorded through " + cut : "Current orders"}</p>
      <p>Findings provide context only. The activation of each order is unknown. Only listed receipts have component evidence. Settlement remains unverified.</p>
      <ul>{page.coverage.map(c => <li key={c.source}><strong>{c.source} · {c.status}</strong> {c.reason} Read at <time dateTime={c.ended} title={c.ended}>{formatTimestamp(c.ended)}</time></li>)}</ul>
      {page.currentCommissions.length > 0 && <section aria-label="Current commission evidence">
        <h6 className="font-semibold">Current commission evidence</h6>
        {page.currentCommissions.map(c => <details key={c.tradeJournalId} className="break-words py-1">
          <summary className="cursor-pointer">
            {c.orderId ?? "Run journal only"} · Outstanding commission {c.outstandingCommission} {c.currency} · Ledger handoff {c.handoff}
          </summary>
          <p>Attempt {c.attemptId ?? "unverified"} · Fill {c.fillId}</p>
          <p>Trade shares {c.tradeShares} · Fully booked shares {c.fullyBookedShares ?? "unknown"}</p>
          <p>Commission expected {c.expectedCommission} {c.currency} · Posted {c.postedCommission} {c.currency}</p>
          <p>Expected cash {c.expectedCash ?? "unknown"} · Journal cash {c.journalCash} {c.currency}</p>
          {c.lastAttempt && <p>Last posting attempt <time dateTime={c.lastAttempt}>{formatTimestamp(c.lastAttempt)}</time></p>}
          {c.handoff !== "Acknowledged" && c.commissionJournalId && <p>Commission posted. Acknowledgement unverified.</p>}
          <p>Book {c.bookId} · Period {c.periodId} · Trade journal {c.tradeJournalId}</p>
          {c.commissionJournalId && <p>Commission journal {c.commissionJournalId}</p>}
        </details>)}
      </section>}
      <p>{page.orders.length} admitted attempts on this page</p>
      {page.orders.map(o => <details key={o.attemptId + "/" + o.orderId} className="break-words border-t border-border py-1">
        <summary className="cursor-pointer">{o.environment} · {o.orderId} · {o.side} {o.ordered} {o.symbol} · {o.status}</summary>
        <p>Attempt {o.attemptId} · Admission {o.admissionEventId} · <time dateTime={o.recordedAt} title={o.recordedAt}>{formatTimestamp(o.recordedAt)}</time></p>
        <p>Executed {o.executed ?? "unknown"} · Potentially working {o.potentiallyWorking ?? "unknown"} · Cancelled {o.cancelled ?? "unknown"}</p>
        <AttemptAmounts order={o} page={page} />
        <ul>{o.obligations.map(flag => <li key={flag}>{flag}</li>)}</ul>
        {o.fills.map(f => <details key={f.eventId} className="pl-3">
          <summary className="cursor-pointer">{f.quantity} {f.unit ?? "units unknown"} · Price {f.price ?? "unknown"} · <time dateTime={f.recordedAt} title={f.recordedAt}>{formatTimestamp(f.recordedAt)}</time></summary>
          <p>Fill {f.fillId ?? "identity unavailable"} · Event {f.eventId}</p>
          <p>Commission {f.commission ?? "unknown"} · Other fees {f.fees ?? "unknown"} · Currency unverified</p>
          {f.currentHandoff ? <>
            <p>Current handoff · {f.currentHandoff.status} · Accepted <time dateTime={f.currentHandoff.acceptedAt}>{formatTimestamp(f.currentHandoff.acceptedAt)}</time></p>
            {f.currentHandoff.acknowledgedAt && <p>Historically acknowledged <time dateTime={f.currentHandoff.acknowledgedAt}>{formatTimestamp(f.currentHandoff.acknowledgedAt)}</time> · Current effective booking unverified</p>}
            {f.currentHandoff.outstandingCommission !== null && f.currentHandoff.currency &&
              <p>Observed outstanding commission: {f.currentHandoff.currency} {f.currentHandoff.outstandingCommission} · Current ledger read, not historical or atomic</p>}
            <p>Book {f.currentHandoff.bookId} · Period {f.currentHandoff.periodId} · Confirmed journal references {f.currentHandoff.confirmedJournalIds.length}</p>
          </> : <p>Handoff unverified</p>}
        </details>)}
      </details>)}
      {page.currentRunJournals.length > 0 && <details>
        <summary className="cursor-pointer">Current run journals · Attempt linkage unverified</summary>
        {page.currentRunJournals.map(j => <p key={j.journalId}>{j.activity} · {j.journalId} · Book {j.bookId} · Period {j.periodId} · Created <time dateTime={j.createdAt} title={j.createdAt}>{formatTimestamp(j.createdAt)}</time></p>)}
      </details>}
      {page.nextCursor && <Button type="button" size="sm" variant="outline" onClick={() => load(page.nextCursor)}>Next orders</Button>}
    </>}
  </section>;
}
