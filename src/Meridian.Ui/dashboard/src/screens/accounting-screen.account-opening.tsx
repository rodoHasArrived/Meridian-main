import { useCallback, useEffect, useId, useRef, useState, type ReactNode } from "react";
import { Link } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { LocalDateText } from "@/components/ui/local-date-text";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { getLedgerAccountOpening, postLedgerAccountOpening, type LedgerAccountOpeningChoice } from "@/lib/api/ledger-account-opening.api";
import { ApiResponseFormatError, isApiError } from "@/lib/api-errors";
import { isExchangeStageId } from "@/lib/workstation-endpoints.lot-exchange";
import { normalizeLocalWorkstationRoute, workstationRoute, workstationRouteWithQuery } from "@/lib/workspace";
import { formatUtcTimestamp } from "@/lib/format";
import { formatTaxAmount, formatTaxDecimal } from "@/lib/ledger-tax-results-format";
import { LedgerBookSelection } from "@/screens/accounting-screen.fiscal-year-close";
import type { LedgerAccountOpening, LedgerAccountOpeningLot, LedgerAccountOpeningPosition, LedgerAccountOpeningReview } from "@/types/ledger-account-opening";

export function AccountOpeningPanel({ initialBookId }: { initialBookId?: string }) {
  const panelId = useId();
  const [open, setOpen] = useState(false);
  return <section className="panel-surface space-y-4 p-4" aria-label="Opening balances">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h3 className="workspace-section-title">Opening balances</h3>
        <p className="text-sm text-muted-foreground">Start an account's books from its closing statement and lot file.</p>
      </div>
      <Button variant="outline" aria-expanded={open} aria-controls={panelId} onClick={() => setOpen(value => !value)}>
        {open ? "Hide opening balances" : "Review opening balances"}
      </Button>
    </div>
    <div id={panelId} hidden={!open}>{open
      ? <LedgerBookSelection key={initialBookId} initialBookId={initialBookId}>{book => <AccountOpening key={book.ledgerBookId} ledgerBookId={book.ledgerBookId} />}</LedgerBookSelection>
      : null}</div>
  </section>;
}

function AccountOpening({ ledgerBookId }: { ledgerBookId: string }) {
  const fieldId = useId();
  const [choice, setChoice] = useState<LedgerAccountOpeningChoice>({});
  const [opening, setOpening] = useState<LedgerAccountOpening | null>(null);
  const [busy, setBusy] = useState<"read" | "post" | null>("read");
  const [failure, setFailure] = useState("");
  const active = useRef<AbortController | null>(null);

  const request = useCallback(async (next: LedgerAccountOpeningChoice, reviewToken?: string) => {
    const controller = new AbortController();
    const { signal } = controller;
    active.current?.abort();
    active.current = controller;
    if (!reviewToken) setOpening(value => value && { ...value, review: null });
    setBusy(reviewToken ? "post" : "read");
    setFailure("");
    try {
      const { accountId, statementDate, lotFileId } = next;
      const result = reviewToken && accountId && statementDate
        ? await postLedgerAccountOpening(ledgerBookId, { accountId, statementDate, lotFileId: lotFileId ?? null, reviewToken }, signal)
        : await getLedgerAccountOpening(ledgerBookId, next, signal);
      if (!signal.aborted) setOpening(result);
    } catch (error) {
      if (signal.aborted) return;
      const status = isApiError(error) ? error.status : null;
      if (status === 401 || status === 403 || status === 404) {
        // Preserve the account picker and retry choice, never the old statement or receipt.
        setOpening(value => value && { ...value, accountId: null, statementDate: null, statementDates: [],
          lotFileId: null, lotFiles: [], lotFileListIncomplete: false, review: null });
        setFailure("This book or account is unavailable to this session.");
        return;
      }
      setFailure(status === 409 || status === 501 ? (error as Error).message
        : reviewToken ? "The service did not confirm the posting. Reload to see whether it posted before trying again."
          : error instanceof ApiResponseFormatError ? "Meridian returned an incomplete or mismatched opening. Reload and check the statement date, lot parts and totals."
          : "The opening could not be loaded. Reload to try again.");
    } finally {
      if (!signal.aborted) setBusy(null);
    }
  }, [ledgerBookId]);

  useEffect(() => {
    void request({});
    return () => active.current?.abort();
  }, [request]);

  const choose = (next: LedgerAccountOpeningChoice) => {
    setChoice(next);
    void request(next);
  };
  const review = opening?.review ?? null;
  const statementDate = opening?.accountId === choice.accountId ? opening?.statementDate ?? undefined : undefined;
  const selectedDate = review?.status === "Posted" ? statementDate : choice.statementDate ?? statementDate;
  const choosingFile = statementDate && statementDate === selectedDate && review?.status !== "Posted";
  const waiting = busy ? "A request is in progress." : null;
  const blocked = waiting ?? (failure ? "Reload to review the latest figures." : null);
  const files = opening?.lotFiles ?? [];

  return <div className="space-y-4 text-sm" aria-busy={!!busy}>
    {opening && opening.accounts.length === 0
      ? <p role="status">No open account belongs to the owner of this book.</p> : null}
    {opening && opening.accounts.length > 0 ? <div className="grid gap-4 sm:grid-cols-3">
      <FormRow label="Account" labelFor={`${fieldId}-account`}>
        <Select id={`${fieldId}-account`} placeholder="Select an account" value={choice.accountId ?? ""} disabled={busy === "post"}
          onChange={event => choose({ accountId: event.currentTarget.value })}>
          {opening.accounts.map(row => <option key={row.accountId} value={row.accountId}>{row.displayName}{row.institution ? ` · ${row.institution}` : ""}</option>)}
        </Select>
      </FormRow>
      {statementDate ? <FormRow label="Closing statement" labelFor={`${fieldId}-statement`}>
        <Select id={`${fieldId}-statement`} value={selectedDate} disabled={busy === "post" || review?.status === "Posted"}
          onChange={event => choose({ accountId: choice.accountId, statementDate: event.currentTarget.value })}>
          {opening.statementDates.map(date => <option key={date} value={date}>{date}</option>)}
        </Select>
      </FormRow> : null}
      {choosingFile ? <FormRow label="Lot file" labelFor={`${fieldId}-lots`}>
        <Select id={`${fieldId}-lots`} value={choice.lotFileId ?? ""} disabled={busy === "post"}
          onChange={event => choose({ ...choice, statementDate, lotFileId: event.currentTarget.value || undefined })}>
          <option value="">{files.length > 0 || opening.lotFileListIncomplete ? "No lot file" : `None for ${statementDate}`}</option>
          {choice.lotFileId && !files.some(file => file.lotFileId === choice.lotFileId)
            ? <option disabled value={choice.lotFileId}>Linked file · outside this list</option> : null}
          {files.map(file => <option key={file.lotFileId} value={file.lotFileId}>{file.fileName} · {file.externalAccount ? `${file.externalAccount} · ` : ""}{formatUtcTimestamp(new Date(file.stagedAtUtc))}</option>)}
        </Select>
      </FormRow> : null}
    </div> : null}
    {choosingFile && opening?.lotFileListIncomplete ? <div className="space-y-2 text-xs">
      <p>The file list is incomplete. Older or unreadable files may be missing.</p>
      {review?.status !== "Ready" ? <SavedLotFile key={choice.accountId + "/" + statementDate} waiting={waiting}
        onChoose={lotFileId => choose({ accountId: choice.accountId, statementDate, lotFileId })} /> : null}
    </div> : null}
    {choice.accountId && review?.status !== "Posted" ? <p className="text-xs text-muted-foreground">
      Accept the closing statement under <Link className="underline" to="/accounting/reconciliation">Accounting, Reconciliation</Link> and upload the broker's lot file under <Link className="underline" to="/portfolio/tax-lots">Portfolio, Tax lots</Link>. Both must be for the day before the books start.
    </p> : null}
    {!blocked && opening && review?.status !== "Posted" && isExchangeStageId(opening.lotFileId)
      && opening.lotFileId === choice.lotFileId ? <p className="text-xs">
      <Link className="underline" target="_blank" rel="noopener noreferrer"
        to={workstationRouteWithQuery("portfolioTaxLots", { stageId: opening.lotFileId })}>
        Inspect selected lot file in a new tab
      </Link> · Check the external account, date and costs. Access requires Admin maintenance or Manage fund structure.
    </p> : null}
    {opening?.accountId && !statementDate && !busy && !failure ? <StatusBanner tone="warning" title="No accepted statement" detail="Accept a closing statement for this account first." /> : null}
    <div role="status" className="text-xs">{busy === "read" ? "Loading the opening…" : busy === "post" ? "Posting the opening…" : ""}</div>
    {failure ? <StatusBanner role="alert" tone="danger" title="Opening could not be verified" detail={failure} /> : null}
    {!failure && opening && review ? <OpeningReview opening={opening} review={review} /> : null}
    <div className="flex flex-wrap items-center gap-2">
      {review?.status === "Ready" && opening?.canPost && review.reviewToken ? <Button disabled={!!blocked} disabledReason={blocked}
        onClick={() => void request({ ...choice, statementDate }, review.reviewToken!)}>Post opening balances</Button> : null}
      <Button variant="outline" disabled={!!busy} disabledReason={waiting} onClick={() => void request(choice)}>Reload opening</Button>
      {review?.status === "Ready" && !opening?.canPost ? <p className="text-xs text-muted-foreground">Posting an opening needs an administrator signed in to this session.</p> : null}
    </div>
  </div>;
}

/** Recover a retained file outside the recent list. Never navigate to the pasted URL or forward its other parameters. */
function SavedLotFile({ onChoose, waiting }: { onChoose: (id: string) => void; waiting: string | null }) {
  const id = useId();
  const [link, setLink] = useState("");
  const [invalid, setInvalid] = useState(false);
  function readFile() {
    if (waiting) return;
    const url = URL.canParse(link, window.location.origin) ? new URL(link, window.location.origin) : null;
    const stages = url?.searchParams.getAll("stageId") ?? [];
    if (!url || url.origin !== window.location.origin || url.username || url.password
      || normalizeLocalWorkstationRoute(url.pathname) !== workstationRoute("portfolioTaxLots")
      || stages.length !== 1 || !isExchangeStageId(stages[0])) {
      setInvalid(true);
      return;
    }
    setInvalid(false);
    onChoose(stages[0]);
  }
  return <details>
    <summary className="cursor-pointer underline">Find a file outside this list</summary>
    <form className="mt-2 flex flex-wrap items-end gap-2" onSubmit={event => { event.preventDefault(); readFile(); }}>
      <FormRow label="Saved Tax lots link" labelFor={id}>
        <Input id={id} value={link} autoComplete="off" error={invalid} disabled={!!waiting}
          aria-describedby={invalid ? id + "-error" : undefined}
          onChange={event => { setLink(event.currentTarget.value); setInvalid(false); }} />
      </FormRow>
      <Button type="submit" variant="outline" disabled={!!waiting} disabledReason={waiting}>Review linked file</Button>
    </form>
    {invalid ? <p id={id + "-error"} role="alert">Use a Tax lots link from this workstation with one complete file ID.</p> : null}
  </details>;
}

const journalPath = (ledgerBookId: string, periodId: string, journalEntryId: string) =>
  workstationRouteWithQuery("accountingJournalEntryDetail", { ledgerBookId, periodId, journalEntryId });

type LotRow = LedgerAccountOpeningLot & { id: string; journal: string | null };
type PositionRow = LedgerAccountOpeningPosition & { id: string };
const quantity = (value: string | null) => value === null ? "None" : formatTaxDecimal(value);
const POSITION_COLUMNS: DenseDataTableColumn<PositionRow>[] = [
  { id: "symbol", label: "Holding", rowHeader: true, render: row => row.symbol },
  { id: "statement", label: "On the statement", numeric: true, render: row => quantity(row.statementQuantity) },
  { id: "lots", label: "In the lots", numeric: true, render: row => quantity(row.lotQuantity) },
  { id: "cost", label: "Cost", numeric: true, render: row => row.cost === null ? "Not known" : formatTaxAmount(row.cost, "") },
  { id: "matches", label: "Check", render: row => row.matches ? "Agrees" : "Differs" }
];
const POSTED_POSITION_COLUMNS: DenseDataTableColumn<PositionRow>[] = [
  { id: "symbol", label: "Holding", rowHeader: true, render: row => row.symbol },
  { id: "lots", label: "Posted quantity", numeric: true, render: row => quantity(row.lotQuantity) },
  { id: "parts", label: "Lots posted", numeric: true, render: row => row.lots },
  { id: "cost", label: "Cost", numeric: true, render: row => formatTaxAmount(row.cost, "") }
];
const LOT_COLUMNS: DenseDataTableColumn<LotRow>[] = [
  { id: "symbol", label: "Holding", rowHeader: true, render: row => row.symbol },
  { id: "lot", label: "Lot", render: row => row.journal
    ? <Link className="underline" to={row.journal} target="_blank" rel="noopener noreferrer"
      aria-label={`Inspect lot ${row.lotId} journal in a new tab`}>{row.lotId}</Link> : row.lotId },
  { id: "acquired", label: "Bought", render: row => <LocalDateText value={row.acquiredDate} /> },
  { id: "holding", label: "Held since", render: row => <LocalDateText value={row.holdingPeriodStart} /> },
  { id: "quantity", label: "Quantity", numeric: true, render: row => formatTaxDecimal(row.quantity) },
  { id: "cost", label: "Cost", numeric: true, render: row => formatTaxAmount(row.cost, "") }
];

function OpeningReview({ opening, review }: { opening: LedgerAccountOpening; review: LedgerAccountOpeningReview }) {
  // A blocked draft may contain a subtotal of only the lots that could be resolved.
  const blocked = review.status === "Blocked";
  const amount = (value: string | null) => value === null ? "Not known" : blocked ? "Pending checks" : formatTaxAmount(value, opening.currency);
  const posted = review.posted;
  const lots = review.lots.map((lot, index) => ({
    ...lot, id: `${index}:${lot.lotId}`,
    journal: posted && lot.journalEntryId ? journalPath(opening.ledgerBookId, posted.periodId, lot.journalEntryId) : null
  }));
  const facts: [string, ReactNode][] = [
    ["Books start", <LocalDateText key="start" value={review.openingDate} />],
    ["Cash", amount(review.cash)],
    ["Holdings at cost", amount(review.securitiesCost)],
    ["Opening capital", amount(review.total)]
  ];
  return <section className="space-y-3" aria-label="Opening review">
    {blocked ? <StatusBanner tone="warning" title="This account cannot be opened yet" detail={<Lines items={review.blockers} />} /> : null}
    {posted ? <StatusBanner tone="success" title="Opening balances posted"
      detail={`${posted.journals} ${posted.journals === 1 ? "journal" : "journals"}${posted.postedBy ? ` by ${posted.postedBy}` : ""} · ${formatUtcTimestamp(new Date(posted.postedAtUtc))}`} /> : null}
    {posted ? <p className="text-xs">
      <Link className="underline" target="_blank" rel="noopener noreferrer"
        to={journalPath(opening.ledgerBookId, posted.periodId, posted.journalEntryId)}>Inspect opening journal in a new tab</Link>
      {posted.journals > 1 ? " · This is one of the opening journals. It records cash or, if cash was zero, the first lot." : null}
      {lots.some(lot => lot.journal) ? " Select a linked lot below to inspect its acquisition journal in a new tab." : null}
    </p> : null}
    {review.notes.length > 0 ? <StatusBanner tone="info" title={posted ? "Existing opening" : "Before you post"} detail={<Lines items={review.notes} />} /> : null}
    <dl className="grid gap-x-6 gap-y-1 sm:grid-cols-2">{facts.map(([label, value]) => <div key={label} className="flex justify-between gap-3">
      <dt className="text-muted-foreground">{label}</dt><dd className="text-right font-medium tabular-nums">{value}</dd>
    </div>)}</dl>
    <DenseDataTable columns={posted ? POSTED_POSITION_COLUMNS : POSITION_COLUMNS}
      caption={posted && lots.length > 0 ? `Quantities and costs come from the opening journals. Costs are in ${opening.currency}.` : undefined}
      rows={review.positions.map((row, index) => ({ ...row, id: `${index}:${row.symbol}` }))}
      getRowId={row => row.id} ariaLabel="Opening holdings" emptyText={blocked ? "No holdings available to compare." : "No holdings."} />
    {lots.length > 0 ? <DenseDataTable columns={LOT_COLUMNS} rows={lots}
      getRowId={row => row.id} ariaLabel="Opening lots" caption="A lot whose cost does not divide evenly is kept in parts with the same dates and the same total." emptyText="No lots." /> : null}
    <p className="text-xs text-muted-foreground">{review.attestation}</p>
  </section>;
}

function Lines({ items }: { items: string[] }) {
  return <ul className="list-disc space-y-1 pl-4">{items.map(item => <li key={item}>{item}</li>)}</ul>;
}
