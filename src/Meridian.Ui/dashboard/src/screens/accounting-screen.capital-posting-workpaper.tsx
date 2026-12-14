import { useId, useState } from "react";
import { Link } from "react-router-dom";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Button } from "@/components/ui/button";
import { FormRow } from "@/components/ui/form";
import { Select } from "@/components/ui/select";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { formatTaxAmount as formatAmount } from "@/lib/ledger-tax-results-format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { workstationRouteWithQuery } from "@/lib/workspace";
import type { LedgerBook } from "@/types";
import { OperationError, useEntityData } from "./accounting-screen.entity-operations.shared";

interface PostingRow {
  draftId?: string | null;
  journalEntryId?: string | null;
  periodId?: string | null;
  fundEventId?: string | null;
  capitalAccountId?: string | null;
  investorId?: string | null;
  status: string;
  currency?: string | null;
  activityAmount?: string | null;
  ledgerAmount?: string | null;
  issue?: string | null;
}

interface CapitalPostingWorkpaper {
  ledgerBookId: string;
  fundProfileId: string;
  isComplete: boolean;
  rows: PostingRow[];
  currencyTotals: {
    currency: string;
    pendingActivity: string;
    postedActivity: string;
    postedLedgerAmount: string;
    difference: string;
  }[];
}

export function CapitalPostingWorkpaperPanel({ search }: { search: string }) {
  const [open, setOpen] = useState(false);
  const panelId = useId();
  const query = new URLSearchParams(search);
  const isFiltered = ["capitalAccountId", "fundEventId", "investorId", "currency"].some(key => query.get(key)?.trim());
  const fundProfileId = query.get("fundProfileId")?.trim() ?? "";
  const ledgerBookId = query.get("ledgerBookId")?.trim() ?? "";
  return <section className="panel-surface space-y-4 p-4" aria-label="Capital posting workpaper">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <h3 className="workspace-section-title">Posted and pending capital</h3>
      {isFiltered ? <Link className="text-primary underline" to={workstationRouteWithQuery("accountingCapitalAccounts", { fundProfileId, ledgerBookId })}>Open book-wide capital accounts</Link>
        : <Button variant="outline" aria-controls={panelId} aria-expanded={open} onClick={() => setOpen(value => !value)}>
          {open ? "Hide workpaper" : "Review posting workpaper"}
        </Button>}
    </div>
    <div id={panelId}>{open && !isFiltered && <BookWorkpaper key={search} fundProfileId={fundProfileId} initialBook={ledgerBookId} />}</div>
  </section>;
}

function BookWorkpaper({ fundProfileId, initialBook }: { fundProfileId: string; initialBook: string }) {
  const fieldId = useId();
  const [selection, setSelection] = useState(initialBook);
  const bookListPath = fundProfileId ? UI_API_ROUTES.LedgerBooks + "?" + new URLSearchParams({ fundProfileId }) : UI_API_ROUTES.LedgerBooks;
  const books = useEntityData<LedgerBook[]>(bookListPath);
  const eligible = (books.data ?? []).filter(book => book.fundStructureNodeKind === "Entity" &&
    (!fundProfileId || book.fundProfileId === fundProfileId) && (!initialBook || book.ledgerBookId === initialBook));
  const book = eligible.find(item => item.ledgerBookId === selection) ?? (eligible.length === 1 ? eligible[0] : null);
  const path = book ? UI_API_ROUTES.LedgerPrivateCapitalPostingWorkpaper + "?" + new URLSearchParams({ ledgerBookId: book.ledgerBookId }) : null;
  const load = useEntityData<CapitalPostingWorkpaper>(path);
  const result = load.data;
  const scopeMatches = result && book && result.ledgerBookId === book.ledgerBookId && result.fundProfileId === book.fundProfileId;
  return <div className="space-y-3">
    <FormRow label="Capital posting ledger book" labelFor={fieldId}>
      <Select id={fieldId} placeholder="Select a ledger book" value={book?.ledgerBookId ?? ""} onChange={event => setSelection(event.currentTarget.value)}>
        {eligible.map(item => <option key={item.ledgerBookId} value={item.ledgerBookId}>{item.displayName} · {item.baseCurrency}</option>)}
      </Select>
    </FormRow>
    <OperationError error={books.error ?? load.error} />
    {books.loading || load.loading ? <p role="status">Loading capital posting evidence…</p> : null}
    {books.data && eligible.length === 0 ? <p role="status">No eligible ledger book in this scope.</p> : null}
    {result && !scopeMatches ? <OperationError error="Returned evidence does not match the selected fund and ledger book." /> : null}
    {scopeMatches ? <>
      <p className="text-sm">Submitted and approved subscriptions and redemptions appear as pending until their scoped journal posting is evidenced.</p>
      <Button size="sm" variant="outline" onClick={load.refresh}>Refresh posting evidence</Button>
      {!result.isComplete && <p role="alert">The workpaper is incomplete. Review the source exceptions before relying on currency totals.</p>}
      <TableWorkbench workbenchId="capital-posting-by-currency" sourceKey={result.ledgerBookId}
        rows={result.currencyTotals} getRowId={row => row.currency} getSearchText={row => row.currency}
        sourceDescription="Evidenced capital activity and investor equity in the selected book, grouped by denomination."
        ariaLabel="Capital posting totals by currency" emptyText="No currency totals for this book." completePopulation={result.isComplete}
        columns={[
          { id: "currency", label: "Currency", rowHeader: true, exportValue: row => row.currency, render: row => row.currency },
          { id: "pending", label: "Pending activity", exportValue: row => row.pendingActivity, exportType: "decimal", render: row => formatAmount(row.pendingActivity, row.currency) },
          { id: "posted", label: "Posted activity", exportValue: row => row.postedActivity, exportType: "decimal", render: row => formatAmount(row.postedActivity, row.currency) },
          { id: "ledger", label: "Posted ledger amount", exportValue: row => row.postedLedgerAmount, exportType: "decimal", render: row => formatAmount(row.postedLedgerAmount, row.currency) },
          { id: "difference", label: "Ledger less posted activity", exportValue: row => row.difference, exportType: "decimal", render: row => formatAmount(row.difference, row.currency) }
        ]} />
      <TableWorkbench workbenchId="capital-posting-sources" sourceKey={result.ledgerBookId} rows={result.rows}
        getRowId={row => JSON.stringify([row.draftId, row.journalEntryId, row.capitalAccountId, row.fundEventId, row.investorId, row.currency, row.issue])}
        getSearchText={row => [row.draftId, row.journalEntryId, row.fundEventId, row.capitalAccountId, row.investorId, row.status, row.currency, row.issue].join(" ")}
        sourceDescription="Retained drafts, linked journals and posting exceptions for the selected ledger book."
        ariaLabel="Capital posting sources" emptyText="No supported capital activity in this book." completePopulation={result.isComplete}
        columns={[
          { id: "event", label: "Fund event", rowHeader: true, exportValue: row => row.fundEventId ?? "", render: row => row.fundEventId ?? "Unidentified" },
          { id: "account", label: "Capital account", exportValue: row => row.capitalAccountId ?? "", render: row => row.capitalAccountId ?? "Unidentified" },
          { id: "investor", label: "Investor", exportValue: row => row.investorId ?? "", render: row => row.investorId ?? "Unassigned" },
          { id: "status", label: "Posting state", exportValue: row => row.status, render: row => row.status },
          { id: "activity", label: "Activity amount", exportValue: row => row.activityAmount ?? "", exportType: "decimal", render: row => formatAmount(row.activityAmount ?? null, row.currency ?? "") },
          { id: "ledger", label: "Ledger amount", exportValue: row => row.ledgerAmount ?? "", exportType: "decimal", render: row => formatAmount(row.ledgerAmount ?? null, row.currency ?? "") },
          { id: "issue", label: "Exception", exportValue: row => row.issue ?? "", render: row => row.issue ?? VALUE_STATE_LABELS.unavailable },
          { id: "evidence", label: "Journal evidence", exportValue: row => [row.draftId, row.journalEntryId].filter(Boolean).join(" / "), render: row => <div className="grid gap-1">
            {row.draftId && (row.periodId ? <Link className="text-primary underline" to={workstationRouteWithQuery("accountingJournalEntryDetail", {
              fundProfileId: result.fundProfileId, ledgerBookId: result.ledgerBookId, periodId: row.periodId, journalEntryId: row.draftId
            })}>Draft {row.draftId}</Link> : <span>Draft {row.draftId}</span>)}
            {row.journalEntryId && (row.periodId ? <Link className="text-primary underline" to={workstationRouteWithQuery("accountingJournalEntryDetail", {
              fundProfileId: result.fundProfileId, ledgerBookId: result.ledgerBookId, periodId: row.periodId, journalEntryId: row.journalEntryId
            })}>Journal {row.journalEntryId}</Link> : <span>Journal {row.journalEntryId}</span>)}
          </div> }
        ]} />
    </> : null}
  </div>;
}
