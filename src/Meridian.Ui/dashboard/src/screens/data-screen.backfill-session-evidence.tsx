import { useEffect, useId, useMemo, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { ErrorNotice } from "@/components/ui/error-notice";
import { Select } from "@/components/ui/select";
import { getBackfillExecutionReceipt } from "@/lib/api/provider-management.api";
import type { BackfillBatchReceipt, BackfillBatchReceiptSummary } from "@/types";

type DateGroup = "missing" | "observed" | "additional";
const pageSize = 20;

function SessionDates({ receipt }: { receipt: BackfillBatchReceipt }) {
  const groups = useMemo(() => {
    const expected = receipt.expectedSessions;
    const observed = receipt.receivedSessions;
    if (expected == null) return { observed, missing: null, additional: null };
    const expectedSet = new Set(expected);
    const observedSet = new Set(observed);
    return {
      observed,
      missing: expected.filter(date => !observedSet.has(date)),
      additional: observed.filter(date => !expectedSet.has(date))
    };
  }, [receipt]);
  const [group, setGroup] = useState<DateGroup>(groups.missing?.length ? "missing" : "observed");
  const [page, setPage] = useState(0);
  const groupSelectId = useId();
  const dates = groups[group] ?? [];
  const start = page * pageSize;
  return <div className="space-y-2">
    <p className="text-xs text-muted-foreground">
      {groups.missing === null
        ? "Expected sessions were unavailable for this batch. Only observed dates can be identified."
        : "Missing dates were expected but absent from this batch. Additional dates were observed outside its expected sessions."}
    </p>
    <p className="text-xs text-muted-foreground">
      An observed date has at least one retained row. Other batches may cover missing dates.
      {receipt.granularity.toLowerCase() !== "daily" && " Session presence alone cannot establish intraday bar coverage."}
    </p>
    <div className="flex flex-wrap items-center gap-2 text-sm">
      <label htmlFor={groupSelectId}>Session dates</label>
      <Select id={groupSelectId}
        value={group} onChange={event => { setGroup(event.target.value as DateGroup); setPage(0); }}>
        {groups.missing !== null && <option value="missing">Missing ({groups.missing.length})</option>}
        <option value="observed">Observed ({groups.observed.length})</option>
        {groups.additional !== null && <option value="additional">Additional ({groups.additional.length})</option>}
      </Select>
    </div>
    <p role="status" className="text-xs">
      {dates.length ? `Showing ${start + 1}–${Math.min(start + pageSize, dates.length)} of ${dates.length} ${group} dates.` : `No ${group} dates in this batch.`}
    </p>
    {dates.length > 0 && <ul aria-label={`${group} session dates`} className="flex flex-wrap gap-x-4 gap-y-1 text-sm tabular-nums">
      {dates.slice(start, start + pageSize).map(date => <li key={date}><time dateTime={date}>{date}</time></li>)}
    </ul>}
    {dates.length > pageSize && <div className="flex gap-2">
      <Button type="button" variant="outline" size="sm" disabled={page === 0} onClick={() => setPage(page - 1)}>Previous dates</Button>
      <Button type="button" variant="outline" size="sm" disabled={start + pageSize >= dates.length} onClick={() => setPage(page + 1)}>Next dates</Button>
    </div>}
  </div>;
}

function HistorySessionDates({ executionId, revisionId }: { executionId: string; revisionId: string }) {
  const [result, setResult] = useState<{ receipt: BackfillBatchReceipt } | { error: unknown } | null>(null);
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    getBackfillExecutionReceipt(executionId, revisionId, controller.signal).then(receipt => {
      if (!controller.signal.aborted) setResult({ receipt });
    }, error => {
      if (!controller.signal.aborted) setResult({ error });
    });
    return () => controller.abort();
  }, [executionId, revisionId, attempt]);
  if (result === null) return <p role="status">Loading retained session dates…</p>;
  if ("error" in result) return <ErrorNotice title="Session dates could not be loaded." error={result.error}
    onRetry={() => { setResult(null); setAttempt(attempt + 1); }} />;
  return <SessionDates receipt={result.receipt} />;
}

export function BackfillSessionEvidence({ receipt, executionId, onClose }: {
  receipt: BackfillBatchReceipt | BackfillBatchReceiptSummary;
  executionId?: string;
  onClose: () => void;
}) {
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => { heading.current?.focus(); }, []);
  return <section aria-label="Session evidence" className="mt-3 space-y-2 rounded border border-border p-3">
    <div className="flex flex-wrap items-start justify-between gap-2">
      <div>
        <h4 ref={heading} tabIndex={-1} className="text-sm font-semibold focus-visible:outline-primary">
          {receipt.instrument} · Session evidence
        </h4>
        <p className="text-xs">{receipt.servingProvider ?? "Unknown provider"} · {receipt.feed} · {receipt.granularity}</p>
        <p className="text-xs">{receipt.from ?? "Earliest available"} to {receipt.to ?? "Latest available"} · Calendar {receipt.calendar ?? "unknown"}</p>
      </div>
      <Button type="button" variant="outline" size="sm" onClick={onClose}>Close session evidence</Button>
    </div>
    <details className="text-xs">
      <summary className="cursor-pointer">Receipt identity</summary>
      <dl><dt>Revision</dt><dd className="break-all font-mono">{receipt.revisionId}</dd>
        <dt>Content hash</dt><dd className="break-all font-mono">{receipt.contentHash}</dd></dl>
    </details>
    {"receivedSessions" in receipt ? <SessionDates receipt={receipt} /> :
      executionId ? <HistorySessionDates executionId={executionId} revisionId={receipt.revisionId} /> :
      <p>Execution reference unavailable for this summary.</p>}
  </section>;
}
