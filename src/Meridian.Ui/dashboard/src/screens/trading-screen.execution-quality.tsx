// Execution quality for the selected account: each retained order's fills measured against the
// quote retained when it was dispatched, added up by strategy. Read-only evidence; an order that
// cannot be measured is listed with the reason and left out of the totals.
import { useCallback, useEffect, useRef, useState } from "react";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Input } from "@/components/ui/input";
import { PanelReload } from "@/components/ui/panel-reload";
import {
  getJournalExecutionQuality,
  type JournalExecutionQuality,
  type JournalExecutionQualityGroup,
  type JournalExecutionQualityOrder
} from "@/lib/api/execution-workflows.api";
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
  "stale-reference": "The quote was more than 30 seconds old at dispatch",
  "unsupported-instrument": "Not recorded as a US-dollar US equity"
};

export const coverageLabel = (coverage: string) => EXECUTION_QUALITY_COVERAGE_LABELS[coverage] ?? coverage;
/** A shortfall is a cost: positive reads as paid, negative as saved. */
export const formatShortfall = (value: number | null | undefined) => formatCurrencyAmount(value ?? null, MEASURED_CURRENCY, { signed: true });
export const formatShortfallBasisPoints = (value: number | null | undefined) =>
  value == null ? UNAVAILABLE : `${formatDecimal(value, 2, { signed: true })} bp`;
const formatSeconds = (value: number | null | undefined) => value == null ? UNAVAILABLE : `${formatDecimal(value, 1)} s`;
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

/** The trade journal with the execution quality of the same account under it. */
export function ExecutionJournalSection({ accountId }: { accountId?: string | null }) {
  return (
    <>
      <ExecutionJournalPanel accountId={accountId} />
      {accountId ? <ExecutionQualityPanel accountId={accountId} /> : null}
    </>
  );
}

export function ExecutionQualityPanel({ accountId }: { accountId: string }) {
  const [quality, setQuality] = useState<JournalExecutionQuality | null>(null);
  const [loadedKey, setLoadedKey] = useState<string | null>(null);
  const [from, setFrom] = useState(""); const [to, setTo] = useState("");
  const [error, setError] = useState<string | null>(null); const [loading, setLoading] = useState(false);
  const [revision, setRevision] = useState(0);
  const refresh = useCallback(() => setRevision((value) => value + 1), []);
  const key = JSON.stringify([accountId, from, to]);
  const loadedRevision = useRef(0);
  useEffect(() => {
    // A reload of the same account and dates keeps the figures on screen until fresh ones arrive.
    const reloadOnly = loadedRevision.current !== revision; loadedRevision.current = revision; setError(null);
    if (!reloadOnly) { setQuality(null); setLoadedKey(null); }
    const controller = new AbortController(); setLoading(true);
    const timer = window.setTimeout(() => {
      const range = { from: from ? new Date(`${from}T00:00:00Z`).toISOString() : undefined, to: to ? new Date(`${to}T00:00:00Z`).toISOString() : undefined };
      void getJournalExecutionQuality(accountId, { signal: controller.signal }, range)
        .then((next) => {
          if (controller.signal.aborted) return;
          if (!isQuality(next)) throw new Error("Execution quality evidence is unavailable.");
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
  }, [accountId, from, to, key, revision]);

  const shown = loadedKey === key ? quality : null;
  const unmeasured = shown ? shown.total.filledOrders - shown.total.measuredOrders : 0;
  return (
    <section aria-label="Execution quality" aria-busy={loading} className="panel-surface space-y-3 rounded-lg border border-border p-4">
      <div className="flex items-center justify-between gap-3">
        <div>
          <h3 className="font-semibold">Execution quality</h3>
          <p className="text-xs text-muted-foreground">
            {shown?.method ?? "Each order's retained fills against the quote retained when it was dispatched."} A positive shortfall is a cost: a buy filled above the quote, or a sell below it.
          </p>
        </div>
        <PanelReload reload={refresh} failed={error !== null} busy={loading} what="execution quality" />
      </div>
      <div className="grid gap-2 md:grid-cols-3">
        <label className="text-xs">Dispatched from date (UTC)<Input type="date" value={from} onChange={(event) => setFrom(event.target.value)} /></label>
        <label className="text-xs">Dispatched before date (UTC)<Input type="date" value={to} min={from || undefined} onChange={(event) => setTo(event.target.value)} /></label>
      </div>
      {error ? <p role="alert">{error}</p> : null}
      {!shown && loading ? <p className="text-xs text-muted-foreground">Loading execution quality…</p> : null}
      {shown ? (
        <>
          <dl className="grid grid-cols-2 gap-2 text-xs md:grid-cols-4" data-testid="execution-quality-totals">
            <div><dt>Orders measured</dt><dd>{describeMeasured(shown.total)}</dd></div>
            <div><dt>Shortfall against dispatch quotes</dt><dd>{formatShortfall(shown.total.priceShortfall)}</dd></div>
            <div><dt>As a share of value at the quotes</dt><dd>{formatShortfallBasisPoints(shown.total.priceShortfallBasisPoints)}</dd></div>
            <div><dt>Commissions / fees on measured orders</dt><dd>{formatCurrencyAmount(shown.total.commissions ?? null, MEASURED_CURRENCY)} / {formatCurrencyAmount(shown.total.fees ?? null, MEASURED_CURRENCY)}</dd></div>
          </dl>
          {unmeasured > 0 ? (
            <p className="text-xs" data-testid="execution-quality-unmeasured">
              {formatCount(unmeasured)} filled {unmeasured === 1 ? "order is" : "orders are"} not in these totals because {unmeasured === 1 ? "it" : "they"} could not be measured. The reason is in each order's row.
            </p>
          ) : null}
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
                { id: "bps", label: "Share of value", numeric: true, sortValue: (group) => group.priceShortfallBasisPoints, render: (group) => formatShortfallBasisPoints(group.priceShortfallBasisPoints) }
              ]}
            />
          ) : null}
          <TableWorkbench<JournalExecutionQualityOrder>
            workbenchId="execution-quality"
            sourceKey={key}
            sourceDescription="Retained orders dispatched in the selected dates, each measured against the quote retained at its dispatch."
            rows={shown.orders}
            getRowId={(order) => JSON.stringify([order.orderId, order.attemptId])}
            ariaLabel="Execution quality by order"
            emptyText="No dispatched or filled orders are retained for these dates. This does not establish complete historical coverage."
            columns={[
              { id: "order", label: "Order", render: (order) => order.orderId, exportValue: (order) => order.orderId },
              { id: "symbol", label: "Symbol", render: (order) => `${order.side} ${order.symbol}`, exportValue: (order) => `${order.side} ${order.symbol}` },
              { id: "strategy", label: "Strategy", render: (order) => order.strategyId ?? "Unattributed", exportValue: (order) => order.strategyId ?? "Unattributed" },
              { id: "filled", label: "Filled / ordered", numeric: true, render: (order) => `${order.filledQuantity} / ${order.quantity}`, exportValue: (order) => `${order.filledQuantity} / ${order.quantity}` },
              { id: "reference", label: "Dispatch quote", numeric: true, render: (order) => formatPrice(order.referencePrice), exportValue: (order) => order.referencePrice ?? "" },
              { id: "average", label: "Average fill", numeric: true, render: (order) => formatPrice(order.averageFillPrice), exportValue: (order) => order.averageFillPrice ?? "" },
              { id: "shortfall", label: "Shortfall", numeric: true, render: (order) => formatShortfall(order.priceShortfall), exportValue: (order) => order.priceShortfall ?? "" },
              { id: "bps", label: "Share of value", numeric: true, render: (order) => formatShortfallBasisPoints(order.priceShortfallBasisPoints), exportValue: (order) => order.priceShortfallBasisPoints ?? "" },
              { id: "quoteAge", label: "Quote age at dispatch", numeric: true, priority: "low", render: (order) => formatSeconds(order.referenceAgeSeconds), exportValue: (order) => order.referenceAgeSeconds ?? "" },
              { id: "toFill", label: "First / last fill after dispatch", numeric: true, priority: "low", render: (order) => `${formatSeconds(order.secondsToFirstFill)} / ${formatSeconds(order.secondsToLastFill)}`, exportValue: (order) => `${order.secondsToFirstFill ?? ""} / ${order.secondsToLastFill ?? ""}` },
              { id: "coverage", label: "Measured", wrap: true, render: (order) => coverageLabel(order.coverage), exportValue: (order) => coverageLabel(order.coverage) },
              { id: "updated", label: "Updated", priority: "low", render: (order) => formatTimestamp(new Date(order.updatedAt)), exportValue: (order) => order.updatedAt }
            ]}
          />
        </>
      ) : null}
    </section>
  );
}
