import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { useId } from "react";
import { formatDecimal, VALUE_STATE_LABELS } from "@/lib/format";
import {
  buildParityCostWaterfall,
  waterfallPercent,
  type ParityBandedVerdict,
  type ParityGapAttribution,
  type ParityWaterfallKind
} from "./strategy-screen.parity-waterfall.view-model";

const BAR_COLORS: Record<ParityWaterfallKind, string> = {
  cost: "var(--chart-drawdown)",
  saving: "var(--chart-equity)",
  total: "var(--chart-primary)",
  zero: "var(--chart-axis)",
  "in-price": "var(--chart-axis)"
};
const KIND_LABELS: Record<ParityWaterfallKind, string> = {
  cost: "cost to this run", saving: "saving to this run", total: "total", zero: "no difference", "in-price": "inside price"
};
const STATUS_LABELS: Record<string, string> = {
  attributed: "Every part of both runs' fill economics is retained",
  partial: "Some charges are not retained, so they are left out of every figure"
};
const BANDED_LABELS: Record<string, string> = {
  "within-tolerance": "Within the configured tolerance bands",
  "outside-tolerance": "Outside the configured tolerance bands",
  unassessed: "Not set against the tolerance bands"
};
const SOURCE_LABELS: Record<string, string> = {
  "execution-journal": "execution journal fill reports",
  "run-fill": "the run's own fills (commission only)"
};
const BUCKET_LABELS: Record<string, string> = {
  "on-time": "Paired, on time", delayed: "Paired, filled late", "quantity-difference": "Paired, different quantity",
  missed: "Only in the backtest", extra: "Only in this run"
};
const money = (value: number | null | undefined, signed = true) =>
  value == null ? VALUE_STATE_LABELS.unavailable : formatDecimal(value, 2, { signed });

/** Backtest-versus-paper cost bridge over each booking's own economics. Evidence only. */
export function StrategyRunParityCostWaterfall({ gap, banded }: { gap?: ParityGapAttribution | null; banded?: ParityBandedVerdict | null }) {
  const titleId = useId();
  const waterfall = buildParityCostWaterfall(gap);
  if (!gap || gap.status === "unassessed" || !waterfall) {
    return gap ? <div className="space-y-1 border-t border-border pt-2" data-testid="parity-gap">
      <p className="font-semibold">Backtest to paper cost waterfall</p>
      <p role="status">{gap.detail}</p>
    </div> : null;
  }
  const zero = waterfallPercent(0, waterfall);
  return <div className="space-y-2 border-t border-border pt-2" data-testid="parity-gap" role="group" aria-labelledby={titleId}>
    <p id={titleId} className="font-semibold">Backtest to paper cost waterfall</p>
    <p>{STATUS_LABELS[gap.status] ?? gap.status}{gap.from && gap.to ? `, ${gap.from} to ${gap.to}` : ""}. Read from {SOURCE_LABELS[gap.observedSource ?? ""] ?? gap.observedSource ?? VALUE_STATE_LABELS.unavailable}.</p>
    {banded ? <p data-testid="parity-banded"><strong>{BANDED_LABELS[banded.status] ?? banded.status}: </strong>{banded.detail}</p> : null}
    <ol className="space-y-1" aria-label="Gap to the backtest by cause; positive is a cost to this run">
      {waterfall.steps.map((step) => {
        const left = Math.min(waterfallPercent(step.start, waterfall), waterfallPercent(step.end, waterfall));
        const width = Math.abs(waterfallPercent(step.end, waterfall) - waterfallPercent(step.start, waterfall));
        const amount = step.amount == null ? "In price" : money(step.amount);
        const description = step.amount == null
          ? `${step.label}: the backtest keeps its modelled slippage in its fill prices, so it is compared inside price`
          : `${step.label}: ${amount} (${KIND_LABELS[step.kind]})`;
        return <li key={step.key} className="grid grid-cols-[10rem_1fr_6rem] items-center gap-2" data-testid={`parity-gap-step-${step.key}`} title={description}>
          <span className={step.kind === "total" ? "font-semibold" : undefined}>{step.label}</span>
          <span className="relative block h-3" aria-hidden="true">
            <span className="absolute inset-y-0 w-px" style={{ left: `${zero}%`, background: "var(--chart-axis)" }} />
            {step.amount != null && width > 0
              ? <span className="absolute inset-y-0 rounded-sm" style={{ left: `${left}%`, width: `max(${width}%, 2px)`, background: BAR_COLORS[step.kind] }} />
              : <span className="absolute inset-y-0 w-0.5" style={{ left: `${left}%`, background: BAR_COLORS[step.kind] }} />}
          </span>
          <span className="text-right font-mono tabular-nums">{amount}</span>
        </li>;
      })}
    </ol>
    <dl className="grid grid-cols-2 gap-1 tabular-nums">
      <dt>Backtest / this run, fills net of charges</dt><dd>{money(gap.backtestNetCash, false)} / {money(gap.observedNetCash, false)}</dd>
      <dt>Orders paired / only in the backtest / only in this run</dt><dd>{gap.matched ?? 0} / {gap.missed ?? 0} / {gap.extra ?? 0}</dd>
      {gap.components?.slippage == null && gap.observedExplicitSlippage != null
        ? <><dt>Slippage this run paid as cash (inside the price comparison)</dt><dd>{money(gap.observedExplicitSlippage, false)}</dd></>
        : null}
      {(gap.symbols ?? []).slice(0, 5).map((row) => <div key={row.symbol} className="contents">
        <dt>{row.symbol}</dt><dd>{money(row.gap)}</dd>
      </div>)}
    </dl>
    {(gap.buckets ?? []).some((bucket) => bucket.orders > 0)
      ? <div data-testid="parity-gap-buckets">
        <DenseDataTable<NonNullable<typeof gap.buckets>[number]>
          rows={(gap.buckets ?? []).filter((bucket) => bucket.orders > 0)}
          getRowId={(bucket) => bucket.bucket}
          getRowAriaLabel={(bucket) => BUCKET_LABELS[bucket.bucket] ?? bucket.bucket}
          maxVisibleRows={null}
          ariaLabel="Gap by group of orders"
          caption="Gap by group of orders"
          emptyText="No orders in any group."
          columns={[
            { id: "group", label: "Group", rowHeader: true, render: (bucket) => BUCKET_LABELS[bucket.bucket] ?? bucket.bucket },
            { id: "orders", label: "Orders", numeric: true, render: (bucket) => bucket.orders },
            { id: "price", label: "Price and timing", numeric: true, render: (bucket) => bucket.components ? money(bucket.components.price + bucket.components.timing + (bucket.components.slippage ?? 0)) : VALUE_STATE_LABELS.unavailable },
            { id: "charges", label: "Commission and fees", numeric: true, render: (bucket) => bucket.components ? money(bucket.components.commissionAndFees) : VALUE_STATE_LABELS.unavailable },
            { id: "gap", label: "Gap", numeric: true, render: (bucket) => money(bucket.gap) },
          ]}
        />
      </div>
      : null}
    {gap.positionDifferences?.length ? <p role="note" data-testid="parity-gap-positions">The runs end these dates holding different quantities of {gap.positionDifferences.join(", ")}; the cash those fills moved is matched by holdings that are not marked.</p> : null}
    {gap.excludedSymbols?.length ? <p role="note" data-testid="parity-gap-excluded">Left out of every figure: {gap.excludedSymbols.join(", ")}, settled by variation margin, which moves no notional.</p> : null}
    {gap.unknownComponents?.length ? <p role="note" data-testid="parity-gap-unknown">Not retained, so left out: {gap.unknownComponents.join(", ")}.</p> : null}
    <p className="text-muted-foreground">Positive is a cost to this run. Each run is read in its own booking: the backtest keeps modelled slippage in its fill prices, the paper book charges it as cash, so the same cost booked differently shows no gap. Missed, extra and quantity figures are the cash those fills moved; positions they leave open are not marked. This changes no assumption, limit or approval.</p>
  </div>;
}
