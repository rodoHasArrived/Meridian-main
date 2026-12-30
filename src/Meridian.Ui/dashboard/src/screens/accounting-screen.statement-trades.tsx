import { useCallback, useEffect, useId, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { FormRow } from "@/components/ui/form";
import { LocalDateText } from "@/components/ui/local-date-text";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { getLedgerStatementTrades, postLedgerStatementTrades, type LedgerStatementTradesChoice } from "@/lib/api/ledger-statement-trades.api";
import { isApiError } from "@/lib/api-errors";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { formatTaxAmount, formatTaxDecimal } from "@/lib/ledger-tax-results-format";
import { LedgerBookSelection } from "@/screens/accounting-screen.fiscal-year-close";
import type { LedgerSaleMethod, LedgerStatementTrade, LedgerStatementTrades, LedgerStatementTradesReview } from "@/types/ledger-statement-trades";

export function StatementTradesPanel({ initialBookId }: { initialBookId?: string }) {
  const panelId = useId();
  const [open, setOpen] = useState(false);
  return <section className="panel-surface space-y-4 p-4" aria-label="Purchases and sales">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h3 className="workspace-section-title">Purchases and sales</h3>
        <p className="text-sm text-muted-foreground">Post the trades of accepted statements with their tax lots.</p>
      </div>
      <Button variant="outline" aria-expanded={open} aria-controls={panelId} onClick={() => setOpen(value => !value)}>
        {open ? "Hide purchases and sales" : "Review purchases and sales"}
      </Button>
    </div>
    <div id={panelId} hidden={!open}>{open
      ? <LedgerBookSelection key={initialBookId} initialBookId={initialBookId}>{book => <StatementTrades key={book.ledgerBookId} ledgerBookId={book.ledgerBookId} />}</LedgerBookSelection>
      : null}</div>
  </section>;
}

const SALE_METHODS: Record<LedgerSaleMethod, string> = {
  Fifo: "Oldest lots first", Lifo: "Newest lots first", Hifo: "Highest cost first"
};
const isSaleMethod = (value: string): value is LedgerSaleMethod => value in SALE_METHODS;

function StatementTrades({ ledgerBookId }: { ledgerBookId: string }) {
  const fieldId = useId();
  const [choice, setChoice] = useState<LedgerStatementTradesChoice>({});
  const [result, setResult] = useState<LedgerStatementTrades | null>(null);
  const [busy, setBusy] = useState<"read" | "post" | null>("read");
  const [failure, setFailure] = useState("");
  const [postedCount, setPostedCount] = useState(0);
  const active = useRef<AbortController | null>(null);

  const request = useCallback(async (next: LedgerStatementTradesChoice, post?: { reviewToken: string; ready: number }) => {
    const controller = new AbortController();
    const { signal } = controller;
    active.current?.abort();
    active.current = controller;
    setBusy(post ? "post" : "read");
    setFailure("");
    setPostedCount(0);
    try {
      const { accountId, periodId, saleMethod } = next;
      const loaded = post && accountId && periodId && saleMethod
        ? await postLedgerStatementTrades(ledgerBookId, { accountId, periodId, saleMethod, reviewToken: post.reviewToken }, signal)
        : await getLedgerStatementTrades(ledgerBookId, next, signal);
      if (signal.aborted) return;
      setResult(loaded);
      if (post) setPostedCount(post.ready);
    } catch (error) {
      if (signal.aborted) return;
      const status = isApiError(error) ? error.status : null;
      setFailure(status === 409 || status === 501 ? (error as Error).message
        : status === 401 || status === 403 || status === 404 ? "This book or account is unavailable to this session."
          : post ? "The service did not confirm the posting. Reload to see which trades posted; posting again never counts a trade twice."
            : "The trades could not be loaded. Reload to try again.");
    } finally {
      if (!signal.aborted) setBusy(null);
    }
  }, [ledgerBookId]);

  useEffect(() => {
    void request({});
    return () => active.current?.abort();
  }, [request]);

  const choose = (next: LedgerStatementTradesChoice) => {
    setChoice(next);
    // The trades of another choice must never sit beside the new one.
    setResult(value => value && { ...value, review: null });
    void request(next);
  };
  const review = result?.review ?? null;
  const periodId = result?.periodId ?? undefined;
  const ready = review?.trades.filter(trade => trade.status === "Ready").length ?? 0;
  const method = review && isSaleMethod(review.saleMethod) ? review.saleMethod : undefined;
  const waiting = busy ? "A request is in progress." : null;
  const blocked = waiting ?? (failure ? "Reload to review the latest trades." : null);

  return <div className="space-y-4 text-sm" aria-busy={!!busy}>
    {result && result.accounts.length === 0
      ? <p role="status">No open account belongs to the owner of this book.</p> : null}
    {result && result.accounts.length > 0 ? <div className="grid gap-4 sm:grid-cols-3">
      <FormRow label="Account" labelFor={`${fieldId}-account`}>
        <Select id={`${fieldId}-account`} placeholder="Select an account" value={choice.accountId ?? ""} disabled={busy === "post"}
          onChange={event => choose({ accountId: event.currentTarget.value })}>
          {result.accounts.map(row => <option key={row.accountId} value={row.accountId}>{row.displayName}{row.institution ? ` · ${row.institution}` : ""}</option>)}
        </Select>
      </FormRow>
      {result.accountId && periodId ? <FormRow label="Period" labelFor={`${fieldId}-period`}>
        <Select id={`${fieldId}-period`} value={periodId} disabled={busy === "post"}
          onChange={event => choose({ ...choice, periodId: event.currentTarget.value })}>
          {result.periods.map(period => <option key={period.periodId} value={period.periodId}>{period.label}{period.open ? "" : " · closed"}</option>)}
        </Select>
      </FormRow> : null}
      {review && periodId ? review.saleMethodFixed || !method
        ? <FormRow label="Sales use" labelFor={`${fieldId}-method`}>
          <p id={`${fieldId}-method`}>{method ? SALE_METHODS[method] : review.saleMethod}<span className="block text-xs text-muted-foreground">Set for this account by its first sale.</span></p>
        </FormRow>
        : <FormRow label="Sales use" labelFor={`${fieldId}-method`}>
          <Select id={`${fieldId}-method`} value={method} disabled={busy === "post"}
            onChange={event => { if (isSaleMethod(event.currentTarget.value)) choose({ ...choice, periodId, saleMethod: event.currentTarget.value }); }}>
            {Object.entries(SALE_METHODS).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
          </Select>
        </FormRow> : null}
    </div> : null}
    {review && periodId && !review.saleMethodFixed ? <p className="text-xs text-muted-foreground">
      Choose the method your broker uses for this account. The first sale you post fixes it.
    </p> : null}
    <div role="status" className="text-xs">{busy === "read" ? "Loading the trades…" : busy === "post" ? "Posting the trades…" : ""}</div>
    {failure ? <StatusBanner role="alert" tone="danger" title="Trades not loaded or posted" detail={failure} /> : null}
    {postedCount > 0 && !failure ? <StatusBanner tone="success" title={`${postedCount} ${postedCount === 1 ? "trade" : "trades"} posted`} detail="The table shows what the books now hold." /> : null}
    {result && review ? <TradesReview currency={result.currency} review={review} hasPeriod={!!periodId} /> : null}
    <div className="flex flex-wrap items-center gap-2">
      {review?.status === "Ready" && result?.canPost && review.reviewToken && method ? <Button disabled={!!blocked} disabledReason={blocked}
        onClick={() => void request({ ...choice, periodId, saleMethod: method }, { reviewToken: review.reviewToken!, ready })}>
        {`Post ${ready} ${ready === 1 ? "trade" : "trades"}`}</Button> : null}
      <Button variant="outline" disabled={!!busy} disabledReason={waiting} onClick={() => void request(choice)}>Reload trades</Button>
      {review?.status === "Ready" && !result?.canPost ? <p className="text-xs text-muted-foreground">Posting trades needs an administrator signed in to this session.</p> : null}
    </div>
  </div>;
}

const STATUS: Record<LedgerStatementTrade["status"], string> = {
  Ready: "Ready to post", Blocked: "Needs attention", Posted: "Posted", MatchedToOrder: "Posted from an order", Excluded: "Excluded"
};
const amount = (value: string | null) => value === null ? "Not known" : formatTaxAmount(value, "");
/** A blocked trade could still get a figure. One booked elsewhere has none here. */
const pending = (row: LedgerStatementTrade) => row.status === "Blocked" ? "Not known" : VALUE_STATE_LABELS.notApplicable;
const lotsSold = (trade: LedgerStatementTrade) => trade.lots.map(lot => `${formatTaxDecimal(lot.quantity)} bought ${lot.acquiredDate}`).join(", ");
const TRADE_COLUMNS: DenseDataTableColumn<LedgerStatementTrade>[] = [
  { id: "date", label: "Date", render: row => <LocalDateText value={row.tradeDate} /> },
  { id: "trade", label: "Trade", rowHeader: true, render: row => `${row.side === "Buy" ? "Bought" : "Sold"} ${formatTaxDecimal(row.quantity)} ${row.symbol}` },
  { id: "price", label: "Price", numeric: true, render: row => amount(row.price) },
  { id: "fees", label: "Fees", numeric: true, render: row => row.fees === null ? "None stated" : amount(row.fees) },
  { id: "cash", label: "Cash after fees", numeric: true, render: row => amount(row.netCash) },
  { id: "cost", label: "Cost", numeric: true, render: row => row.cost === null ? pending(row) : amount(row.cost) },
  { id: "gain", label: "Gain or loss", numeric: true, render: row => row.gain === null ? (row.side === "Buy" ? VALUE_STATE_LABELS.notApplicable : pending(row)) : amount(row.gain) },
  { id: "status", label: "Status", render: row => <div className="max-w-md whitespace-normal">
    <span className="font-medium">{STATUS[row.status]}</span>
    {row.reason ? <p className="text-xs text-muted-foreground">{row.reason}</p> : null}
    {row.status === "Ready" && row.lots.length > 0 ? <p className="text-xs text-muted-foreground">Sells {lotsSold(row)}</p> : null}
  </div> }
];

function TradesReview({ currency, review, hasPeriod }: { currency: string; review: LedgerStatementTradesReview; hasPeriod: boolean }) {
  const waiting = review.trades.filter(trade => trade.status === "Blocked").length;
  return <section className="space-y-3" aria-label="Trades review">
    {review.blockers.length > 0 ? <StatusBanner tone="warning" title="No trade can post yet" detail={<Lines items={review.blockers} />} /> : null}
    {waiting > 0 ? <StatusBanner tone="warning" title={`${waiting} ${waiting === 1 ? "trade needs" : "trades need"} attention`}
      detail="The table gives the reason for each. The month cannot close until every trade is posted, matched or excluded." /> : null}
    {review.notes.length > 0 ? <StatusBanner tone="info" title="Before you post" detail={<Lines items={review.notes} />} /> : null}
    {review.status === "Complete" && review.trades.length > 0 ? <StatusBanner tone="success" title="Every trade of this period is in the books" detail="Nothing is left to post." /> : null}
    {hasPeriod ? <DenseDataTable columns={TRADE_COLUMNS} rows={review.trades} getRowId={row => row.tradeId} ariaLabel="Purchases and sales"
      caption={`Amounts in ${currency}. Fees add to the cost of a purchase and reduce the proceeds of a sale.`}
      emptyText="No accepted statement shows a purchase or sale in this period." /> : null}
    {review.status === "Ready" ? <p className="text-xs text-muted-foreground">{review.attestation}</p> : null}
  </section>;
}

function Lines({ items }: { items: string[] }) {
  return <ul className="list-disc space-y-1 pl-4">{items.map(item => <li key={item}>{item}</li>)}</ul>;
}
