import { LocalDateText } from "@/components/ui/local-date-text";
import { useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { getIntercompanyAgreementOverview } from "@/lib/api/intercompany-agreements.api";
import { overviewProfileOrganization, overviewSectionDestination, type OverviewDestinationSection } from "@/lib/intercompany-overview-destinations";
import type { AgreementOverview, AgreementOverviewBook, OverviewSectionStatus } from "@/types/intercompany-agreements";

const STATE_LABELS: Record<OverviewSectionStatus["state"], string> = {
  Available: "",
  Empty: "None",
  NotPermitted: "No access",
  Unavailable: "Unavailable",
  NotApplicable: "Not applicable"
};

type SectionKey = "profiles" | "accrualSchedules" | "proposals" | "breaks" | "confirmations" | "workItems";
const SECTIONS: { key: SectionKey; label: string }[] = [
  { key: "profiles", label: "Profiles" },
  { key: "accrualSchedules", label: "Accrual schedules" },
  { key: "proposals", label: "Counterpart proposals" },
  { key: "breaks", label: "Aged breaks" },
  { key: "confirmations", label: "Confirmations" },
  { key: "workItems", label: "Cases" }
];

/** One section cell: the count when readable, otherwise the state and its reason. */
export function OverviewSectionCell({ status, label }: { status: OverviewSectionStatus; label: string }) {
  if (status.state === "Available")
    return <span className="font-mono tabular-nums" aria-label={`${label}: ${status.totalCount}${status.isTruncated ? ", more on the source screen" : ""}`}>
      {status.totalCount}{status.isTruncated ? "+" : ""}</span>;
  const text = STATE_LABELS[status.state];
  return <span className={status.state === "Unavailable" ? "text-warning" : "text-muted-foreground"} title={status.reason ?? undefined}
    aria-label={`${label}: ${text}${status.reason ? `. ${status.reason}` : ""}`}>{text}</span>;
}

function BookDetail({ book, asOf }: { book: AgreementOverviewBook; asOf: string }) {
  const rows: { key: OverviewDestinationSection; label: string; status: OverviewSectionStatus; lines: string[] }[] = [
    { key: "profiles", label: "Profiles", status: book.profiles.status, lines: book.profiles.items.map(p => `${p.arrangement.arrangementReference} · revision ${p.arrangement.revisionNumber} · ${p.arrangement.status}`) },
    { key: "accrualSchedules", label: "Accrual schedules", status: book.accrualSchedules.status, lines: book.accrualSchedules.items.map(s => `${s.kind} · ${s.status}${s.activeFrom ? ` from ${s.activeFrom}` : ""}`) },
    { key: "proposals", label: "Counterpart proposals", status: book.proposals.status, lines: book.proposals.items.map(p => `${p.source.transactionId} · ${p.source.effectiveDate} · ${p.status}`) },
    { key: "breaks", label: "Aged breaks", status: book.breaks.status, lines: book.breaks.items.map(b => `${b.transactionId} · ${b.classification} · ${b.ageDays} days (${b.agingBasis})`) },
    { key: "confirmations", label: "Confirmations", status: book.confirmations.status, lines: [
      ...book.confirmations.items.map(c => `${c.asOf} · ${c.status} · net ${c.netTransactionBalance}`),
      ...book.confirmations.findings.map(f => `Finding ${f.code}: ${f.message}`)] },
    { key: "workItems", label: "Cases", status: book.workItems.status, lines: book.workItems.items.map(w => `${w.findingCode} · ${w.state}${w.daysOverdue != null ? ` · ${w.daysOverdue} days overdue` : ""}${w.owner ? ` · ${w.owner}` : ""}`) }
  ];
  const bookLabel = book.bookName ?? book.ledgerBookId;
  return <div className="space-y-3 text-sm" aria-label={`Overview detail for book ${bookLabel}`}>
    {rows.map(row => {
      const destination = overviewSectionDestination(row.key, row.status, book, asOf, row.key === "profiles" ? overviewProfileOrganization(book) : null);
      return <section key={row.label} aria-label={row.label}>
        <div className="flex flex-wrap items-baseline justify-between gap-2">
          <h5 className="font-semibold">{row.label}</h5>
          {destination ? <Link className="text-sm underline underline-offset-4" to={destination.href}
            aria-label={`Open ${row.label.toLowerCase()} for ${bookLabel} in Entity operations, ${destination.tabLabel} tab`}>
            Open in {destination.tabLabel}</Link> : null}
        </div>
        {row.status.state === "Available"
          ? <ul className="list-disc pl-5">{row.lines.map((line, index) => <li key={index}>{line}</li>)}</ul>
          : <p className="text-muted-foreground">{STATE_LABELS[row.status.state]}{row.status.reason ? ` — ${row.status.reason}` : ""}</p>}
        {row.status.isTruncated ? <p className="text-muted-foreground">Showing the first {row.lines.length} of {row.status.totalCount}.{" "}
          {destination ? <>The full list is on the {destination.tabLabel} tab of Entity operations for this book.</> : <>The full list is on its source screen.</>}</p> : null}
      </section>;
    })}
  </div>;
}

/**
 * Read-only overview of one agreement across both parties' books. Each section reports the same
 * access outcome its source screen would, so "No access" here means the source screen would refuse too.
 */
export function IntercompanyAgreementOverview({ agreementId, asOf, initialLedgerBookId, load = getIntercompanyAgreementOverview }: {
  agreementId: string; asOf: string; initialLedgerBookId?: string; load?: typeof getIntercompanyAgreementOverview;
}) {
  const [overview, setOverview] = useState<AgreementOverview | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(true);
  const [reload, setReload] = useState(0);
  const [selected, setSelected] = useState<string | null>(initialLedgerBookId ?? null);
  useEffect(() => {
    const controller = new AbortController(); setBusy(true); setError(null); setOverview(null);
    load(agreementId, { asOf }, { signal: controller.signal }).then(next => { if (!controller.signal.aborted) setOverview(next); })
      .catch(reason => { if (!controller.signal.aborted) setError(reason instanceof Error ? reason.message : "The agreement overview is unavailable."); })
      .finally(() => { if (!controller.signal.aborted) setBusy(false); });
    return () => controller.abort();
  }, [agreementId, asOf, load, reload]);

  const selectedBook = overview?.books.find(book => book.ledgerBookId === selected) ?? null;
  return <section className="space-y-3 rounded-md border border-border p-3" aria-label="Agreement overview">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h4 className="font-semibold">Agreement overview</h4>
      <Button type="button" variant="outline" disabled={busy} onClick={() => setReload(value => value + 1)}>Refresh overview</Button>
    </div>
    {busy ? <p role="status" className="text-sm">Loading the agreement overview…</p> : null}
    {error ? <StatusBanner role="alert" tone="warning" title="Agreement overview unavailable" detail={error} /> : null}
    {overview ? <>
      <p className="text-sm">{overview.header.effectiveStatus} as of <LocalDateText value={overview.header.asOf} />
        {overview.header.daysToExpiry != null ? ` · ends in ${overview.header.daysToExpiry} days` : ""}
        {overview.header.pendingProposalState ? ` · ${overview.header.pendingProposalAction ?? "Pending"} proposal ${overview.header.pendingProposalState}` : ""}</p>
      {overview.upcomingDates.length
        ? <ul className="list-disc pl-5 text-sm" aria-label="Upcoming agreement dates">{overview.upcomingDates.map(date =>
          <li key={`${date.kind}:${date.date}`}>{date.date} · {date.kind} · {date.description}</li>)}</ul>
        : <p className="text-sm text-muted-foreground">No expiry, termination or payment dates in the overview window.</p>}
      {overview.books.length === 0
        ? <p role="status" className="text-sm">No ledger books of either party are available to you.</p>
        : <DenseDataTable<AgreementOverviewBook> rows={overview.books} getRowId={book => book.ledgerBookId}
          ariaLabel="Agreement overview by ledger book" caption={`Agreement activity by ledger book as of ${overview.header.asOf}`}
          emptyText="No ledger books available." columns={[
            { id: "book", label: "Party · book", rowHeader: true, render: book =>
              <Button type="button" variant="ghost" aria-pressed={book.ledgerBookId === selected}
                onClick={() => setSelected(current => current === book.ledgerBookId ? null : book.ledgerBookId)}>
                {book.partyRole} · {book.bookName ?? book.ledgerBookId}</Button> },
            ...SECTIONS.map(section => ({ id: section.key, label: section.label,
              render: (book: AgreementOverviewBook) => <OverviewSectionCell status={book[section.key].status} label={section.label} /> })),
            { id: "journals", label: "Cited journal lines", render: book => <OverviewSectionCell status={book.journalCoverage.status} label="Cited journal lines" /> }
          ]} />}
      {overview.booksTruncated ? <p className="text-sm text-muted-foreground">More books exist than the overview shows. Select a book in the source journals panel to inspect it.</p> : null}
      {selectedBook ? <BookDetail book={selectedBook} asOf={overview.header.asOf} /> : null}
      {overview.diagnostics.length ? <TechnicalDetails label="Overview diagnostics"><ul className="list-disc pl-5 text-sm">
        {overview.diagnostics.map((diagnostic, index) => <li key={index}>{diagnostic}</li>)}</ul></TechnicalDetails> : null}
    </> : null}
    <p className="text-sm text-muted-foreground">Overview is read-only and advisory. It does not post journals, settle cash or change consolidation matching.</p>
  </section>;
}
