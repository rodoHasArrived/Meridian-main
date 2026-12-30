import { useEffect, useId, useState } from "react";
import { Link } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { FormRow } from "@/components/ui/form";
import { LocalDateText } from "@/components/ui/local-date-text";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { getLedgerYearTaxRecord } from "@/lib/api/ledger-year-tax-record.api";
import { describeApiError } from "@/lib/api-errors";
import { formatTaxAmount, formatTaxDecimal } from "@/lib/ledger-tax-results-format";
import { LedgerBookSelection } from "@/screens/accounting-screen.fiscal-year-close";
import type { LedgerBook } from "@/types";
import type {
  LedgerYearTaxAmount, LedgerYearTaxDifference, LedgerYearTaxGain, LedgerYearTaxOpenLot, LedgerYearTaxPosting,
  LedgerYearTaxRecord, LedgerYearTaxSale
} from "@/types/ledger-year-tax-record";

const characterLabels = { ShortTerm: "Short term", LongTerm: "Long term", Mixed: "Mixed" };
const YEARS_SHOWN = 7;

export function TaxRecordPanel({ initialBookId }: { initialBookId?: string }) {
  const panelId = useId();
  const [open, setOpen] = useState(false);
  return <section className="panel-surface space-y-4 p-4" aria-label="Tax record">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h3 className="workspace-section-title">Tax record</h3>
        <p className="text-sm text-muted-foreground">Gains, income and open lots for one book and calendar year.</p>
      </div>
      <Button variant="outline" aria-expanded={open} aria-controls={panelId} onClick={() => setOpen(value => !value)}>
        {open ? "Hide tax record" : "Review tax record"}
      </Button>
    </div>
    <div id={panelId} hidden={!open}>{open
      ? <LedgerBookSelection key={initialBookId} initialBookId={initialBookId}>{book => <TaxYearSelection key={book.ledgerBookId} book={book} />}</LedgerBookSelection>
      : null}</div>
  </section>;
}

function TaxYearSelection({ book }: { book: LedgerBook }) {
  const fieldId = useId();
  const [currentYear] = useState(() => new Date().getUTCFullYear());
  const [year, setYear] = useState(currentYear);
  return <div className="space-y-4">
    <FormRow label="Tax year" labelFor={fieldId}>
      <Select id={fieldId} value={String(year)} onChange={event => setYear(Number(event.currentTarget.value))}>
        {Array.from({ length: YEARS_SHOWN }, (_, index) => currentYear - index).map(value => <option key={value} value={value}>{value}</option>)}
      </Select>
    </FormRow>
    <TaxRecordReview key={year} ledgerBookId={book.ledgerBookId} year={year} />
  </div>;
}

function TaxRecordReview({ ledgerBookId, year }: { ledgerBookId: string; year: number }) {
  const [record, setRecord] = useState<LedgerYearTaxRecord | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [revision, setRevision] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    void getLedgerYearTaxRecord({ ledgerBookId, year }, controller.signal)
      .then(result => { if (!controller.signal.aborted) setRecord(result); })
      .catch(reason => { if (!controller.signal.aborted) setError(describeApiError(reason, "The tax record is unavailable.").summary); });
    return () => controller.abort();
  }, [ledgerBookId, year, revision]);
  const reload = () => { setRecord(null); setError(null); setRevision(value => value + 1); };
  if (error) return <>
    <StatusBanner tone="danger" role="alert" title="Tax record unavailable" detail={error} />
    <Button variant="outline" onClick={reload}>Retry</Button>
  </>;
  if (!record) return <p role="status">Loading tax record…</p>;
  return <TaxRecord record={record} onRefresh={reload} />;
}

function TaxRecord({ record, onRefresh }: { record: LedgerYearTaxRecord; onRefresh: () => void }) {
  const currency = record.functionalCurrency;
  const tied = record.tieOut.differences.length === 0;
  const money = (value: string | null) => formatTaxAmount(value, "");
  const gainColumns: DenseDataTableColumn<LedgerYearTaxGain>[] = [
    { id: "character", label: "Holding period", rowHeader: true, render: row => characterLabels[row.character] },
    { id: "proceeds", label: "Proceeds", numeric: true, render: row => money(row.proceeds) },
    { id: "basis", label: "Cost basis", numeric: true, render: row => money(row.costBasis) },
    { id: "economic", label: "Gain or loss", numeric: true, render: row => money(row.economicGainOrLoss) },
    { id: "deferred", label: "Wash sale loss deferred", numeric: true, render: row => money(row.deferredLoss) },
    { id: "recognized", label: "Recognized", numeric: true, render: row => money(row.recognizedGainOrLoss) }
  ];
  return <div className="space-y-4">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <p className="text-sm"><LocalDateText value={record.from} /> to <LocalDateText value={record.through} /> · Amounts in {currency}</p>
      <Button variant="outline" size="sm" onClick={onRefresh}>Refresh tax record</Button>
    </div>
    <p className="text-sm font-medium">{record.purpose}</p>
    {record.gaps.length > 0 ? <section className="space-y-2" aria-label="Open items">
      <StatusBanner tone="warning" title="This record has open items" detail="Resolve or explain each one before giving the figures to a tax professional." />
      <ul className="list-disc space-y-1 pl-5 text-sm">{record.gaps.map(gap => <li key={gap.code}>{gap.message} <span className="tabular-nums">({gap.count})</span></li>)}</ul>
    </section> : null}
    <section className="space-y-2" aria-label="Realized gains">
      <h4 className="text-sm font-semibold">Realized gains</h4>
      <DenseDataTable columns={gainColumns} rows={record.gains} ariaLabel="Realized gains by holding period" getRowId={row => row.character} emptyText="No sales." />
      <StatusBanner tone={tied ? "success" : "warning"}
        title={tied ? "Agrees with the ledger" : `Differs from the ledger by ${formatTaxAmount(record.tieOut.difference, currency)}`}
        detail={`This record ${money(record.tieOut.recordRecognized)}, ledger ${money(record.tieOut.ledgerRealized)}.`} />
      {tied ? null : <DenseDataTable<LedgerYearTaxDifference> ariaLabel="Differences from the ledger" rows={record.tieOut.differences}
        getRowId={row => row.posting.journalEntryId} emptyText="No differences." columns={[
          { id: "journal", label: "Journal", rowHeader: true, render: row => <JournalLink posting={row.posting} ledgerBookId={record.ledgerBookId} /> },
          { id: "reason", label: "Reason", render: row => row.reason },
          { id: "record", label: "This record", numeric: true, render: row => money(row.recordRecognized) },
          { id: "ledger", label: "Ledger", numeric: true, render: row => money(row.ledgerRealized) }
        ]} />}
    </section>
    <AmountSection title="Income" rows={record.income} record={record} />
    <AmountSection title="Expenses and tax withheld" rows={record.expenses} record={record} />
    <details className="rounded border border-border px-3 py-2">
      <summary className="cursor-pointer text-sm font-medium">Closed lots ({record.sales.length} {record.sales.length === 1 ? "sale" : "sales"})</summary>
      <DenseDataTable<SaleParcel> ariaLabel="Closed lots" rows={record.sales.flatMap(saleParcels)} getRowId={row => row.id} emptyText="No sales in this range." columns={[
        { id: "security", label: "Security", rowHeader: true, render: row => row.sale.result.symbol ?? row.sale.result.accountName },
        { id: "acquired", label: "Acquired", render: row => row.parcel ? <LocalDateText value={row.parcel.acquiredDate} /> : "Missing" },
        { id: "sold", label: "Sold", render: row => <LocalDateText value={row.sale.result.saleDate} /> },
        { id: "character", label: "Holding period", render: row => row.parcel ? characterLabels[row.parcel.character] : "Missing" },
        { id: "quantity", label: "Quantity", numeric: true, render: row => row.parcel ? formatTaxDecimal(row.parcel.quantity) : "Missing" },
        { id: "proceeds", label: "Proceeds", numeric: true, render: row => money(row.parcel?.proceeds ?? null) },
        { id: "basis", label: "Cost basis", numeric: true, render: row => money(row.parcel?.costBasis ?? null) },
        { id: "deferred", label: "Wash sale loss deferred", numeric: true, render: row => money(row.parcel?.deferredLoss ?? null) },
        { id: "recognized", label: "Recognized", numeric: true, render: row => money(row.parcel?.recognizedGainOrLoss ?? null) },
        { id: "state", label: "Status", render: row => <span title={row.sale.result.stateReason}>{saleStatus(row.sale)}</span> },
        { id: "source", label: "Source", render: row => <Source posting={row.sale.posting} ledgerBookId={record.ledgerBookId} /> }
      ]} />
    </details>
    <details className="rounded border border-border px-3 py-2">
      <summary className="cursor-pointer text-sm font-medium">Open lots {record.openLots ? `(${record.openLots.length})` : "(unavailable)"}</summary>
      {record.openLots ? <DenseDataTable<LedgerYearTaxOpenLot> ariaLabel="Open lots" rows={record.openLots} getRowId={row => `${row.accountName}-${row.symbol}-${row.lotId}`} emptyText="No open lots on this date." columns={[
        { id: "security", label: "Security", rowHeader: true, render: row => row.symbol ?? row.accountName },
        { id: "acquired", label: "Acquired", render: row => <LocalDateText value={row.acquiredDate} /> },
        { id: "start", label: "Holding period starts", render: row => <LocalDateText value={row.holdingPeriodStart} /> },
        { id: "quantity", label: "Quantity", numeric: true, render: row => formatTaxDecimal(row.quantity) },
        { id: "basis", label: "Cost basis", numeric: true, render: row => money(row.costBasis) },
        { id: "character", label: "If sold on the last date", render: row => row.characterIfSold ? characterLabels[row.characterIfSold] : "Short position" }
      ]} /> : <p className="mt-2 text-sm">Open lots could not be read for this date.</p>}
    </details>
    <details className="rounded border border-border px-3 py-2">
      <summary className="cursor-pointer text-sm font-medium">What this record does not cover ({record.limits.length})</summary>
      <ul className="mt-2 list-disc space-y-1 pl-5 text-sm">{record.limits.map(limit => <li key={limit}>{limit}</li>)}</ul>
    </details>
  </div>;
}

function AmountSection({ title, rows, record }: { title: string; rows: LedgerYearTaxAmount[]; record: LedgerYearTaxRecord }) {
  return <section className="space-y-2" aria-label={title}>
    <h4 className="text-sm font-semibold">{title}</h4>
    {rows.length === 0 ? <p className="text-sm text-muted-foreground">Nothing posted in this range.</p> : rows.map(row =>
      <details key={row.accountName} className="rounded border border-border px-3 py-2">
        <summary className="cursor-pointer text-sm">
          <span className="font-medium">{row.type}</span> · {row.accountName} · <span className="font-mono tabular-nums">{formatTaxAmount(row.amount, record.functionalCurrency)}</span>
        </summary>
        <DenseDataTable<LedgerYearTaxPosting> ariaLabel={`${row.accountName} postings`} rows={row.postings} getRowId={posting => posting.journalEntryId} emptyText="No postings." columns={[
          { id: "date", label: "Date", render: posting => <LocalDateText value={posting.effectiveDate} /> },
          { id: "description", label: "Description", rowHeader: true, render: posting => posting.description },
          { id: "amount", label: "Amount", numeric: true, render: posting => formatTaxAmount(posting.amount, "") },
          { id: "source", label: "Source", render: posting => <Source posting={posting} ledgerBookId={record.ledgerBookId} /> }
        ]} />
      </details>)}
  </section>;
}

interface SaleParcel { id: string; sale: LedgerYearTaxSale; parcel: LedgerYearTaxSale["result"]["parcels"][number] | null }

/** One row per closed lot; a sale whose lots are unknown keeps one row so it stays visible. */
function saleParcels(sale: LedgerYearTaxSale): SaleParcel[] {
  const { mutationBatchId, parcels } = sale.result;
  return parcels.length === 0
    ? [{ id: mutationBatchId, sale, parcel: null }]
    : parcels.map(parcel => ({ id: `${mutationBatchId}-${parcel.lotId}`, sale, parcel }));
}

function saleStatus(sale: LedgerYearTaxSale) {
  if (!sale.inTotals) return "Not in totals";
  return sale.result.state === "Settled" ? "Settled" : sale.result.state === "Provisional" ? "Can still change" : "Needs evidence";
}

function JournalLink({ posting, ledgerBookId }: { posting: LedgerYearTaxPosting; ledgerBookId: string }) {
  const query = new URLSearchParams({ journalEntryId: posting.journalEntryId, periodId: posting.periodId, ledgerBookId });
  return <Link className="underline" to={`/accounting/journal-entries/detail?${query}`}>{posting.description || "Journal"}</Link>;
}

function Source({ posting, ledgerBookId }: { posting: LedgerYearTaxPosting; ledgerBookId: string }) {
  return <div>
    <JournalLink posting={posting} ledgerBookId={ledgerBookId} />
    <div className="text-xs text-muted-foreground">{posting.documents.length > 0 ? posting.documents.map(document => document.label).join(", ") : "No source document"}</div>
    {posting.selfAttested ? <div className="text-xs">Self-attested, not independently reviewed</div> : null}
  </div>;
}
