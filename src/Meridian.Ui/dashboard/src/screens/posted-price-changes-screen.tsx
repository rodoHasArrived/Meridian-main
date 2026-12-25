/**
 * Accounting → Price changes: posted prices whose source later reported something else. Checking and
 * viewing drafts nothing. A person either corrects the price through the existing valuation or
 * prior-period path, or records why the posted price stands.
 */
import { useCallback, useEffect, useId, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { FinancialValue } from "@/components/meridian/financial-value";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { PageHeading } from "@/components/ui/page-heading";
import { StatusBanner } from "@/components/ui/status-banner";
import { StatusBadge } from "@/design-system/status";
import { acceptPostedPriceChange, getPostedPriceChanges, type PostedPriceChange, type PostedPriceChangeReport, type PostedPriceReview } from "@/lib/api/posted-price-changes.api";
import { formatTimestamp } from "@/lib/format";
import { utcToday } from "@/lib/local-date";
import { FailureBanner, LedgerBookPicker, type PageFailure, type PageLoad } from "@/screens/ledger-book-picker";
import { ResearchUsingPricePanel } from "@/screens/posted-price-changes-research";
import { changeStatus, correctionPath, describePriceChangeError, isCorrected, journalHref, PERIOD_STATES, reportSummary } from "@/screens/posted-price-changes.view-model";

const PRICE_CURRENCY_NOTE = "The posted record does not state the currency this price is quoted in.";

export function PostedPriceChangesScreen() {
  return (
    <section className="flex flex-col gap-4" aria-labelledby="price-changes-heading">
      <PageHeading id="price-changes-heading" title="Prices changed after posting"
        purpose="Find posted prices whose source later changed, and decide what to do about each one." />
      <LedgerBookPicker id="price-changes-book" describeError={describePriceChangeError}>
        {(book) => <PriceChangesForBook key={book.ledgerBookId} fundProfileId={book.fundProfileId} ledgerBookId={book.ledgerBookId} bookName={book.displayName} />}
      </LedgerBookPicker>
    </section>
  );
}

function daysBefore(date: string, days: number): string {
  return new Date(Date.parse(`${date}T00:00:00Z`) - days * 86_400_000).toISOString().slice(0, 10);
}

/** Everything for one book; the parent remounts it when the book changes. */
function PriceChangesForBook({ fundProfileId, ledgerBookId, bookName }: { fundProfileId: string; ledgerBookId: string; bookName: string }) {
  const [to, setTo] = useState(utcToday);
  const [from, setFrom] = useState(() => daysBefore(utcToday(), 30));
  const [load, setLoad] = useState<PageLoad<PostedPriceChangeReport> | null>(null);
  const [selectedKey, setSelectedKey] = useState<string | null>(null);
  const request = useRef<AbortController | null>(null);
  useEffect(() => () => request.current?.abort(), []);

  const problem = !from || !to ? "Choose both dates." : from > to ? "The first date must not be after the last." : null;
  const check = useCallback(async () => {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    setLoad({ state: "loading" });
    setSelectedKey(null);
    try {
      const data = await getPostedPriceChanges({ fundProfileId, ledgerBookId, from, to }, { signal: controller.signal });
      if (!controller.signal.aborted) setLoad({ state: "ready", data });
    } catch (error) {
      if (!controller.signal.aborted) setLoad({ state: "error", error: describePriceChangeError(error, "This check is incomplete: posted prices could not be compared") });
    }
  }, [from, fundProfileId, ledgerBookId, to]);
  // Results belong to the dates they were read for.
  const changeDates = (apply: () => void) => { request.current?.abort(); apply(); setLoad(null); setSelectedKey(null); };

  const report = load?.state === "ready" ? load.data : null;
  const selected = report?.changes.find((change) => change.changeKey === selectedKey) ?? null;
  const reviewed = (changeKey: string, review: PostedPriceReview) => setLoad((current) => current?.state === "ready"
    ? { state: "ready", data: { ...current.data, changes: current.data.changes.map((change) => change.changeKey === changeKey ? { ...change, review } : change) } }
    : current);

  return (
    <>
      <Card>
        <CardHeader>
          <CardTitle>Check posted prices</CardTitle>
          <CardDescription>Compares each posted price in {bookName} with what its source reports now. It drafts and posts nothing.</CardDescription>
        </CardHeader>
        <CardContent>
          <form className="flex flex-wrap items-end gap-3" aria-label="Check posted prices" onSubmit={(event) => { event.preventDefault(); if (!problem) void check(); }}>
            <div className="flex flex-col gap-1.5"><Label htmlFor="price-changes-from">Valued from</Label>
              <Input id="price-changes-from" type="date" value={from} max={to} onChange={(event) => { const value = event.target.value; changeDates(() => setFrom(value)); }} /></div>
            <div className="flex flex-col gap-1.5"><Label htmlFor="price-changes-to">Valued to</Label>
              <Input id="price-changes-to" type="date" value={to} min={from} onChange={(event) => { const value = event.target.value; changeDates(() => setTo(value)); }} /></div>
            <Button type="submit" size="sm" busy={load?.state === "loading"} busyLabel="Checking…" disabled={problem !== null} disabledReason={problem ?? undefined}>Check prices</Button>
          </form>
        </CardContent>
      </Card>
      {load === null ? <p className="text-sm text-muted-foreground">These dates have not been checked yet.</p> : null}
      {load?.state === "loading" ? <StatusBanner role="status" tone="info" title="Comparing posted prices with their source" /> : null}
      {load?.state === "error" ? <FailureBanner error={load.error} onRetry={() => void check()} /> : null}
      {report ? <Changes report={report} bookName={bookName} selectedKey={selected?.changeKey ?? null} onSelect={setSelectedKey} /> : null}
      {report && selected ? <ChangeDetail key={selected.changeKey} report={report} change={selected} onReviewed={(review) => reviewed(selected.changeKey, review)} /> : null}
    </>
  );
}

function Changes({ report, bookName, selectedKey, onSelect }: {
  report: PostedPriceChangeReport; bookName: string; selectedKey: string | null; onSelect: (changeKey: string | null) => void;
}) {
  const summary = reportSummary(report);
  const columns: DenseDataTableColumn<PostedPriceChange>[] = [
    { id: "instrument", label: "Instrument", rowHeader: true, render: (change) => <>{change.symbol}{change.financialAccountId ? <div className="text-xs text-muted-foreground">{change.financialAccountId}</div> : null}</> },
    { id: "date", label: "Valued on", render: (change) => change.valuationDate },
    { id: "posted", label: "Posted price", numeric: true, render: (change) => <FinancialValue value={change.postedPrice} condition="confirmed" reason={PRICE_CURRENCY_NOTE} /> },
    { id: "current", label: "New price", numeric: true, render: (change) => <FinancialValue value={change.newPrice} condition="confirmed" reason={change.newPrice === null ? "The source returned no price." : PRICE_CURRENCY_NOTE} /> },
    { id: "source", label: "New price from", render: (change) => <>{change.newSource ?? "Unknown"}
      {change.sourcesDiffer ? <div className="text-xs text-muted-foreground">Posted from {change.postedSource}. The two sources may simply disagree.</div> : null}</> },
    { id: "amount", label: "Amount posted", numeric: true, render: (change) => <FinancialValue value={change.postedAmount} currency={change.currency} condition="confirmed"
      reason={change.postedAmount === null ? "The journal's amount cannot be tied to this price alone." : undefined} /> },
    { id: "book", label: "Book", hideable: true, render: () => bookName },
    { id: "period", label: "Period", render: (change) => <>{change.periodLabel ? <div>{change.periodLabel}</div> : null}
      <StatusBadge status={PERIOD_STATES[change.periodState].status} label={PERIOD_STATES[change.periodState].label} /></> },
    { id: "status", label: "Status", render: (change) => { const status = changeStatus(change); return <StatusBadge status={status.status} label={status.label} />; } },
    { id: "action", label: "", srLabel: "Action", render: (change) => {
      const open = change.changeKey === selectedKey;
      return <Button size="sm" variant="outline" aria-expanded={open} aria-label={`${open ? "Hide" : "Review"} ${change.symbol}, valued ${change.valuationDate}`}
        onClick={() => onSelect(open ? null : change.changeKey)}>{open ? "Hide" : "Review"}</Button>;
    } }
  ];
  return (
    <Card>
      <CardHeader>
        <CardTitle>Changed prices</CardTitle>
        <CardDescription>Largest posted amount first within each currency. Checked {formatTimestamp(report.checkedAtUtc)}.</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <StatusBanner role="status" tone={summary.tone} title={summary.title}
          detail={[`${report.postedPriceCount} posted, ${report.unchangedCount} unchanged, ${report.changes.length} listed below.`, ...report.problems].join(" ")} />
        <DenseDataTable ariaLabel="Prices changed after posting" rows={report.changes} getRowId={(change) => change.changeKey} columns={columns}
          emptyText={report.isComplete ? "No posted price has changed for these dates." : "None found so far, but the check is incomplete."} />
      </CardContent>
    </Card>
  );
}

function ChangeDetail({ report, change, onReviewed }: { report: PostedPriceChangeReport; change: PostedPriceChange; onReviewed: (review: PostedPriceReview) => void }) {
  const headingId = useId();
  const path = correctionPath(change, report);
  return (
    <Card role="region" aria-labelledby={headingId}>
      <CardHeader>
        <CardTitle id={headingId}>{change.symbol}, valued {change.valuationDate}</CardTitle>
        <CardDescription>{path.note}</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        <div className="flex flex-wrap gap-4 text-sm">
          <Link className="underline" to={path.href}>{path.label}</Link>
          <Link className="underline" to={journalHref(change, report)}>Open the posted journal</Link>
        </div>
        {change.review && !isCorrected(change) ? (
          <StatusBanner tone="success" title={`Accepted as posted by ${change.review.reviewedBy} at ${formatTimestamp(change.review.reviewedAtUtc)}`} detail={change.review.reason} />
        ) : isCorrected(change) ? null : change.kind === "MarkUnavailable" ? (
          <p className="text-sm text-muted-foreground">There is no new price to accept. Check again when the source is available.</p>
        ) : report.canReview ? <AcceptForm report={report} change={change} onReviewed={onReviewed} /> : (
          <p className="text-xs text-muted-foreground">Accepting a posted price needs Manage ledger reports.</p>
        )}
        <ResearchUsingPricePanel change={change} />
      </CardContent>
    </Card>
  );
}

function AcceptForm({ report, change, onReviewed }: { report: PostedPriceChangeReport; change: PostedPriceChange; onReviewed: (review: PostedPriceReview) => void }) {
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<PageFailure | null>(null);
  const missing = reason.trim() ? null : "Give a reason.";
  const submit = async () => {
    setBusy(true);
    setError(null);
    try {
      onReviewed(await acceptPostedPriceChange(report, change, reason.trim()));
    } catch (failure) {
      setError(describePriceChangeError(failure, "The posted price was not accepted"));
      setBusy(false);
    }
  };
  return (
    <form aria-label="Accept as posted" className="flex max-w-2xl flex-col gap-3" onSubmit={(event) => { event.preventDefault(); if (!missing) void submit(); }}>
      <p className="text-sm text-muted-foreground">If the posted price should stand, say why. This changes no accounting record. If the source changes again, the price returns for review.</p>
      <div className="flex flex-col gap-1.5"><Label htmlFor="price-change-reason">Reason</Label>
        <Input id="price-change-reason" value={reason} maxLength={1000} required disabled={busy} onChange={(event) => setReason(event.target.value)} /></div>
      {error ? <FailureBanner error={error} /> : null}
      <div><Button type="submit" size="sm" busy={busy} busyLabel="Saving…" disabled={missing !== null} disabledReason={missing ?? undefined}>Accept as posted</Button></div>
    </form>
  );
}
