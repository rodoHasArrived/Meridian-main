import { useEffect, useId, useRef, useState } from "react";
import { Link, useLocation } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { LocalDateText } from "@/components/ui/local-date-text";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { TimeText } from "@/components/ui/time-text";
import { readCloseEvidence, validLockVersion, type CloseEvidence, type EvidenceQuery, type LockedJournal } from "@/lib/api/month-close-evidence.api";
import { isApiError } from "@/lib/api-errors";
import { formatEnumLabel } from "@/lib/display-labels";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { normalizeFundAccountGuid } from "@/lib/fund-account-scope";
import { formatTaxDecimal as decimal } from "@/lib/ledger-tax-results-format";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import type { LedgerMonthClose, LedgerMonthClosePeriod } from "@/types/ledger-month-close";

const initial: EvidenceQuery = { history: false, referenceId: "", offset: 0 };

function problem(error: unknown) {
  switch (isApiError(error) ? error.status : null) {
    case 400: return "Check the reference ID and reload the month to confirm the lock version.";
    case 401: case 403: return "Sign in with permission to read ledger reports for this book.";
    case 404: return "No snapshot was found for this lock in your scope. Check the month and book access.";
    case 409: return "The lock changed or its evidence failed verification. Check the month again before relying on it.";
    case 501: return "Close history requires a ledger that retains snapshots. Ask the administrator to check ledger configuration and ownership.";
    case 503: return "The ledger could not read this lock. Check service availability and retry.";
    default: return "The service did not return complete evidence for this lock. Retry or check the month again.";
  }
}

export function MonthCloseEvidence({ month, expanded }: { month: LedgerMonthClose; expanded: boolean }) {
  const [open, setOpen] = useState(expanded);
  const id = useId();
  const period = month.periods.find(row => row.periodId === month.periodId);
  if (period?.status !== "HardClosed" || !validLockVersion(period.version)) {
    return <StatusBanner tone="warning" title="Lock evidence unavailable" detail="Check the month again. The ledger did not identify a locked period and version." />;
  }
  return <section aria-label="Lock evidence" className="space-y-3 rounded-sm border border-border p-3">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <div>
        <h4 className="font-semibold">Journals at lock · {period.label} · version {period.version}</h4>
        <p className="text-xs text-muted-foreground">{month.bookName} · <LocalDateText value={period.startDate} /> – <LocalDateText value={period.endDate} /> · Whole book · Current base currency {month.currency}</p>
      </div>
      <Button variant="outline" aria-expanded={open} aria-controls={id} onClick={() => setOpen(value => !value)}>
        {open ? "Hide lock evidence" : "Inspect lock evidence"}
      </Button>
    </div>
    <div id={id} hidden={!open}>{open ? <Snapshot book={month.ledgerBookId} period={period} /> : null}</div>
  </section>;
}

function Snapshot({ book, period }: { book: string; period: LedgerMonthClosePeriod }) {
  const id = useId();
  const [query, setQuery] = useState(initial);
  const [draft, setDraft] = useState("");
  const [page, setPage] = useState<CloseEvidence | null>(null);
  const [failure, setFailure] = useState("");
  const identity = useRef<string | null>(null);
  const invalid = !!draft.trim() && (!normalizeFundAccountGuid(draft) || draft.trim() === "00000000-0000-0000-0000-000000000000");

  useEffect(() => {
    const controller = new AbortController();
    void readCloseEvidence(book, period, query, controller.signal).then(result => {
      if (controller.signal.aborted) return;
      const lock = result.closeEventId + result.contentHashSha256;
      if (identity.current && identity.current !== lock) throw new Error("The lock changed.");
      identity.current = lock;
      setPage(result);
    }).catch(error => {
      if (!controller.signal.aborted) setFailure(problem(error));
    });
    return () => controller.abort();
  }, [book, period, query]);

  function load(next: EvidenceQuery) {
    setPage(null);
    setFailure("");
    setQuery(next);
  }

  return <div className="space-y-3">
    <p className="text-xs text-muted-foreground">The snapshot shows what the ledger retained at lock. Later changes and report certification are separate.</p>
    <form className="flex flex-wrap items-end gap-2" onSubmit={event => {
      event.preventDefault();
      if (!invalid) load({ ...query, offset: 0, referenceId: draft.trim() });
    }}>
      <FormRow label="Journal population" labelFor={id + "-population"}>
        <Select id={id + "-population"} value={query.history ? "history" : "month"}
          onChange={event => load({ ...query, history: event.currentTarget.value === "history", offset: 0 })}>
          <option value="month">Selected month</option>
          <option value="history">Other periods through cutoff</option>
        </Select>
      </FormRow>
      <div className="min-w-64 flex-1">
        <FormRow label="Journal, line, source event, security or instrument ID" labelFor={id + "-reference"}>
          <Input id={id + "-reference"} value={draft} placeholder="All references" aria-invalid={invalid}
            aria-describedby={invalid ? id + "-error" : undefined} onChange={event => setDraft(event.currentTarget.value)} />
        </FormRow>
      </div>
      <Button type="submit" variant="outline" disabled={invalid} disabledReason={invalid ? "Enter a valid ID." : undefined}>Find journals</Button>
      {draft || query.referenceId ? <Button type="button" variant="outline" onClick={() => {
        setDraft(""); load({ ...query, offset: 0, referenceId: "" });
      }}>Clear reference</Button> : null}
    </form>
    {invalid ? <p id={id + "-error"} role="alert">Use the complete ID, including its hyphens.</p> : null}
    {query.history ? <p className="text-xs">Other periods can include both prior balances and overlapping adjustment periods.</p> : null}
    {query.referenceId ? <p className="break-all font-mono text-xs">Applied reference · {query.referenceId}</p> : null}
    {failure ? <>
      <StatusBanner role="alert" tone="warning" title="Lock evidence unavailable" detail={failure} />
      <Button variant="outline" onClick={() => load({ ...query })}>Retry evidence</Button>
    </> : page ? <EvidencePage page={page} move={offset => load({ ...query, offset })} />
      : <p role="status">Reading the retained close…</p>}
  </div>;
}

function EvidencePage({ page, move }: { page: CloseEvidence; move: (offset: number) => void }) {
  const { hash, search } = useLocation();
  const pinned = hash === "#month-lock" && new URLSearchParams(search).has("lockVersion");
  const lock = new URLSearchParams({ ledgerBookId: page.ledgerBookId, periodId: page.periodId, lockVersion: page.periodVersion });
  const end = page.offset + page.journals.length;
  return <>
    <div className="space-y-1 border-y border-border py-2 text-xs">
      <p className="font-semibold">Locked by {page.closedBy || "an unrecorded actor"} · <TimeText value={page.closedAt} precision="second" /></p>
      <p>{page.periodCount} in this month · {page.historyCount} in other periods through cutoff</p>
      <p className="break-all font-mono text-muted-foreground">Close event · {page.closeEventId}</p>
      <p className="break-all font-mono text-muted-foreground">Snapshot SHA-256 · {page.contentHashSha256}</p>
      {!pinned ? <p>
        <Link className="underline" to={"/accounting/workflow?" + lock + "#month-lock"} target="_blank" rel="noopener noreferrer">
          Open this lock in a new tab
        </Link> · Bookmark that tab to return to this version. The link omits search filters.
      </p> : null}
    </div>
    <div className="flex flex-wrap items-center gap-2">
      <p role="status" className="mr-auto">{page.matchingCount
        ? `Journals ${page.offset + 1}–${end} of ${page.matchingCount}`
        : page.referenceId ? "No journals match this reference in the selected population."
          : page.history ? "No journals from other periods were retained." : "No journals were assigned to this month."}</p>
      {page.offset > 0 ? <Button variant="outline" onClick={() => move(Math.max(0, page.offset - page.pageSize))}>Previous journals</Button> : null}
      {end < page.matchingCount ? <Button variant="outline" onClick={() => move(end)}>Next journals</Button> : null}
    </div>
    <div className="divide-y divide-border">{page.journals.map(journal =>
      <Journal key={journal.journalEntryId} ledgerBookId={page.ledgerBookId} journal={journal} />)}</div>
  </>;
}

const columns: DenseDataTableColumn<LockedJournal["lines"][number]>[] = [
  { id: "account", label: "Account", rowHeader: true, render: line => <>
    <p>{line.account} · {formatEnumLabel(line.accountType)}</p>
    <p className="text-xs">{[line.financialAccountId, line.symbol].filter(Boolean).join(" · ")}</p>
    {line.securityId ? <p className="text-xs">Security · {line.securityId}</p> : null}
    {line.instrumentId ? <p className="text-xs">Instrument · {line.instrumentId}</p> : null}
    <p className="font-mono text-xs text-muted-foreground">{line.entryId}</p>
  </> },
  { id: "debit", label: "Debit", numeric: true, render: line => decimal(line.debit, 2) },
  { id: "credit", label: "Credit", numeric: true, render: line => decimal(line.credit, 2) },
  { id: "currency", label: "Functional currency", render: line => line.currency?.functionalCurrency ?? VALUE_STATE_LABELS.unavailable },
  { id: "transaction", label: "Original transaction", render: ({ currency }) => currency ? <>
    <p>{currency.transactionCurrency} · Dr {decimal(currency.transactionDebit, 2)} · Cr {decimal(currency.transactionCredit, 2)}</p>
    <p className="text-xs">Rate to {currency.functionalCurrency} · {decimal(currency.fxRateToFunctional)}</p>
  </> : VALUE_STATE_LABELS.unavailable }
];

function Journal({ ledgerBookId, journal }: { ledgerBookId: string; journal: LockedJournal }) {
  const query = new URLSearchParams({ ledgerBookId, periodId: journal.periodId, journalEntryId: journal.journalEntryId });
  return <details className="space-y-2 py-2">
    <summary className="cursor-pointer break-words font-medium">
      <LocalDateText value={journal.accountingDate} /> · {journal.description} · {formatEnumLabel(journal.accountingBasis)} · {formatEnumLabel(journal.postingKind)}
    </summary>
    <div className="grid gap-1 break-all text-xs text-muted-foreground lg:grid-cols-2">
      <p>Journal · {journal.journalEntryId}</p><p>Period · {journal.periodId}</p>
      <p>Recorded · <TimeText value={journal.recordedAt} precision="second" /></p><p>Policy · {journal.accountingPolicyId} · {journal.accountingPolicyVersion}</p>
      {journal.securityId ? <p>Journal security · {journal.securityId}</p> : null}
      <p>Source event · {journal.sourceEventId ?? VALUE_STATE_LABELS.unavailable}</p>
      <p>Source journal · {journal.sourceJournalEntryId ?? VALUE_STATE_LABELS.unavailable}</p>
    </div>
    {journal.lines.some(line => !line.currency) ? <p className="text-xs">The ledger did not retain currency evidence for every line.</p> : null}
    <DenseDataTable columns={columns} rows={journal.lines} ariaLabel={"Locked lines for " + journal.description}
      getRowId={line => line.entryId} emptyText="No retained lines." />
    <p className="text-xs">
      <Link className="underline" to={routes.accountingJournalEntryDetail + "?" + query} target="_blank" rel="noopener noreferrer">
        Open current posted journal in a new tab
      </Link> · Current evidence may differ from the lock.
    </p>
  </details>;
}
