import { useEffect, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { ApiError } from "@/lib/api-errors";
import { Select } from "@/components/ui/select";
import { FinancialValue } from "@/components/meridian/financial-value";
import { formatTimestamp } from "@/lib/format";
import { getExecutionJournalEntries, getLedgerBooks } from "@/lib/ledger-reports-api";
import { WORKSTATION_ROUTE_CATALOG, workstationRouteWithQuery } from "@/lib/workspace";
import type { JournalOrder } from "@/lib/api/execution-workflows.api";
import type { LedgerBook, LedgerPostedJournalEntry } from "@/types";

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function isLedgerFillId(value: string) {
  return GUID.test(value) && value !== "00000000-0000-0000-0000-000000000000";
}

/** The book whose fund-structure node is exactly this account, when one exists; never a guess. */
export function bookForAccount(books: readonly LedgerBook[], accountId: string): LedgerBook | null {
  const matches = books.filter((book) => book.fundStructureNodeKind === "Account"
    && book.fundStructureNodeId.toLowerCase() === accountId.toLowerCase());
  return matches.length === 1 ? matches[0] : null;
}

/** The order id and each fill id that can be a ledger fill identifier (GUIDs only). */
export function executionLookups(order: Pick<JournalOrder, "orderId" | "events">): ({ orderId: string } | { fillId: string })[] {
  const fillIds = [...new Set(order.events.flatMap((event) => event.activityFill?.fillId && isLedgerFillId(event.activityFill.fillId) ? [event.activityFill.fillId.toLowerCase()] : []))];
  return [{ orderId: order.orderId }, ...fillIds.map((fillId) => ({ fillId }))];
}

type Props = {
  order: JournalOrder;
  initialBookId?: string;
  onInspect?: (link: HTMLAnchorElement, bookId: string, entryId: string) => void;
  onReady?: (section: HTMLElement) => void;
};

function readError(reason: unknown) {
  if (reason instanceof ApiError && [401, 403].includes(reason.status)) return "Ledger permission check failed.";
  return reason instanceof Error && reason.message ? reason.message : "Ledger evidence is unavailable.";
}

export function OrderLedgerPostings(props: Props) {
  const { order } = props;
  return <BookSelection key={order.accountId} {...props} />;
}

function BookSelection(props: Props) {
  const { order } = props;
  const [books, setBooks] = useState<LedgerBook[] | null>(null);
  const [failure, setFailure] = useState("");
  const [revision, setRevision] = useState(0);
  const [chosen, setChosen] = useState(props.initialBookId ?? "");
  useEffect(() => {
    const controller = new AbortController();
    void getLedgerBooks({ signal: controller.signal, allowDevelopmentFallback: false }).then(
      result => { if (!controller.signal.aborted) setBooks(result); },
      reason => { if (!controller.signal.aborted) setFailure(readError(reason)); }
    );
    return () => controller.abort();
  }, [revision]);
  const matched = books && bookForAccount(books, order.accountId);
  const book = matched ?? books?.find(candidate => candidate.ledgerBookId === chosen);
  const container = useRef<HTMLElement>(null);
  const { onReady } = props;
  useEffect(() => {
    if ((failure || books) && !book && container.current) onReady?.(container.current);
  }, [failure, books, book, onReady]);
  const lookups = executionLookups(order);
  return (
    <section ref={container} tabIndex={-1} aria-label="Ledger postings" className="mt-3 space-y-2 border-t border-border pt-3 text-xs">
      <h4 className="text-sm font-semibold">Ledger postings</h4>
      {failure || books?.length === 0 ? <>
        <p role="alert">Ledger books unavailable. {failure || "No books are available to search."}</p>
        <Button size="sm" variant="outline" onClick={() => { setBooks(null); setFailure(""); setRevision(value => value + 1); }}>Retry ledger books</Button>
      </> : !books ? <p role="status">Loading ledger books…</p> : !matched ? (
        <label className="block">Ledger book for account {order.accountId}
          <Select className="mt-1" value={book?.ledgerBookId ?? ""} onChange={event => setChosen(event.target.value)}>
            <option value="">Choose the book this account posts to</option>
            {books.map(candidate => <option key={candidate.ledgerBookId} value={candidate.ledgerBookId}>{candidate.displayName} · {candidate.baseCurrency}</option>)}
          </Select>
        </label>
      ) : null}
      {book && <PostingResults key={JSON.stringify([book.ledgerBookId, order.scope, order.attemptId, lookups])}
        {...props} book={book} sources={lookups} />}
    </section>
  );
}

type Lookup = ReturnType<typeof executionLookups>[number];
type Result = { entries: LedgerPostedJournalEntry[] } | { error: string };

function groupEntries(sources: Lookup[], results: Record<number, Result>) {
  const fills = new Map<string, string>();
  const entries = new Map<string, LedgerPostedJournalEntry>();
  sources.forEach((source, index) => {
    const result = results[index];
    if (!result || !("entries" in result)) return;
    for (const entry of result.entries) {
      const id = entry.journalEntryId;
      entries.set(id, entry);
      if ("fillId" in source) fills.set(id, source.fillId);
    }
  });
  const groups = { fill: [], order: [], unattributed: [] } as Record<"fill" | "order" | "unattributed", LedgerPostedJournalEntry[]>;
  for (const entry of [...entries.values()].sort((a, b) => a.timestamp.localeCompare(b.timestamp))) {
    if (fills.has(entry.journalEntryId)) groups.fill.push(entry);
    else if (entry.execution?.fillId) groups.unattributed.push(entry);
    else groups.order.push(entry);
  }
  return { groups, fills };
}

function PostingResults({ order, book, sources, onInspect, onReady }: Props & { book: LedgerBook; sources: Lookup[] }) {
  // The parent remounts this batch whenever the account, book, attempt or lookup identifiers change.
  const [pending, setPending] = useState(() => sources.map((source, index) => ({ source, index })));
  const [results, setResults] = useState<Record<number, Result>>({});
  const section = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const controller = new AbortController();
    for (const { source, index } of pending) {
      const record = (result: Result) => {
        if (!controller.signal.aborted) setResults(previous => ({ ...previous, [index]: result }));
      };
      void getExecutionJournalEntries(book.ledgerBookId, source, { signal: controller.signal })
        .then(entries => {
          if (!Array.isArray(entries) || entries.some(entry =>
            entry.ledgerBookId?.toLowerCase() !== book.ledgerBookId.toLowerCase()
            || ("fillId" in source && entry.execution?.fillId && entry.execution.fillId.toLowerCase() !== source.fillId)
            || ("orderId" in source && entry.execution?.orderId && entry.execution.orderId !== source.orderId))) {
            throw new Error("The response could not be verified for this book and identifier.");
          }
          record({ entries });
        }).catch(reason => record({ error: readError(reason) }));
    }
    return () => controller.abort();
  }, [book.ledgerBookId, pending]);

  const errors = pending.filter(({ index }) => results[index] && "error" in results[index]);
  const completed = Object.keys(results).length;
  const busy = completed < sources.length;
  useEffect(() => {
    if (!busy && section.current) onReady?.(section.current);
  }, [busy, onReady]);
  const successful = completed - errors.length;
  const orderStatus = !results[0] ? "pending" : "entries" in results[0] ? "complete" : "failed";
  const searchedFills = successful - (orderStatus === "complete" ? 1 : 0);
  const { groups, fills } = groupEntries(sources, results);
  const skipped = order.events.filter(event => event.activityFill && !isLedgerFillId(event.activityFill.fillId)).length;
  const headings = {
    fill: "Matched by recorded fill ID",
    order: "Associated by order ID only",
    unattributed: "Cannot be attributed to this attempt"
  };
  function retry() {
    setResults(Object.fromEntries(Object.entries(results).filter(([, result]) => "entries" in result)));
    setPending(errors);
  }

  return <div ref={section} tabIndex={-1} className="space-y-2" aria-busy={busy}>
    <p className="font-semibold">{book.displayName} · {book.baseCurrency}</p>
    <p>Order lookup {orderStatus} ·
      {" "}{searchedFills} of {sources.length - 1} fill IDs searched
      {skipped > 0 && <> · {skipped} provider {skipped === 1 ? "fill ID" : "fill IDs"} unsupported by the ledger</>}</p>
    {busy && <p role="status">Looking up postings…</p>}
    {errors.length > 0 && <div role="alert">
      <strong>{successful ? "Partial results" : "Ledger lookup unsuccessful"}</strong>
      {errors.map(({ index, source }) => {
        const result = results[index];
        return <p key={index}>{"fillId" in source ? "Fill " + source.fillId : "Order " + source.orderId} · {"error" in result && result.error}</p>;
      })}
      <Button size="sm" variant="outline" disabled={busy} onClick={retry}>Retry failed lookups</Button>
    </div>}
    {!busy && !errors.length && !Object.values(groups).some(group => group.length) &&
      <p role="status">No postings in {book.displayName} recorded this order{sources.length > 1 ? " or its searched fill IDs" : ""}.</p>}
    {(Object.keys(groups) as Array<keyof typeof groups>).map(kind => groups[kind].length > 0 && <div key={kind}>
      <h5 className="font-semibold">{headings[kind]}</h5>
      {kind !== "fill" && <p>{kind === "order" ? "An order ID can be reused. These postings cannot be attributed to the selected attempt." : "These postings share the order ID but have no verified fill match for this attempt."}</p>}
      <ul className="space-y-1" aria-label={headings[kind]}>
        {groups[kind].map(entry => (
          <li key={entry.journalEntryId} className="flex flex-wrap items-baseline gap-x-2">
            <Link className="font-mono underline underline-offset-4"
              data-journal-entry={entry.journalEntryId}
              onClick={event => onInspect?.(event.currentTarget, book.ledgerBookId, entry.journalEntryId)}
              state={{ fromTradeJournal: Boolean(onInspect) }}
              to={workstationRouteWithQuery("accountingJournalEntryDetail", {
                journalEntryId: entry.journalEntryId, periodId: entry.periodId, ledgerBookId: book.ledgerBookId,
                orderId: order.orderId, attemptId: order.attemptId, returnTo: WORKSTATION_ROUTE_CATALOG.tradingOrders
              })}>{entry.journalEntryId}</Link>
            <span>{formatTimestamp(entry.timestamp)}</span>
            <span className="text-muted-foreground">{entry.description}</span>
            <FinancialValue value={entry.totalDebits} currency={book.baseCurrency} basis="Total debits" reason="The posting does not report a data condition." />
            {(fills.get(entry.journalEntryId) ?? entry.execution?.fillId) && <span>Fill {fills.get(entry.journalEntryId) ?? entry.execution?.fillId}</span>}
          </li>
        ))}
      </ul>
    </div>)}
  </div>;
}
