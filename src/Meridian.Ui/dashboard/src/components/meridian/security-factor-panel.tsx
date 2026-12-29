import { useEffect, useRef, useState, type FormEvent } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { LocalDateText } from "@/components/ui/local-date-text";
import { TimeText } from "@/components/ui/time-text";
import { formatNumber, VALUE_STATE_LABELS } from "@/lib/format";
import { Input } from "@/components/ui/input";
import { describeApiError, isApiError } from "@/lib/api-errors";
import {
  listPoolFactors, recordPoolFactor, recoverPoolFactorCase, validFactor, type FactorInput, type FactorObservation
} from "@/lib/api/security-factors.api";

const empty: FactorInput = { effectiveDate: "", factor: "", source: "", evidenceRef: "" };
const display = (factor: number) => formatNumber(factor, { maximumFractionDigits: 12 });
type Receipt = Awaited<ReturnType<typeof recordPoolFactor>>;

export const supportsPoolFactors = (assetClass: string) =>
  ["structuredcredit", "bond", "fixedincome"].includes(assetClass.toLowerCase().replace(/[\s_-]/g, ""));

export function SecurityFactorPanel({ securityId }: { securityId: string }) {
  const [open, setOpen] = useState<boolean | null>(null);
  return <Card>
    <CardHeader>
      <CardTitle>Pool factors</CardTitle>
      <CardDescription>Reported fraction of original principal outstanding. Enter 0.861 for 86.1%.</CardDescription>
      <Button type="button" size="sm" variant="outline" className="w-fit" aria-expanded={open === true} onClick={() => setOpen(!open)}>
        {open ? "Hide factor history" : "Review or record factors"}
      </Button>
    </CardHeader>
    {open !== null && <div hidden={!open}><CardContent><FactorHistory key={securityId} securityId={securityId} /></CardContent></div>}
  </Card>;
}

function FactorHistory({ securityId }: { securityId: string }) {
  const [rows, setRows] = useState<FactorObservation[] | null>(null);
  const [input, setInput] = useState(empty);
  const [draft, setDraft] = useState<FactorInput>();
  const [receipt, setReceipt] = useState<Receipt>();
  const [reload, setReload] = useState(0);
  const [readError, setReadError] = useState("");
  const [error, setError] = useState("");
  const [denied, setDenied] = useState(false);
  const [busy, setBusy] = useState(false);
  const [uncertain, setUncertain] = useState(false);
  const writing = useRef(false);
  useEffect(() => {
    const controller = new AbortController();
    setReadError("");
    setRows(null);
    void listPoolFactors(securityId, controller.signal).then(history => {
      if (!controller.signal.aborted) setRows([...history].reverse());
    }, failure => {
      if (!controller.signal.aborted) setReadError(describeApiError(failure, "Factor history unavailable.").summary);
    });
    return () => controller.abort();
  }, [securityId, reload]);

  const pending = receipt?.caseStatus === "Unconfirmed" ? receipt.observation.observationId : null;
  const prior = rows?.find(row => row.effectiveDate === input.effectiveDate);
  function change(key: keyof FactorInput, value: string) {
    setInput(current => ({ ...current, [key]: value }));
    setDraft(undefined);
    setError("");
  }
  function review(event: FormEvent) {
    event.preventDefault();
    if (!validFactor(input.factor) || !input.effectiveDate || !input.source.trim()) {
      setError("Enter an effective date, a source and a factor from 0 to 1 with at most 12 decimal places.");
      return;
    }
    setDraft(input);
    setError("");
  }
  async function submit() {
    if (writing.current || denied || (!pending && (!draft || !rows || uncertain))) return;
    writing.current = true;
    setBusy(true);
    setError("");
    try {
      const result = pending ? await recoverPoolFactorCase(securityId, pending) : await recordPoolFactor(securityId, draft!);
      setReceipt(result);
      setInput(empty);
      setDraft(undefined);
      setRows(null);
      setReload(n => n + 1);
    } catch (failure) {
      if (isApiError(failure) && [401, 403].includes(failure.status)) {
        setDenied(true);
        setError("Recording a factor or recovering a case requires ModifySecurityMaster permission.");
      } else if (pending) {
        setError("Recovery is unconfirmed. Retry case recovery using the saved observation ID.");
      } else if (isApiError(failure) && failure.status === 400) {
        setDraft(undefined);
        setError(describeApiError(failure, "The factor was refused.").summary);
      } else {
        setUncertain(true);
        setDraft(undefined);
        setRows(null);
        setReload(n => n + 1);
        setError("The result is unknown. Check refreshed history for this observation before recording another factor.");
      }
    } finally {
      writing.current = false;
      setBusy(false);
    }
  }
  return <div className="space-y-3 text-sm">
    <p className="break-all font-mono">Security {securityId}</p>
    {receipt && <div role="status" className="space-y-1 break-words">
      <p>Recorded {display(receipt.observation.factor)} for <LocalDateText value={receipt.observation.effectiveDate} />. Observation {receipt.observation.observationId}.</p>
      <p>{pending ? "Review case unconfirmed. The factor is saved. Do not submit it again."
        : receipt.caseStatus === "NotRequired" ? "No restatement case required."
        : receipt.caseStatus === "Opened" ? "Restatement case opened." : "Restatement case already recorded."}</p>
      {pending && <Button type="button" size="sm" onClick={() => void submit()} disabled={busy || denied}>Recover review case</Button>}
    </div>}
    {readError ? <p role="alert">{readError}</p> : !rows ? <p role="status">Loading factor history…</p>
      : !rows.length ? <p>No reported factors for this security.</p>
      : <div className="security-master-review-rows">
        <DenseDataTable
          ariaLabel="Factor history"
          caption="Pool factor observations, latest recorded first"
          rows={rows}
          getRowId={row => row.observationId}
          emptyText="No reported factors for this security."
          columns={[
            { id: "effective", label: "Effective", rowHeader: true, render: row => <LocalDateText value={row.effectiveDate} /> },
            { id: "factor", label: "Factor", numeric: true, align: "right", render: row => display(row.factor) },
            { id: "source", label: "Source", className: "break-all", render: row => row.source },
            { id: "evidence", label: "Evidence", className: "break-all", render: row => row.evidenceRef || VALUE_STATE_LABELS.unavailable },
            { id: "recorded", label: "Recorded at", render: row => <>
              <TimeText value={row.recordedAt} precision="millisecond" fallback={VALUE_STATE_LABELS.unavailable} />
              <p className="break-all font-mono">{row.observationId}</p>
            </> },
            { id: "actor", label: "Recorded by", className: "break-all", render: row => row.recordedBy }
          ]}
        />
      </div>}
    <Button type="button" variant="outline" size="sm" disabled={busy || (!rows && !readError)}
      onClick={() => { setDraft(undefined); setRows(null); setReload(n => n + 1); }}>Reload history</Button>
    {error && <p role="alert">{error}</p>}
    {uncertain && rows && <Button type="button" variant="outline" size="sm" onClick={() => {
      setInput(empty); setUncertain(false); setError("");
    }}>I checked the history. Start a new entry</Button>}
    {!pending && !denied && !uncertain && rows && <form onSubmit={review} className="space-y-3">
      <fieldset disabled={busy} className="grid gap-3 md:grid-cols-2 xl:grid-cols-4">
        <legend className="mb-2 font-medium">Record an observation</legend>
        <label>Effective date<Input type="date" required value={input.effectiveDate} onChange={e => change("effectiveDate", e.target.value)} /></label>
        <label>Factor (0–1)<Input required inputMode="decimal" value={input.factor} onChange={e => change("factor", e.target.value)} /></label>
        <label>Source<Input required value={input.source} onChange={e => change("source", e.target.value)} /></label>
        <label>Evidence reference (optional)<Input value={input.evidenceRef} onChange={e => change("evidenceRef", e.target.value)} /></label>
      </fieldset>
      {draft ? <div className="space-y-2">
        <p role="status" className="break-words">Record {draft.factor} for <LocalDateText value={draft.effectiveDate} /> from {draft.source}.
          {prior ? ` The latest factor for this date is ${display(prior.factor)}. A change opens a restatement review.` : ""}
          {" "}This adds a permanent observation and does not post a paydown.</p>
        <div className="flex gap-2"><Button type="button" size="sm" disabled={busy} onClick={() => void submit()}>
          {busy ? "Recording…" : "Confirm observation"}</Button>
          <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => setDraft(undefined)}>Cancel</Button></div>
      </div> : <Button size="sm" type="submit" disabled={busy}>Review observation</Button>}
    </form>}
  </div>;
}
