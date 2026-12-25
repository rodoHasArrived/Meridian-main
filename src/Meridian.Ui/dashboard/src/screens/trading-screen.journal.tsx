import { OrderLedgerPostings } from "@/components/meridian/order-ledger-postings";
import { useCallback, useEffect, useRef, useState } from "react";
import { getJournal, getJournalOrder, getJournalSummary, type JournalDecisionAgreement, type JournalOrder, type JournalSummary } from "@/lib/api/execution-workflows.api";
import { parseExactDecimal } from "@/lib/exact-decimal";
import { formatCurrencyAmount, formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { Button } from "@/components/ui/button";
import { PanelReload } from "@/components/ui/panel-reload";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Badge } from "@/components/ui/badge";
import { describeProviderDispute, providerDisputeBadge } from "@/lib/provider-dispute";

const money = (value: number | null | undefined) =>
  formatCurrencyAmount(value, "USD", { decimals: Math.max(2, parseExactDecimal(value)?.scale ?? 0) });
type OrderSelection = { orderId: string; attemptId?: string; fromLink?: boolean };
const matchesSelection = (order: JournalOrder, selected: OrderSelection) =>
  order.orderId === selected.orderId && (selected.attemptId === undefined || order.attemptId === selected.attemptId);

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

const decisionDisputed = (order: JournalOrder) => order.strategyDecision?.data?.agreement?.status === "disputed";

/**
 * True only when the dispatch dispute is the one the decision recorded: the same field, between
 * the decision's source and the provider that differed. Any other dispute adds information and is
 * shown on its own.
 */
function sameDisputeAsDecision(order: JournalOrder) {
  const dispatch = order.providerDispute;
  const data = order.strategyDecision?.data;
  const recorded = data?.agreement?.status === "disputed" ? data.agreement.dispute : null;
  if (!dispatch || !recorded || dispatch.field !== recorded.field) return false;
  const pair = [dispatch.provider1, dispatch.provider2].map((provider) => provider.trim().toLowerCase());
  const named = (provider?: string | null) => !!provider && pair.includes(provider.trim().toLowerCase());
  return named(recorded.otherProvider) && (!data?.source || named(data.source));
}

function dispatchDisputeLead(order: JournalOrder) {
  if (!order.strategyDecision) return "Provider disagreement at dispatch";
  if (!decisionDisputed(order)) return "Provider disagreement at dispatch, which the strategy decision did not record";
  return order.strategyDecision.data?.agreement?.dispute
    ? "Provider disagreement at dispatch, other than the one the strategy decision recorded"
    : "Provider disagreement at dispatch; the strategy decision recorded a dispute without its detail";
}

const DISPUTED_AT_DECISION_TITLE = "Another provider disputed the price the strategy acted on, and the same disagreement (field and providers) was still held at dispatch. "
  + "The order evidence shows the difference once, with the decision.";

const NO_DISPUTE_RETAINED_TITLE = "The disagreement source answered at dispatch and held no price disagreement beyond tolerance. "
  + "This is not proof of agreement: nothing is compared unless at least two providers stream the symbol.";
const NOT_MONITORED_TITLE = "No disagreement source answered at dispatch: none was configured, the lookup failed, or the journal predates this record.";

export function ExecutionJournalPanel({ accountId }: { accountId?: string | null }) {
  const [orders, setOrders] = useState<JournalOrder[]>([]);
  const [summary, setSummary] = useState<JournalSummary | null>(null);
  const [linked] = useState(() => new URLSearchParams(window.location.search));
  const [loadedAccount, setLoadedAccount] = useState<string | null>(null);
  const [from, setFrom] = useState(""); const [to, setTo] = useState(""); const [status, setStatus] = useState("");
  const [linkedOrder, setLinkedOrder] = useState<JournalOrder | null>(null);
  const [symbol, setSymbol] = useState(""); const [strategy, setStrategy] = useState(linked.get("runId") ?? ""); const [tag, setTag] = useState("");
  const [selected, setSelected] = useState<OrderSelection | null>(null);
  const [error, setError] = useState<string | null>(null); const [loading, setLoading] = useState(false);
  const [revision, setRevision] = useState(0);
  const refresh = useCallback(() => setRevision((value) => value + 1), []);
  const loadedRevision = useRef(0);
  useEffect(() => {
    const linkedOrderId = linked.get("orderId");
    // A reload of the same scope keeps the rows and the inspected order until fresh evidence arrives.
    const reloadOnly = loadedRevision.current !== revision; loadedRevision.current = revision; setError(null);
    if (!reloadOnly) { setOrders([]); setSummary(null); setLinkedOrder(null); setLoadedAccount(null); }
    if (!reloadOnly) setSelected(linkedOrderId ? { orderId: linkedOrderId, attemptId: linked.get("attemptId") ?? undefined, fromLink: true } : null);
    if (!accountId) { setLoading(false); return; }
    const controller = new AbortController(); setLoading(true);
    const timer = window.setTimeout(() => {
      const range = { from: from ? new Date(`${from}T00:00:00Z`).toISOString() : undefined, to: to ? new Date(`${to}T00:00:00Z`).toISOString() : undefined };
      void Promise.all([getJournal(accountId, { symbol, strategy, tag, status, ...range }, { signal: controller.signal }), getJournalSummary(accountId, { signal: controller.signal }, range)])
        .then(([next, totals]) => { if (!controller.signal.aborted) { setOrders(next); setSummary(totals); setLoadedAccount(accountId); } })
        .catch((reason: unknown) => { if (!controller.signal.aborted) { setOrders([]); setSummary(null); setError(reason instanceof Error ? reason.message : "Journal evidence is unavailable."); } })
        .finally(() => { if (!controller.signal.aborted) setLoading(false); });
    }, 200);
    return () => { controller.abort(); window.clearTimeout(timer); };
  }, [accountId, symbol, strategy, tag, from, to, status, revision, linked]);
  const visibleOrders = orders.filter((order) => order.accountId.toLowerCase() === accountId?.toLowerCase());
  const selectedInList = selected && (!selected.fromLink || selected.attemptId)
    ? visibleOrders.find((order) => matchesSelection(order, selected)) : undefined;
  useEffect(() => {
    if (!accountId || !selected || selectedInList) return;
    const controller = new AbortController();
    void getJournalOrder(accountId, selected.orderId, { signal: controller.signal }, selected.attemptId).then((order) => {
      if (!controller.signal.aborted) setLinkedOrder(order);
    }).catch(() => { /* List errors remain visible; a missing deep link grants no authority. */ });
    return () => controller.abort();
  }, [accountId, selected, selectedInList]);
  if (!accountId) {
    return <section aria-label="Operational trade journal" aria-busy="false" className="border-y border-border px-4 py-2 text-sm text-muted-foreground">Select an account to see its journal</section>;
  }
  const totals = loadedAccount === accountId ? summary : null;
  const detail = selectedInList ?? (selected && linkedOrder?.accountId.toLowerCase() === accountId?.toLowerCase()
    && linkedOrder && matchesSelection(linkedOrder, selected) ? linkedOrder : null);
  return <section aria-label="Operational trade journal" aria-busy={loading} className="panel-surface space-y-3 rounded-lg border border-border p-4">
    <div className="flex items-center justify-between gap-3"><div><h3 className="font-semibold">Trade journal</h3><p className="text-xs text-muted-foreground">Retained execution evidence and FIFO operational attribution. Accounting posting remains separate.</p></div><PanelReload reload={refresh} failed={error !== null} busy={loading} what="the trade journal" /></div>
      <div className="grid gap-2 md:grid-cols-3"><label className="text-xs">Symbol<Input value={symbol} onChange={(event) => setSymbol(event.target.value)} /></label><label className="text-xs">Strategy or run<Input value={strategy} onChange={(event) => setStrategy(event.target.value)} /></label><label className="text-xs">Tag<Input value={tag} onChange={(event) => setTag(event.target.value)} /></label></div>
      <div className="grid gap-2 md:grid-cols-3">
        <label className="text-xs">From date (UTC)<Input type="date" value={from} onChange={(event) => setFrom(event.target.value)} /></label>
        <label className="text-xs">Before date (UTC)<Input type="date" value={to} min={from || undefined} onChange={(event) => setTo(event.target.value)} /></label>
        <label className="text-xs">Status<Select value={status} onChange={(event) => setStatus(event.target.value)}><option value="">All statuses</option>{["PendingNew", "Accepted", "PartiallyFilled", "Filled", "PendingCancel", "Cancelled", "Rejected", "Expired"].map((value) => <option key={value}>{value}</option>)}</Select></label>
      </div>
      {error ? <p role="alert">{error}</p> : null}
      {totals ? <JournalAmounts summary={totals} /> : null}
      {totals?.attributions?.length ? <div className="text-xs"><h4 className="font-semibold">FIFO attribution to opening strategy and tag</h4><ul>{totals.attributions.map((row, index) => <li key={index}>{row.strategyId ?? "Unattributed"} · {row.runId ?? "No run"} · {row.tag ?? "No tag"}: gross {money(row.grossRealizedPnl)}; net {money(row.netRealizedPnl)}</li>)}</ul></div> : null}
      <p className="text-xs text-muted-foreground">Account totals use fill dates. Symbol, strategy, tag and status filter the order list. Execution quality below uses its own dispatch dates.</p>
      <p className="text-xs text-muted-foreground">Market data at dispatch is checked for every order, manual ones included. When dispatch held the same disagreement the strategy decision recorded, it is shown once, with the decision.</p>
      <TableWorkbench<JournalOrder>
        workbenchId="execution-journal"
        sourceKey={JSON.stringify([accountId, symbol, strategy, tag, status, from, to])}
        sourceDescription="Retained execution orders for the selected account and filters, limited to 500 results. Totals cover the account and date window."
        rows={visibleOrders}
        getRowId={(order) => JSON.stringify([order.scope, order.orderId, order.attemptId])}
        ariaLabel="Retained orders for the selected account"
        emptyText={loading ? "Loading retained orders…" : "No retained orders match these filters. This does not establish complete historical coverage."}
        columns={[
          { id: "order", label: "Order", render: (order) => <Button type="button" size="sm" variant="ghost" className="px-1" onClick={() => setSelected({ orderId: order.orderId, attemptId: order.attemptId })} aria-expanded={detail?.orderId === order.orderId && detail?.attemptId === order.attemptId}>{order.orderId}</Button>, exportValue: (order) => order.orderId },
          { id: "symbol", label: "Symbol", render: (order) => order.symbol, exportValue: (order) => order.symbol },
          { id: "side", label: "Side", render: (order) => order.side, exportValue: (order) => order.side },
          { id: "status", label: "Status", render: (order) => order.status, exportValue: (order) => order.status },
          { id: "quantity", label: "Filled / requested", numeric: true, render: (order) => `${order.filledQuantity} / ${order.quantity}`, exportValue: (order) => `${order.filledQuantity} / ${order.quantity}` },
          { id: "strategy", label: "Strategy / tag", render: (order) => `${order.strategyId ?? "Unattributed"} / ${order.tag ?? VALUE_STATE_LABELS.unavailable}`, exportValue: (order) => `${order.strategyId ?? "Unattributed"} / ${order.tag ?? VALUE_STATE_LABELS.unavailable}` },
          { id: "updated", label: "Updated", render: (order) => formatTimestamp(new Date(order.updatedAt)), exportValue: (order) => order.updatedAt },
          { id: "data", label: "Market data at dispatch", render: (order) => order.providerDispute
            ? sameDisputeAsDecision(order)
              ? <Badge variant="warning" title={DISPUTED_AT_DECISION_TITLE}>Disputed at decision</Badge>
              : <Badge variant="warning" title={describeProviderDispute(order.providerDispute)}>{providerDisputeBadge(order.providerDispute)}</Badge>
            : order.providerDisputeMonitored
              ? <span className="text-muted-foreground" title={NO_DISPUTE_RETAINED_TITLE}>No dispute retained</span>
              : <span className="text-muted-foreground" title={NOT_MONITORED_TITLE}>Not monitored</span>,
            exportValue: (order) => order.providerDispute
              ? sameDisputeAsDecision(order)
                ? `Disputed at decision; still disputed at dispatch: ${describeProviderDispute(order.providerDispute)}`
                : describeProviderDispute(order.providerDispute)
              : order.providerDisputeMonitored ? "" : "Not monitored" }
        ]}
      />
      {!loading && !error && visibleOrders.length === 0 ? <p className="text-xs">No retained orders match these filters. This does not establish complete historical coverage.</p> : null}
      {detail ? <section aria-label={`Order ${detail.orderId} history`} className="border-t border-border pt-3"><h4 className="text-sm font-semibold">Order evidence: {detail.orderId}</h4><p className="break-all text-xs">Scope: {detail.scope} · Run: {detail.runId ?? "Unattributed"}</p><p className="break-all text-xs">Strategy decision: {describeDecision(detail)}</p>{detail.providerDispute && sameDisputeAsDecision(detail) ? <p className="text-xs">Still disputed at dispatch.</p> : null}{detail.providerDispute && !sameDisputeAsDecision(detail) ? <p role="note" aria-label="Provider disagreement at dispatch" className="mt-1 rounded-md border border-warning/40 bg-warning/10 px-2 py-1 text-xs">{dispatchDisputeLead(detail)}: {describeProviderDispute(detail.providerDispute)}</p> : null}<ol className="mt-2 space-y-2 text-xs">{detail.events.map((event) => <li key={event.eventId}><strong>{event.kind}</strong> · {formatTimestamp(new Date(event.recordedAt))}{event.report ? <p>Broker identity {event.report.gatewayOrderId ?? "unknown"}; predecessor {event.report.replacesOrderId ?? "none"}; cumulative fill {event.report.filledQuantity}; price {event.report.fillPrice ?? "unknown"}; commission {money(event.report.commission)}; fees {money(event.report.fees)}</p> : null}{event.activityFill ? <p>Provider fill {event.activityFill.fillId}: {event.activityFill.quantity} at {event.activityFill.price}; commission {money(event.activityFill.commission)}</p> : null}{event.detail ? <p>{event.detail}</p> : null}{event.kind === "ReplaceIntent" && event.providerDispute ? <p>Provider disagreement at this replacement: {describeProviderDispute(event.providerDispute)}</p> : null}</li>)}</ol><OrderLedgerPostings order={detail} /></section> : null}
  </section>;
}
