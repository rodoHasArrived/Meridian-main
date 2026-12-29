import { OrderLedgerPostings } from "@/components/meridian/order-ledger-postings";
import { useCallback, useEffect, useRef, useState } from "react";
import { getJournal, getJournalOrder, getJournalSummary, type JournalDecisionAgreement, type JournalOrder, type JournalSummary } from "@/lib/api/execution-workflows.api";
import { parseExactDecimal } from "@/lib/exact-decimal";
import { formatCurrencyAmount, formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { orderOriginLabel } from "./trading-screen.order-authority";
import { Button } from "@/components/ui/button";
import { PanelReload } from "@/components/ui/panel-reload";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TimeText } from "@/components/ui/time-text";
import { TableWorkbench } from "@/components/meridian/table-workbench";

const money = (value: number | null | undefined) =>
  formatCurrencyAmount(value, "USD", { decimals: Math.max(2, parseExactDecimal(value)?.scale ?? 0) });
type JournalReturn = {
  accountId: string;
  symbol: string; strategy: string; tag: string; from: string; to: string; status: string;
  selected: OrderSelection;
  bookId: string;
  entryId: string;
  scroll: number[];
};

function scrollParents(link: HTMLElement) {
  const parents = [];
  for (let node = link.parentElement; node; node = node.parentElement) {
    if (node === document.scrollingElement || /auto|scroll/.test(getComputedStyle(node).overflowY)) parents.push(node);
  }
  return parents;
}

function OrderIdentity({ order }: { order: JournalOrder }) {
  const fields = [
    ["Account", order.accountId], ["Environment", order.scope], ["Order ID", order.orderId],
    ["Attempt ID", order.attemptId ?? VALUE_STATE_LABELS.unavailable], ["Symbol", order.symbol],
    ["Side", order.side], ["Requested quantity", order.quantity], ["Filled quantity", order.filledQuantity]
  ];
  return <header className="sticky top-0 z-10 border-b border-border bg-background py-2">
    <h4 className="text-sm font-semibold">Order evidence · {order.status}</h4>
    <dl className="mt-1 grid grid-cols-2 gap-2 text-xs tabular-nums md:grid-cols-4">
      {fields.map(([label, value]) => <div key={label}><dt className="text-muted-foreground">{label}</dt>
        <dd className="break-all font-medium">{value}</dd></div>)}
    </dl>
  </header>;
}

type OrderSelection = { scope?: string; orderId: string; attemptId?: string; fromLink?: boolean };
const matchesSelection = (order: JournalOrder, selected: OrderSelection) =>
  order.orderId === selected.orderId && (!selected.scope || order.scope === selected.scope)
    && (selected.fromLink && !selected.attemptId || order.attemptId === selected.attemptId);

function PaperInterruption({ order }: { order: JournalOrder }) {
  if (order.status !== "Interrupted") return null;
  const marker = order.events.find((event) => event.kind === "PaperOrderInterrupted");
  return <div className="my-2 text-xs">
    <p className="font-semibold">Paper order interrupted · {order.filledQuantity} of {order.quantity} filled</p>
    <p>Origin: {orderOriginLabel(marker?.state?.origin)} · Created <TimeText value={order.createdAt} fallback={VALUE_STATE_LABELS.unavailable} />
      {Number.isFinite(Date.parse(order.createdAt)) ? <> (<TimeText value={order.createdAt} display="relative" />)</> : null}</p>
  </div>;
}

function JournalAmounts({ summary }: { summary: JournalSummary }) {
  const reconciliation = summary.cashReconciliation;
  return <>
    <dl className="grid grid-cols-2 gap-2 text-xs tabular-nums md:grid-cols-3">
      <div><dt>Gross / net realized P&amp;L</dt><dd>{money(summary.realizedPnl)} / {money(summary.netRealizedPnl)}</dd></div>
      <div><dt>Commissions / fees</dt><dd>{money(summary.commissions)} / {money(summary.fees)}</dd></div>
      <div><dt>Explicit slippage charge</dt><dd>{money(summary.explicitSlippageCost)}</dd></div>
      <div><dt>Net fill cash flow (USD)</dt><dd>{money(summary.netFillCashFlow)}</dd></div>
      <div><dt>Price shortfall against dispatch quotes</dt><dd>{money(summary.slippage)}</dd></div>
      <div><dt>Account coverage for selected dates</dt><dd>{summary.coverage}</dd></div>
    </dl>
    <p className="text-xs text-muted-foreground">
      Cash flow includes fill proceeds and purchases after reported charges. Price shortfall measures the fill prices against quotes and adds no cash charge.
    </p>
    {reconciliation ? <details className="border-y border-border py-2 text-xs">
      <summary className="cursor-pointer font-semibold">Reconcile fill cash flow to FIFO · residual {money(reconciliation.residual)}</summary>
      <dl className="my-2 grid grid-cols-2 gap-2 tabular-nums">
        <div><dt>Open cost basis · start / end</dt><dd>{money(reconciliation.openingBasis)} / {money(reconciliation.closingBasis)}</dd></div>
        <div><dt>Deferred entry charges · start / end</dt><dd>{money(reconciliation.openingDeferredCharges)} / {money(reconciliation.closingDeferredCharges)}</dd></div>
      </dl>
      Net fill cash flow plus the changes in open basis and deferred entry charges, less net realized P&amp;L, leaves the residual.
      This operational check cannot establish settlement or verify ledger postings.
    </details> : <p className="text-xs text-muted-foreground">Fill cash flow to FIFO reconciliation is unavailable for this window.</p>}
  </>;
}

function describeAgreement(agreement?: JournalDecisionAgreement | null) {
  if (!agreement) return "";
  if (agreement.status === "within-tolerance") return " · within tolerance of the other providers compared";
  if (agreement.status !== "disputed") return " · not compared with another provider";
  const dispute = agreement.dispute;
  if (!dispute) return " · price disputed by another provider";
  const difference = dispute.differencePercent == null ? "" : `, ${dispute.differencePercent}% apart${dispute.tolerancePercent == null ? "" : ` against a ${dispute.tolerancePercent}% tolerance`}`;
  return ` · price disputed: ${dispute.sourceValue}, but ${dispute.otherProvider} reported ${dispute.otherValue}${difference}`;
}

function describeDecision({ strategyDecision: decision }: JournalOrder) {
  if (!decision) return "Unattributed";
  const data = decision.data
    ? ` · data from ${decision.data.source ?? "an unnamed provider"}, content ${decision.data.contentSha256.slice(0, 12)}${describeAgreement(decision.data.agreement)}` : "";
  return `${decision.trigger}${decision.triggerSymbol ? ` in ${decision.triggerSymbol}` : ""} at ${formatTimestamp(new Date(decision.triggeredAt))}${data} · ${decision.decisionId}`;
}

export function ExecutionJournalPanel({ accountId }: { accountId?: string | null }) {
  return <AccountJournal key={accountId} accountId={accountId} />;
}

function AccountJournal({ accountId }: { accountId?: string | null }) {
  const [saved] = useState<JournalReturn | undefined>(() => {
    const snapshot = window.history.state?.tradeJournal;
    return accountId && snapshot?.accountId === accountId ? snapshot : undefined;
  });
  const restored = useRef(false);
  const [orders, setOrders] = useState<JournalOrder[]>([]);
  const [listFailed, setListFailed] = useState(false);
  const [summary, setSummary] = useState<JournalSummary | null>(null);
  const [linked] = useState(() => new URLSearchParams(window.location.search));
  const [loadedAccount, setLoadedAccount] = useState<string | null>(null);
  const [from, setFrom] = useState(saved?.from ?? ""); const [to, setTo] = useState(saved?.to ?? ""); const [status, setStatus] = useState(saved?.status ?? "");
  const [linkedOrder, setLinkedOrder] = useState<JournalOrder | null>(null);
  const [symbol, setSymbol] = useState(saved?.symbol ?? ""); const [strategy, setStrategy] = useState(saved?.strategy ?? linked.get("runId") ?? ""); const [tag, setTag] = useState(saved?.tag ?? "");
  const [selected, setSelected] = useState<OrderSelection | null>(null);
  const [error, setError] = useState<string | null>(null); const [loading, setLoading] = useState(false);
  const [revision, setRevision] = useState(0);
  const refresh = useCallback(() => setRevision((value) => value + 1), []);
  const initialFilters = saved && from === saved.from && to === saved.to && status === saved.status
    && symbol === saved.symbol && strategy === saved.strategy && tag === saved.tag;
  const loadedRevision = useRef(0);
  useEffect(() => {
    const linkedOrderId = linked.get("orderId");
    // A reload of the same scope keeps the rows and the inspected order until fresh evidence arrives.
    const reloadOnly = loadedRevision.current !== revision; loadedRevision.current = revision; setError(null);
    if (!reloadOnly) { setOrders([]); setListFailed(false); setSummary(null); setLinkedOrder(null); setLoadedAccount(null); }
    if (!reloadOnly) setSelected(initialFilters ? saved.selected : linkedOrderId ? { orderId: linkedOrderId, attemptId: linked.get("attemptId") ?? undefined, fromLink: true } : null);
    if (!accountId) { setLoading(false); return; }
    const controller = new AbortController(); setLoading(true);
    const timer = window.setTimeout(() => {
      const range = { from: from ? new Date(`${from}T00:00:00Z`).toISOString() : undefined, to: to ? new Date(`${to}T00:00:00Z`).toISOString() : undefined };
      void Promise.allSettled([getJournal(accountId, { symbol, strategy, tag, status, ...range }, { signal: controller.signal }), getJournalSummary(accountId, { signal: controller.signal }, range)])
        .then(([next, totals]) => {
          if (controller.signal.aborted) return;
          setLoadedAccount(accountId);
          setListFailed(next.status === "rejected");
          setOrders(next.status === "fulfilled" ? next.value : []);
          setSummary(totals.status === "fulfilled" ? totals.value : null);
          const failures = [next, totals].flatMap(result => result.status === "rejected"
            ? [result.reason instanceof Error ? result.reason.message : "Journal evidence is unavailable."] : []);
          setError(failures.join(" ") || null);
        })
        .finally(() => { if (!controller.signal.aborted) setLoading(false); });
    }, 200);
    return () => { controller.abort(); window.clearTimeout(timer); };
  }, [accountId, symbol, strategy, tag, from, to, status, revision, linked, initialFilters, saved]);
  const visibleOrders = orders.filter((order) => order.accountId.toLowerCase() === accountId?.toLowerCase());
  const selectedInList = selected && (!selected.fromLink || selected.attemptId)
    ? visibleOrders.find((order) => matchesSelection(order, selected)) : undefined;
  const [detailError, setDetailError] = useState(false);
  useEffect(() => {
    setDetailError(false);
    setLinkedOrder(null);
    if (!accountId || !selected || selectedInList || loading || !loadedAccount) return;
    const controller = new AbortController();
    void getJournalOrder(accountId, selected.orderId, { signal: controller.signal }, selected.attemptId).then((order) => {
      if (controller.signal.aborted) return;
      if (order && matchesSelection(order, selected) && order.accountId.toLowerCase() === accountId.toLowerCase()) setLinkedOrder(order);
      else setDetailError(true);
    }).catch(() => { if (!controller.signal.aborted) setDetailError(true); });
    return () => controller.abort();
  }, [accountId, selected, selectedInList, loading, loadedAccount]);
  if (!accountId) {
    return <section aria-label="Operational trade journal" aria-busy="false" className="border-y border-border px-4 py-2 text-sm text-muted-foreground">Select an account to see its journal</section>;
  }
  const totals = loadedAccount === accountId ? summary : null;
  const detail = selectedInList ?? (selected && linkedOrder?.accountId.toLowerCase() === accountId?.toLowerCase()
    && linkedOrder && matchesSelection(linkedOrder, selected) ? linkedOrder : null);
  return <section aria-label="Operational trade journal" aria-busy={loading} className="panel-surface space-y-3 rounded-lg border border-border p-4">
    <div className="flex items-center justify-between gap-3"><div><h3 className="font-semibold">Trade journal</h3><p className="text-xs text-muted-foreground">Retained execution evidence and FIFO operational attribution. Accounting posting remains separate.</p></div><PanelReload reload={refresh} failed={error !== null || detailError} busy={loading} what="the trade journal" /></div>
      <div className="grid gap-2 md:grid-cols-3"><label className="text-xs">Symbol<Input value={symbol} onChange={(event) => setSymbol(event.target.value)} /></label><label className="text-xs">Strategy or run<Input value={strategy} onChange={(event) => setStrategy(event.target.value)} /></label><label className="text-xs">Tag<Input value={tag} onChange={(event) => setTag(event.target.value)} /></label></div>
      <div className="grid gap-2 md:grid-cols-3">
        <label className="text-xs">From date (UTC)<Input type="date" value={from} onChange={(event) => setFrom(event.target.value)} /></label>
        <label className="text-xs">Before date (UTC)<Input type="date" value={to} min={from || undefined} onChange={(event) => setTo(event.target.value)} /></label>
        <label className="text-xs">Status<Select value={status} onChange={(event) => setStatus(event.target.value)}><option value="">All statuses</option>{["PendingNew", "Accepted", "PartiallyFilled", "Filled", "PendingCancel", "Cancelled", "Rejected", "Expired", "Interrupted"].map((value) => <option key={value}>{value}</option>)}</Select></label>
      </div>
      {detailError && <p role="alert">Selected attempt unavailable.</p>}
      {error ? <p role="alert">{error}</p> : null}
      {totals ? <JournalAmounts summary={totals} /> : null}
      {totals?.attributions?.length ? <div className="text-xs"><h4 className="font-semibold">FIFO attribution to opening strategy and tag</h4><ul>{totals.attributions.map((row, index) => <li key={index}>{row.strategyId ?? "Unattributed"} · {row.runId ?? "No run"} · {row.tag ?? "No tag"}: gross {money(row.grossRealizedPnl)}; net {money(row.netRealizedPnl)}</li>)}</ul></div> : null}
      <p className="text-xs text-muted-foreground">Account totals use fill dates. Symbol, strategy, tag and status filter the order list. Execution quality below uses its own dispatch dates.</p>
      <TableWorkbench<JournalOrder>
        workbenchId="execution-journal"
        sourceKey={JSON.stringify([accountId, symbol, strategy, tag, status, from, to])}
        sourceDescription="Retained execution orders for the selected account and filters, limited to 500 results. Totals cover the account and date window."
        rows={visibleOrders}
        getRowId={(order) => JSON.stringify([order.scope, order.orderId, order.attemptId])}
        ariaLabel="Retained orders for the selected account"
        emptyText={loading ? "Loading retained orders…" : listFailed ? "Retained orders unavailable." : "No retained orders match these filters. This does not establish complete historical coverage."}
        columns={[
          { id: "order", label: "Order", render: (order) => <Button type="button" size="sm" variant="ghost" className="px-1" onClick={() => setSelected({ scope: order.scope, orderId: order.orderId, attemptId: order.attemptId })} aria-expanded={detail?.scope === order.scope && detail?.orderId === order.orderId && detail?.attemptId === order.attemptId}>{order.orderId}</Button>, exportValue: (order) => order.orderId },
          { id: "symbol", label: "Symbol", render: (order) => order.symbol, exportValue: (order) => order.symbol },
          { id: "side", label: "Side", render: (order) => order.side, exportValue: (order) => order.side },
          { id: "status", label: "Status", render: (order) => order.status === "Interrupted" ? "Interrupted · Paper" : order.status, exportValue: (order) => order.status },
          { id: "quantity", label: "Filled / requested", numeric: true, render: (order) => `${order.filledQuantity} / ${order.quantity}`, exportValue: (order) => `${order.filledQuantity} / ${order.quantity}` },
          { id: "strategy", label: "Strategy / tag", render: (order) => `${order.strategyId ?? "Unattributed"} / ${order.tag ?? VALUE_STATE_LABELS.unavailable}`, exportValue: (order) => `${order.strategyId ?? "Unattributed"} / ${order.tag ?? VALUE_STATE_LABELS.unavailable}` },
          { id: "updated", label: "Updated", render: (order) => formatTimestamp(new Date(order.updatedAt)), exportValue: (order) => order.updatedAt }
        ]}
      />
      {!loading && !error && visibleOrders.length === 0 ? <p className="text-xs">No retained orders match these filters. This does not establish complete historical coverage.</p> : null}
      {detail ? <section aria-label={`Order ${detail.orderId} history`} className="border-t border-border pt-3"><OrderIdentity order={detail} />
        <PaperInterruption order={detail} />
        <p className="break-all text-xs">Scope: {detail.scope} · Run: {detail.runId ?? "Unattributed"}</p><p className="break-all text-xs">Strategy decision: {describeDecision(detail)}</p><ol className="mt-2 space-y-2 text-xs">{detail.events.map((event) => <li key={event.eventId}><strong>{event.kind === "PaperOrderInterrupted" ? "Interruption recorded" : event.kind}</strong> · {formatTimestamp(new Date(event.recordedAt))}{event.report ? <p>Broker identity {event.report.gatewayOrderId ?? "unknown"}; predecessor {event.report.replacesOrderId ?? "none"}; cumulative fill {event.report.filledQuantity}; price {event.report.fillPrice ?? "unknown"}; commission {money(event.report.commission)}; fees {money(event.report.fees)}</p> : null}{event.activityFill ? <p>Provider fill {event.activityFill.fillId}: {event.activityFill.quantity} at {event.activityFill.price}; commission {money(event.activityFill.commission)}</p> : null}{event.detail ? <p>{event.detail}</p> : null}</li>)}</ol><OrderLedgerPostings order={detail}
          initialBookId={saved?.bookId}
          onInspect={(link, bookId, entryId) => {
            const snapshot: JournalReturn = {
              accountId, symbol, strategy, tag, status, from, to, bookId, entryId,
              selected: { scope: detail.scope, orderId: detail.orderId, attemptId: detail.attemptId },
              scroll: scrollParents(link).map(node => node.scrollTop)
            };
            window.history.replaceState({ ...window.history.state, tradeJournal: snapshot }, "");
          }}
          onReady={section => {
            if (!saved || restored.current || loading || !matchesSelection(detail, saved.selected)) return;
            const target = Array.from(section.querySelectorAll<HTMLElement>("[data-journal-entry]"))
              .find(link => link.dataset.journalEntry === saved.entryId)
              ?? section.querySelector<HTMLElement>("button, select") ?? section;
            restored.current = true;
            target.focus({ preventScroll: true });
            scrollParents(target).forEach((node, index) => { node.scrollTop = saved.scroll[index] ?? 0; });
          }}
        /></section> : null}
  </section>;
}
