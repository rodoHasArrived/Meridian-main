/** Chooses one ledger book, keeps it in the address, and renders the page for it. */
import { useCallback, useEffect, useState, type ReactNode } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { getLedgerBooks } from "@/lib/ledger-reports-api";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import type { LedgerBook } from "@/types";

export interface PageFailure { title: string; detail: string; retryable: boolean }
export type PageLoad<T> = { state: "loading" } | { state: "error"; error: PageFailure } | { state: "ready"; data: T };

export function FailureBanner({ error, onRetry }: { error: PageFailure; onRetry?: () => void }) {
  return (
    <>
      <StatusBanner role="alert" tone="danger" title={error.title} detail={error.detail} />
      {error.retryable && onRetry ? <div><Button size="sm" variant="outline" onClick={onRetry}>Try again</Button></div> : null}
    </>
  );
}

export function LedgerBookPicker({ id, describeError, children }: {
  id: string; describeError: (error: unknown, title: string) => PageFailure; children: (book: LedgerBook) => ReactNode;
}) {
  const [search, setSearch] = useSearchParams();
  const bookId = search.get("ledgerBookId")?.trim() ?? "";
  const [books, setBooks] = useState<PageLoad<LedgerBook[]>>({ state: "loading" });

  const readBooks = useCallback(async (signal?: AbortSignal) => {
    setBooks({ state: "loading" });
    try {
      const data = await getLedgerBooks({ signal, allowDevelopmentFallback: false });
      if (!signal?.aborted) setBooks({ state: "ready", data });
    } catch (error) {
      if (!signal?.aborted) setBooks({ state: "error", error: describeError(error, "Could not load the ledger books") });
    }
  }, [describeError]);
  useEffect(() => {
    const controller = new AbortController();
    void readBooks(controller.signal);
    return () => controller.abort();
  }, [readBooks]);
  const book = books.state === "ready" ? books.data.find((candidate) => candidate.ledgerBookId === bookId) ?? null : null;

  return (
    <>
      {books.state === "loading" ? <StatusBanner role="status" tone="info" title="Loading ledger books" /> : null}
      {books.state === "error" ? <FailureBanner error={books.error} onRetry={() => void readBooks()} /> : null}
      {books.state === "ready" && books.data.length === 0 ? (
        <StatusBanner tone="info" title="There are no ledger books in this company" detail={<>Create one in <Link className="underline" to={WORKSTATION_ROUTE_CATALOG.accountingConfigure}>Configure</Link>, then return here.</>} />
      ) : null}
      {books.state === "ready" && books.data.length > 0 ? (
        <div className="flex max-w-md flex-col gap-1.5">
          <Label htmlFor={id}>Ledger book</Label>
          <Select id={id} value={book?.ledgerBookId ?? ""} placeholder="Choose a book" onChange={(event) => {
            const next = event.target.value;
            setSearch((current) => { const params = new URLSearchParams(current); params.set("ledgerBookId", next); return params; }, { replace: true });
          }}>
            {books.data.map((candidate) => <option key={candidate.ledgerBookId} value={candidate.ledgerBookId}>{`${candidate.displayName} (${candidate.baseCurrency}, ${candidate.fundProfileId})`}</option>)}
          </Select>
        </div>
      ) : null}
      {bookId && books.state === "ready" && books.data.length > 0 && !book ? (
        <StatusBanner tone="warning" title="The linked ledger book is not available" detail="It does not exist in this company, or you cannot read it. Choose another book." />
      ) : null}
      {book ? children(book) : null}
    </>
  );
}
