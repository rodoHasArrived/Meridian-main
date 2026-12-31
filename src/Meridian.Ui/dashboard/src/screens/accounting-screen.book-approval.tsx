import { useEffect, useId, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { TextArea } from "@/components/ui/text-area";
import { changeLedgerBookOperation, getLedgerBookOperation } from "@/lib/api/ledger-book-operation.api";
import { describeApiError } from "@/lib/api-errors";
import { formatTimestamp } from "@/lib/format";
import { SELF_ATTESTED_LABEL } from "@/lib/self-attested";
import { LedgerBookSelection } from "@/screens/accounting-screen.fiscal-year-close";
import type { LedgerBookOperation, LedgerBookOperationMode } from "@/types/ledger-book-operation";

const REASON_MAX_LENGTH = 1000;
const modeLabels: Record<LedgerBookOperationMode, string> = {
  SeparateReviewers: "A second person must approve",
  SinglePerson: "One person may prepare and approve"
};

/** Whether one person may approve their own statement entries and monthly closes in a book. */
export function BookApprovalPanel({ initialBookId }: { initialBookId?: string }) {
  const panelId = useId();
  const [open, setOpen] = useState(false);
  return <section className="panel-surface space-y-4 p-4" aria-label="Who approves this book">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h3 className="workspace-section-title">Who approves this book</h3>
        <p className="text-sm text-muted-foreground">Choose whether statement entries and monthly closes need a second person.</p>
      </div>
      <Button variant="outline" aria-expanded={open} aria-controls={panelId} onClick={() => setOpen(value => !value)}>
        {open ? "Hide approval setting" : "Review approval setting"}
      </Button>
    </div>
    <div id={panelId} hidden={!open}>{open
      ? <LedgerBookSelection key={initialBookId} initialBookId={initialBookId}>{book =>
        <BookApprovalSetting key={book.ledgerBookId} ledgerBookId={book.ledgerBookId} />}</LedgerBookSelection>
      : null}</div>
  </section>;
}

function BookApprovalSetting({ ledgerBookId }: { ledgerBookId: string }) {
  const reasonHelpId = useId();
  const [operation, setOperation] = useState<LedgerBookOperation | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [reason, setReason] = useState("");
  const [saving, setSaving] = useState(false);
  const [saved, setSaved] = useState(false);
  const [revision, setRevision] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    getLedgerBookOperation(ledgerBookId, controller.signal)
      .then(result => { if (!controller.signal.aborted) setOperation(result); })
      .catch(failure => { if (!controller.signal.aborted) setError(describeApiError(failure, "The approval setting could not be loaded.").summary); });
    return () => controller.abort();
  }, [ledgerBookId, revision]);

  const refresh = () => {
    setError(null);
    setSaved(false);
    setOperation(null);
    setRevision(value => value + 1);
  };
  const failure = error ? <>
    <StatusBanner tone="danger" role="alert" title="Approval setting" detail={error} />
    <Button variant="outline" onClick={refresh}>Refresh setting</Button>
  </> : null;
  if (!operation) return <div className="space-y-3">{failure ?? <p role="status">Loading approval setting…</p>}</div>;

  const next: LedgerBookOperationMode = operation.mode === "SinglePerson" ? "SeparateReviewers" : "SinglePerson";
  const disabledReason = !operation.canChange ? "Only an administrator can change this setting."
    : !reason.trim() ? "Write why the setting is changing." : undefined;
  const change = async () => {
    setSaving(true);
    setError(null);
    setSaved(false);
    try {
      setOperation(await changeLedgerBookOperation(ledgerBookId, { mode: next, expectedSequence: operation.sequence, reason: reason.trim() }));
      setReason("");
      setSaved(true);
    } catch (problem) {
      setError(describeApiError(problem, "The approval setting could not be changed.").summary);
    } finally {
      setSaving(false);
    }
  };
  return <div className="space-y-4 text-sm">
    <p><strong>{modeLabels[operation.mode]}.</strong> {operation.mode === "SinglePerson"
      ? `Statement entries and monthly closes you approve yourself are labeled "${SELF_ATTESTED_LABEL}". The label stays in every export.`
      : "The person who prepared a statement entry or a monthly close cannot approve it."}</p>
    {failure}
    {saved ? <StatusBanner tone="success" role="status" title="Approval setting changed" detail="It applies to later steps. Earlier steps keep their labels." /> : null}
    <form className="space-y-2" onSubmit={event => { event.preventDefault(); if (!disabledReason) void change(); }}>
      <TextArea label="Reason for the change" rows={2} value={reason} maxLength={REASON_MAX_LENGTH} disabled={!operation.canChange || saving}
        aria-describedby={reasonHelpId} onChange={event => setReason(event.target.value)} />
      <p id={reasonHelpId} className="text-xs text-muted-foreground">
        {disabledReason ?? "The change is recorded with your name. It does not approve anything, and journals someone typed by hand still need a second person."}
      </p>
      <Button type="submit" variant="outline" disabled={!!disabledReason} disabledReason={disabledReason} busy={saving} busyLabel="Changing setting">
        {next === "SinglePerson" ? "Let one person approve" : "Require a second person"}
      </Button>
    </form>
    {operation.history.length ? <DenseDataTable rows={operation.history} getRowId={row => String(row.sequence)} tableId="ledger-book-approval-history"
      ariaLabel="Approval setting changes" caption="Changes to this setting, newest first" emptyText="No changes recorded." columns={[
        { id: "at", label: "Changed", render: row => formatTimestamp(Date.parse(row.recordedAtUtc)) },
        { id: "mode", label: "Setting", rowHeader: true, render: row => modeLabels[row.mode] },
        { id: "by", label: "Changed by", render: row => row.declaredBy },
        { id: "reason", label: "Reason", render: row => <span className="block max-w-80 whitespace-normal break-words">{row.reason}</span> }
      ]} /> : null}
  </div>;
}
