// Execution quality for the selected account: each retained order's fills measured against the
// quote retained when it was dispatched, added up by strategy. Read-only evidence; an order that
// cannot be measured is listed with the reason and left out of the totals. Orders a strategy run
// placed also carry the price the run was acting on, and are measured from that price as well.
import { useCallback, useEffect, useRef, useState } from "react";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Drawer, DrawerBody } from "@/components/ui/drawer";
import { Input } from "@/components/ui/input";
import { PanelReload } from "@/components/ui/panel-reload";
import {
  getJournalExecutionQuality,
  type JournalExecutionCost,
  type JournalExecutionQuality,
  type JournalExecutionQualityGroup,
  type JournalExecutionQualityOrder
} from "@/lib/api/execution-workflows.api";
import { parseExactDecimal } from "@/lib/exact-decimal";
import { formatCount, formatCurrencyAmount, formatDecimal, formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { ExecutionJournalPanel } from "./trading-screen.journal";

const UNAVAILABLE = VALUE_STATE_LABELS.unavailable;
// Only orders recorded as US-dollar US equities are measured, so every money figure here is in dollars.
const MEASURED_CURRENCY = "USD";

/** Why an order is not in the totals, in the operator's words. */
export const EXECUTION_QUALITY_COVERAGE_LABELS: Record<string, string> = {
  measured: "Measured",
  unfilled: "No fill yet",
  "no-reference": "No quote was retained at dispatch",
  "fills-incomplete": "Fill prices or quantities are incomplete",
  "stale-reference": "The quote was more than 30 seconds old or observed after dispatch",
  "charges-incomplete": "A commission, fee or explicit slippage charge is missing",
  "unsupported-instrument": "Not recorded as a US-dollar US equity"
};

/** Why an order is not measured from its strategy's decision price, in the operator's words. */
export const DECISION_COVERAGE_LABELS: Record<string, string> = {
  measured: "Measured from the decision price",
  "no-decision-price": "No decision price was retained. Operator tickets, and orders placed outside a market event in their own symbol, carry none",
  "decision-after-dispatch": "The decision is timed after dispatch, so the clocks disagree",
  "dispatch-unmeasured": "Not measured at dispatch, so not measured from the decision"
};
export const decisionCoverageLabel = (coverage: string | null | undefined) =>
  coverage == null ? "No fill yet" : DECISION_COVERAGE_LABELS[coverage] ?? coverage;
const DECISION_SOURCE_LABELS: Record<string, string> = {
  "strategy-event:trade": "price of the trade the strategy was handling",
  "strategy-event:bar-close": "close of the bar the strategy was handling",
  "strategy-event:quote-midpoint": "midpoint of the quote the strategy was handling"
};

export const coverageLabel = (coverage: string) => EXECUTION_QUALITY_COVERAGE_LABELS[coverage] ?? coverage;
const costCoverage = (order: JournalExecutionQualityOrder) =>
  order.costCoverage ? coverageLabel(order.costCoverage) : order.coverage === "measured" ? "Price only" : coverageLabel(order.coverage);
/** A shortfall is a cost: positive reads as paid, negative as saved. */
export const formatShortfall = (value: number | null | undefined) => amount(value, true);
export const formatShortfallBasisPoints = (value: number | null | undefined) =>
  value == null ? UNAVAILABLE : `${formatDecimal(value, 2, { signed: true })} bp`;
const formatSeconds = (value: number | null | undefined) => value == null ? UNAVAILABLE : `${formatDecimal(value, 1)} s`;
function amount(value: number | null | undefined, signed = false): string {
  // A fractional-cent allowance or difference must remain distinguishable from zero.
  const decimals = Math.max(2, parseExactDecimal(value)?.scale ?? 0);
  return formatCurrencyAmount(value ?? null, MEASURED_CURRENCY, { signed, decimals });
}
const orderKey = (order: JournalExecutionQualityOrder) => JSON.stringify([order.orderId, order.attemptId]);
const formatPrice = (value: number | null | undefined) => value == null ? UNAVAILABLE : formatDecimal(value, 4);

/** "3 of 5 filled orders": the totals beside it cover only the first number. */
export function describeMeasured(group: Pick<JournalExecutionQualityGroup, "filledOrders" | "measuredOrders">): string {
  if (group.filledOrders === 0) return "No filled orders";
  return `${formatCount(group.measuredOrders)} of ${formatCount(group.filledOrders)} filled ${group.filledOrders === 1 ? "order" : "orders"}`;
}

function isQuality(value: unknown): value is JournalExecutionQuality {
  const candidate = value as Partial<JournalExecutionQuality> | null | undefined;
  return Boolean(candidate && Array.isArray(candidate.orders) && Array.isArray(candidate.byStrategy) && candidate.total);
}

function CostAmounts({ cost, budget }: { cost: JournalExecutionCost; budget: string }) {
  return <dl className="grid grid-cols-2 gap-2 text-xs tabular-nums @3xl:grid-cols-4">
    <div><dt>Value at dispatch quotes</dt><dd>{amount(cost.referenceValue)}</dd></div>
    <div><dt>Price shortfall</dt><dd>{formatShortfall(cost.priceShortfall)}</dd></div>
    <div><dt>Commissions / fees</dt><dd>{amount(cost.commissions)} / {amount(cost.fees)}</dd></div>
    <div><dt>Explicit slippage charge</dt><dd>{amount(cost.slippageCost)}</dd></div>
    <div><dt>Total cost (USD)</dt><dd className="font-semibold">{formatShortfall(cost.totalCost)}</dd></div>
    <div><dt>Cost in basis points</dt><dd>{formatShortfallBasisPoints(cost.totalCostBasisPoints)}</dd></div>
    {budget && <>
      <div><dt>Budget at {budget} bp</dt><dd>{amount(cost.budgetAmount)}</dd></div>
      <div><dt>Cost less budget</dt><dd className="font-semibold">{formatShortfall(cost.excessCost)}</dd></div>
    </>}
  </dl>;
}

function OrderCosts({ order, budget }: { order: JournalExecutionQualityOrder; budget: string }) {
  const supported = order.coverage !== "unsupported-instrument";
  return <DrawerBody className="break-words text-xs">
    <p className="font-semibold">{order.side} {order.symbol} · {order.status}</p>
    <dl className="space-y-1">
      <div><dt>Order / attempt</dt><dd>{order.orderId} / {order.attemptId ?? UNAVAILABLE}</dd></div>
      <div><dt>Strategy / run</dt><dd>{order.strategyId ?? "Unattributed"} / {order.runId ?? UNAVAILABLE}</dd></div>
      <div><dt>Filled / unfilled quantity</dt><dd>{order.filledQuantity} / {order.unfilledQuantity}</dd></div>
      <div><dt>Dispatch quote / average fill</dt><dd>{formatPrice(order.referencePrice)} / {formatPrice(order.averageFillPrice)}</dd></div>
      <div><dt>Quote source and observation</dt><dd>{order.referenceSource ?? UNAVAILABLE} · {order.referenceObservedAt ? formatTimestamp(new Date(order.referenceObservedAt)) : UNAVAILABLE}</dd></div>
    </dl>
    <div className="space-y-2 border-t border-border pt-3" data-testid="order-decision-evidence">
      <p className="font-semibold">From the strategy's decision</p>
      {order.decision ? <>
        <dl className="grid grid-cols-2 gap-2 tabular-nums">
          <div><dt>Decision price</dt><dd>{formatPrice(order.decision.price)} · {DECISION_SOURCE_LABELS[order.decision.source] ?? order.decision.source}</dd></div>
          <div><dt>Decided</dt><dd>{formatTimestamp(new Date(order.decision.observedAt))} · {formatSeconds(order.decision.secondsToDispatch)} before dispatch</dd></div>
          <div><dt>Decision to dispatch quote</dt><dd>{formatShortfall(order.decision.decisionToDispatchCost)} · {formatShortfallBasisPoints(order.decision.decisionToDispatchBasisPoints)}</dd></div>
          <div><dt>Dispatch quote to fills</dt><dd>{formatShortfall(order.priceShortfall)}</dd></div>
          <div><dt>Fills against the decision price</dt><dd className="font-semibold">{formatShortfall(order.decision.decisionShortfall)} · {formatShortfallBasisPoints(order.decision.decisionShortfallBasisPoints)}</dd></div>
        </dl>
        <p className="text-muted-foreground">Basis points are of the filled quantity at the decision price. The dispatch quote is the side the order trades against, so the first figure includes the spread to that side.{order.unfilledQuantity > 0 ? " The unfilled quantity is not priced." : ""}</p>
      </> : <p>{decisionCoverageLabel(order.decisionCoverage)}.</p>}
    </div>
    <div className="space-y-2 border-t border-border pt-3">
      {order.cost ? <CostAmounts cost={order.cost} budget={budget} /> : <>
        <p>Total cost unavailable. {costCoverage(order)}</p>
        {supported && <dl className="grid grid-cols-2 gap-2">
          <div><dt>Commissions / fees</dt><dd>{amount(order.commissions)} / {amount(order.fees)}</dd></div>
          <div><dt>Explicit slippage charge</dt><dd>{amount(order.slippageCost)}</dd></div>
        </dl>}
      </>}
      <p>Net fill cash flow (USD) · {supported ? formatShortfall(order.netFillCashFlow) : UNAVAILABLE}</p>
      <p className="text-muted-foreground">Positive cash flow means proceeds. It includes reported charges. Price shortfall is already reflected in fill prices.</p>
    </div>
  </DrawerBody>;
}

/** The trade journal with the execution quality of the same account under it. */
export function ExecutionJournalSection({ accountId }: { accountId?: string | null }) {
  return (
    <>
      <ExecutionJournalPanel accountId={accountId} />
      {accountId ? <ExecutionQualityPanel key={accountId} accountId={accountId} /> : null}
    </>
  );
}

export function ExecutionQualityPanel({ accountId }: { accountId: string }) {
  const [quality, setQuality] = useState<JournalExecutionQuality | null>(null);
  const [loadedKey, setLoadedKey] = useState<string | null>(null);
  const [from, setFrom] = useState(""); const [to, setTo] = useState("");
  const [runId, setRunId] = useState("");
  const [budget, setBudget] = useState("");
  const [selection, setSelection] = useState<string | null>(null);
  const invalidBudget = budget !== "" && !/^0*(?:[0-9]{1,4}(?:\.[0-9]{1,24})?|\.[0-9]{1,24}|10000(?:\.0{1,24})?)$/.test(budget);
  const invalidRun = runId !== "" && !runId.trim();
  const invalidDates = Boolean(from && to && to <= from);
  const [error, setError] = useState<string | null>(null); const [loading, setLoading] = useState(false);
  const [revision, setRevision] = useState(0);
  const refresh = useCallback(() => setRevision((value) => value + 1), []);
  const key = JSON.stringify([accountId, from, to, runId, budget]);
  const loadedRevision = useRef(0);
  useEffect(() => {
    // A reload of the same account and dates keeps the figures on screen until fresh ones arrive.
    const reloadOnly = loadedRevision.current !== revision; loadedRevision.current = revision; setError(null);
    if (!reloadOnly) { setQuality(null); setLoadedKey(null); setSelection(null); }
    if (invalidBudget || invalidRun || invalidDates) { setLoading(false); return; }
    const controller = new AbortController(); setLoading(true);
    const timer = window.setTimeout(() => {
      const range = {
        from: from ? new Date(`${from}T00:00:00Z`).toISOString() : undefined,
        to: to ? new Date(`${to}T00:00:00Z`).toISOString() : undefined,
        runId: runId || undefined, budgetBasisPoints: budget || undefined
      };
      void getJournalExecutionQuality(accountId, { signal: controller.signal }, range)
        .then((next) => {
          if (controller.signal.aborted) return;
          if (!isQuality(next)) throw new Error("Execution quality evidence is unavailable.");
          if ((next.accountId != null && next.accountId.toLowerCase() !== accountId.toLowerCase())
              || (next.runId ?? "") !== runId || (runId && next.orders.some(order => order.runId !== runId))
              || (next.budgetBasisPoints ?? null) !== (budget === "" ? null : Number(budget))) {
            throw new Error("Execution quality did not match the selected account, run or budget.");
          }
          setQuality(next); setLoadedKey(key);
        })
        .catch((reason: unknown) => {
          if (controller.signal.aborted) return;
          setQuality(null); setLoadedKey(null);
          setError(reason instanceof Error ? reason.message : "Execution quality evidence is unavailable.");
        })
        .finally(() => { if (!controller.signal.aborted) setLoading(false); });
    }, 200);
    return () => { controller.abort(); window.clearTimeout(timer); };
  }, [accountId, from, to, runId, budget, invalidBudget, invalidRun, invalidDates, key, revision]);

  const shown = loadedKey === key ? quality : null;
  const selected = selection ? shown?.orders.find(order => orderKey(order) === selection) : null;
  const cost = shown?.total.cost;
  const decision = shown?.total.decision;
  const unmeasured = shown ? shown.total.filledOrders - shown.total.measuredOrders : 0;
  return (
    <section aria-label="Execution quality" aria-busy={loading} className="panel-surface space-y-3 rounded-lg border border-border p-4">
      <div className="flex items-center justify-between gap-3">
        <div>
          <h3 className="font-semibold">Execution quality</h3>
          <p className="text-xs text-muted-foreground">
            {shown?.method ?? "Each order's retained fills against the quote retained when it was dispatched."} A positive shortfall means a buy filled above the quote or a sell below it.
          </p>
        </div>
        <PanelReload reload={refresh} failed={error !== null} busy={loading} what="execution quality" />
      </div>
      <div className="grid gap-2 sm:grid-cols-2 xl:grid-cols-4">
        <label className="text-xs">Dispatched from date (UTC)<Input type="date" value={from} onChange={(event) => setFrom(event.target.value)} /></label>
        <label className="text-xs">Dispatched before date (UTC)<Input type="date" value={to} min={from || undefined} error={invalidDates} onChange={(event) => setTo(event.target.value)} /></label>
        <label className="text-xs">Exact run ID<Input value={runId} placeholder="All runs" error={invalidRun} onChange={(event) => setRunId(event.target.value)} /></label>
        <label className="text-xs">Cost budget (bp)<Input inputMode="decimal" placeholder="No comparison" value={budget} error={invalidBudget} onChange={(event) => setBudget(event.target.value)} /></label>
      </div>
      <p className="text-xs text-muted-foreground">Enter an optional research assumption for total cost in basis points of filled value at dispatch quotes. This scenario changes no limits or orders.</p>
      {invalidBudget && <p role="alert">Enter a budget from 0 to 10,000 bp using up to 24 decimal places, or clear the field.</p>}
      {invalidRun && <p role="alert">Enter a run ID or clear the field.</p>}
      {invalidDates && <p role="alert">Choose an end date after the start date.</p>}
      {error ? <p role="alert">{error}</p> : null}
      {!shown && loading ? <p className="text-xs text-muted-foreground">Loading execution quality…</p> : null}
      {shown ? (
        <>
          <dl className="grid grid-cols-2 gap-2 text-xs md:grid-cols-4" data-testid="execution-quality-totals">
            <div><dt>Orders measured</dt><dd>{describeMeasured(shown.total)}</dd></div>
            <div><dt>Shortfall against dispatch quotes</dt><dd>{formatShortfall(shown.total.priceShortfall)}</dd></div>
            <div><dt>As a share of value at the quotes</dt><dd>{formatShortfallBasisPoints(shown.total.priceShortfallBasisPoints)}</dd></div>
            <div><dt>Commissions / fees on measured orders</dt><dd>{amount(shown.total.commissions)} / {amount(shown.total.fees)}</dd></div>
          </dl>
          {unmeasured > 0 ? (
            <p className="text-xs" data-testid="execution-quality-unmeasured">
              {formatCount(unmeasured)} filled {unmeasured === 1 ? "order is" : "orders are"} not in these totals because {unmeasured === 1 ? "it" : "they"} could not be measured. The reason is in each order's row.
            </p>
          ) : null}
          <section className="@container space-y-2 border-y border-border py-3" aria-label="Total execution cost">
            <h4 className="text-sm font-semibold">Execution cost including charges</h4>
            {cost ? <>
              <p className="text-xs">Quotes and charges cover {formatCount(cost.coveredOrders)} of {formatCount(shown.total.filledOrders)} filled {shown.total.filledOrders === 1 ? "order" : "orders"}.
                These cost figures include only covered orders.{budget && " A positive difference exceeds the scenario budget."}</p>
              <CostAmounts cost={cost} budget={budget} />
            </> : <p className="text-xs">No complete execution cost is available for this selection.</p>}
            <p className="text-xs text-muted-foreground">
              Total cost adds commissions, fees and explicit slippage charges to price shortfall. Select an order to inspect its cash flow and any missing evidence.
            </p>
          </section>
          <section className="space-y-2 border-b border-border pb-3" aria-label="Cost from decision to fill">
            <h4 className="text-sm font-semibold">From decision to fill</h4>
            {decision ? <>
              <p className="text-xs">
                {formatCount(decision.measuredOrders)} of {formatCount(shown.total.measuredOrders)} measured {shown.total.measuredOrders === 1 ? "order retains" : "orders retain"} the price the strategy run was acting on. These figures include only those orders.
              </p>
              <dl className="grid grid-cols-2 gap-2 text-xs tabular-nums md:grid-cols-4" data-testid="execution-quality-decision">
                <div><dt>Value at decision prices</dt><dd>{amount(decision.decisionValue)}</dd></div>
                <div><dt>Decision to dispatch quote</dt><dd>{formatShortfall(decision.decisionToDispatchCost)}</dd></div>
                <div><dt>Dispatch quote to fills</dt><dd>{formatShortfall(decision.dispatchToFillCost)}</dd></div>
                <div><dt>Fills against decision prices</dt><dd className="font-semibold">{formatShortfall(decision.decisionShortfall)} · {formatShortfallBasisPoints(decision.decisionShortfallBasisPoints)}</dd></div>
              </dl>
            </> : <p className="text-xs" data-testid="execution-quality-no-decision">No measured order in this selection retains a decision price. Only orders placed by a strategy run carry one.</p>}
            <p className="text-xs text-muted-foreground">
              The decision price is the trade price, bar close or quote midpoint of the market event the strategy was handling when it placed the order. The dispatch quote is the side the order trades against, so the move to it includes the spread. Explicit slippage charges are not in these figures. Quantity left unfilled is not priced.
            </p>
          </section>
          {shown.byStrategy.length > 0 ? (
            <DenseDataTable<JournalExecutionQualityGroup>
              ariaLabel="Execution quality by strategy"
              rows={shown.byStrategy}
              getRowId={(group) => group.key ?? "\u0000unattributed"}
              emptyText="No strategy has a filled order."
              columns={[
                { id: "strategy", label: "Strategy", rowHeader: true, sortValue: (group) => group.key, render: (group) => group.key ?? "Unattributed" },
                { id: "measured", label: "Orders measured", render: (group) => describeMeasured(group) },
                { id: "shortfall", label: "Shortfall", numeric: true, sortValue: (group) => group.priceShortfall, render: (group) => formatShortfall(group.priceShortfall) },
                { id: "bps", label: "Share of value", numeric: true, sortValue: (group) => group.priceShortfallBasisPoints, render: (group) => formatShortfallBasisPoints(group.priceShortfallBasisPoints) },
                { id: "decided", label: "Measured from decision", render: (group) => group.decision ? `${group.decision.measuredOrders} of ${group.measuredOrders}` : UNAVAILABLE },
                { id: "toDispatch", label: "Decision to dispatch", numeric: true, sortValue: (group) => group.decision?.decisionToDispatchCost, render: (group) => formatShortfall(group.decision?.decisionToDispatchCost) },
                { id: "fromDecision", label: "From decision (bp)", numeric: true, sortValue: (group) => group.decision?.decisionShortfallBasisPoints, render: (group) => formatShortfallBasisPoints(group.decision?.decisionShortfallBasisPoints) },
                { id: "covered", label: "Cost coverage", render: (group) => group.cost ? `${group.cost.coveredOrders} of ${group.filledOrders}` : UNAVAILABLE },
                { id: "cost", label: "Total cost", numeric: true, sortValue: (group) => group.cost?.totalCost, render: (group) => formatShortfall(group.cost?.totalCost) },
                { id: "costBps", label: "Total cost (bp)", numeric: true, sortValue: (group) => group.cost?.totalCostBasisPoints, render: (group) => formatShortfallBasisPoints(group.cost?.totalCostBasisPoints) }
              ]}
            />
          ) : null}
          <TableWorkbench<JournalExecutionQualityOrder>
            workbenchId="execution-quality"
            sourceKey={key}
            sourceDescription="Retained orders dispatched in the selected dates, each measured against the quote retained at its dispatch."
            exportContext={{ accountId, runId: runId || "All runs", budgetBasisPoints: budget || "No budget", from, to, costCurrency: MEASURED_CURRENCY }}
            rows={shown.orders}
            getRowId={orderKey}
            ariaLabel="Execution quality by order"
            emptyText="No dispatched or filled orders are retained for these dates. This does not establish complete historical coverage."
            columns={[
              { id: "order", label: "Order", render: (order) =>
                <Button type="button" size="sm" variant="ghost" className="px-1" aria-haspopup="dialog"
                  aria-label={`${order.orderId} · inspect attempt ${order.attemptId ?? UNAVAILABLE}`}
                  onClick={() => setSelection(orderKey(order))}>{order.orderId}</Button>, exportValue: (order) => order.orderId },
              { id: "symbol", label: "Symbol", render: (order) => `${order.side} ${order.symbol}`, exportValue: (order) => `${order.side} ${order.symbol}` },
              { id: "strategy", label: "Strategy", priority: "medium", render: (order) => order.strategyId ?? "Unattributed", exportValue: (order) => order.strategyId ?? "Unattributed" },
              { id: "filled", label: "Filled / ordered", numeric: true, render: (order) => `${order.filledQuantity} / ${order.quantity}`, exportValue: (order) => `${order.filledQuantity} / ${order.quantity}` },
              { id: "reference", label: "Dispatch quote", priority: "medium", numeric: true, render: (order) => formatPrice(order.referencePrice), exportValue: (order) => order.referencePrice ?? "" },
              { id: "average", label: "Average fill", priority: "medium", numeric: true, render: (order) => formatPrice(order.averageFillPrice), exportValue: (order) => order.averageFillPrice ?? "" },
              { id: "shortfall", label: "Shortfall", numeric: true, render: (order) => formatShortfall(order.priceShortfall), exportValue: (order) => order.priceShortfall ?? "" },
              { id: "bps", label: "Share of value", priority: "medium", numeric: true, render: (order) => formatShortfallBasisPoints(order.priceShortfallBasisPoints), exportValue: (order) => order.priceShortfallBasisPoints ?? "" },
              { id: "decisionPrice", label: "Decision price", priority: "low", numeric: true, render: (order) => formatPrice(order.decision?.price), exportValue: (order) => order.decision?.price ?? "" },
              { id: "toDispatch", label: "Decision to dispatch", priority: "medium", numeric: true, sortValue: (order) => order.decision?.decisionToDispatchCost, render: (order) => formatShortfall(order.decision?.decisionToDispatchCost), exportValue: (order) => order.decision?.decisionToDispatchCost ?? "" },
              { id: "fromDecision", label: "Fills against decision", priority: "medium", numeric: true, sortValue: (order) => order.decision?.decisionShortfall, render: (order) => formatShortfall(order.decision?.decisionShortfall), exportValue: (order) => order.decision?.decisionShortfall ?? "" },
              { id: "decisionCoverage", label: "Decision coverage", priority: "low", wrap: true, render: (order) => decisionCoverageLabel(order.decisionCoverage), exportValue: (order) => decisionCoverageLabel(order.decisionCoverage) },
              { id: "cost", label: "Total cost", numeric: true, sortValue: (order) => order.cost?.totalCost, render: (order) => formatShortfall(order.cost?.totalCost), exportValue: (order) => order.cost?.totalCost ?? "" },
              { id: "excess", label: "Cost less budget", numeric: true, hideWhenEmpty: () => !budget, sortValue: (order) => order.cost?.excessCost, render: (order) => formatShortfall(order.cost?.excessCost), exportValue: (order) => order.cost?.excessCost ?? "" },
              { id: "attempt", label: "Attempt", priority: "low", render: (order) => order.attemptId ?? UNAVAILABLE, exportValue: (order) => order.attemptId ?? "" },
              { id: "run", label: "Run ID", priority: "low", render: (order) => order.runId ?? UNAVAILABLE, exportValue: (order) => order.runId ?? "" },
              { id: "quoteAge", label: "Quote age at dispatch", numeric: true, priority: "low", render: (order) => formatSeconds(order.referenceAgeSeconds), exportValue: (order) => order.referenceAgeSeconds ?? "" },
              { id: "toFill", label: "First / last fill after dispatch", numeric: true, priority: "low", render: (order) => `${formatSeconds(order.secondsToFirstFill)} / ${formatSeconds(order.secondsToLastFill)}`, exportValue: (order) => `${order.secondsToFirstFill ?? ""} / ${order.secondsToLastFill ?? ""}` },
              { id: "coverage", label: "Cost coverage", wrap: true, render: (order) => costCoverage(order), exportValue: (order) => costCoverage(order) },
              { id: "updated", label: "Updated", priority: "low", render: (order) => formatTimestamp(new Date(order.updatedAt)), exportValue: (order) => order.updatedAt }
            ]}
          />
          <Drawer open={Boolean(selected)} title="Order cost evidence" onClose={() => setSelection(null)}>
            {selected && <OrderCosts order={selected} budget={budget} />}
          </Drawer>
        </>
      ) : null}
    </section>
  );
}
