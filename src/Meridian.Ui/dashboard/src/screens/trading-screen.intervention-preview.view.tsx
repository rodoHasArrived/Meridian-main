import { AlertTriangle } from "lucide-react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { formatTimestamp } from "@/lib/format";
import {
  buildInterventionPreviewDisplay,
  interventionPreviewFailureText,
  type InterventionHeldOrderRow,
  type InterventionOrderRow,
  type InterventionPreviewLoad
} from "./trading-screen.intervention-preview";

const ORDER_COLUMNS: DenseDataTableColumn<InterventionOrderRow>[] = [
  { id: "symbol", label: "Symbol", rowHeader: true, render: (row) => <span className="font-mono">{row.symbol}</span> },
  { id: "side", label: "Side", render: (row) => row.side },
  { id: "type", label: "Type", render: (row) => row.type },
  { id: "remaining", label: "Remaining of quantity", numeric: true, render: (row) => row.remainingText },
  { id: "limit", label: "Limit", numeric: true, render: (row) => row.limitText },
  { id: "status", label: "Status", render: (row) => row.status }
];

const HELD_ORDER_COLUMNS: DenseDataTableColumn<InterventionHeldOrderRow>[] = [
  { id: "symbol", label: "Symbol", rowHeader: true, render: (row) => <span className="font-mono">{row.symbol}</span> },
  { id: "side", label: "Side", render: (row) => row.side },
  { id: "type", label: "Type", render: (row) => row.type },
  { id: "quantity", label: "Quantity", numeric: true, render: (row) => row.quantityText },
  { id: "limit", label: "Limit", numeric: true, render: (row) => row.limitText },
  { id: "status", label: "Approval", render: (row) => row.status },
  { id: "reason", label: "Held because", render: (row) => row.reason }
];

function EffectList({ heading, items }: { heading: string; items: string[] }) {
  if (items.length === 0) return null;
  return (
    <div>
      <h3 className="font-semibold text-foreground">{heading}</h3>
      <ul aria-label={heading} className="mt-1 list-disc space-y-1 pl-5">
        {items.map((item) => <li key={item}>{item}</li>)}
      </ul>
    </div>
  );
}

/** What a pause or stop would and would not do, shown inside the confirmation before the command is sent. */
export function StrategyInterventionPreviewPanel({ load }: { load: InterventionPreviewLoad }) {
  if (load.status === "loading") {
    return <p role="status" className="border-y border-border py-2 text-sm text-muted-foreground">Loading what this command will affect…</p>;
  }

  if (load.status === "failed") {
    return (
      <p role="status" className="rounded-lg border border-warning/30 bg-warning/10 px-4 py-3 text-sm text-warning">
        {interventionPreviewFailureText(load.message)}
      </p>
    );
  }

  const display = buildInterventionPreviewDisplay(load.preview);
  return (
    <section aria-label="What this command will affect" className="max-h-[50vh] space-y-3 overflow-auto border-y border-border py-3 text-sm">
      <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
        <dt className="text-muted-foreground">Current status</dt><dd>{display.statusText}</dd>
        <dt className="text-muted-foreground">Run</dt><dd className="break-all">{display.runText}</dd>
        <dt className="text-muted-foreground">Read at</dt><dd>{formatTimestamp(display.observedAt)}</dd>
      </dl>

      {display.refusal ? (
        <div role="alert" className="rounded-lg border border-danger/30 bg-danger/10 px-4 py-3 text-danger">
          <p className="font-semibold">The service expected to refuse this command when this was read</p>
          <p>{display.refusal}</p>
          <p>You can still send it; the result will say what happened.</p>
        </div>
      ) : null}

      {display.blocks.length > 0 ? (
        <div role="alert" aria-label="Conditions that prevent a clean outcome" className="rounded-lg border border-warning/30 bg-warning/10 px-4 py-3 text-warning">
          <p className="flex items-center gap-2 font-semibold"><AlertTriangle className="h-4 w-4 shrink-0" aria-hidden="true" />Warning: this can prevent a clean outcome</p>
          <ul className="mt-1 list-disc space-y-1 pl-5">
            {display.blocks.map((item) => <li key={item}>{item}</li>)}
          </ul>
        </div>
      ) : null}

      <EffectList heading="This will" items={display.will} />
      <EffectList heading="This will not" items={display.willNot} />

      <div>
        <h3 className="font-semibold text-foreground">Open orders</h3>
        <p className="mt-1">{display.orders.detail}</p>
        {display.orders.withheldText ? <p className="mt-1">{display.orders.withheldText}</p> : null}
        {display.orders.rows.length > 0 ? (
          <div className="mt-2">
            <DenseDataTable<InterventionOrderRow>
              ariaLabel="Open orders for this run"
              columns={ORDER_COLUMNS}
              rows={display.orders.rows}
              getRowId={(row) => row.orderId}
              getRowAriaLabel={(row) => `${row.side} ${row.symbol}, ${row.remainingText} remaining, ${row.status}`}
              emptyText="No open orders are listed."
              maxVisibleRows={null}
            />
          </div>
        ) : null}
      </div>

      <div>
        <h3 className="font-semibold text-foreground">Orders waiting for risk approval</h3>
        <p className="mt-1">{display.heldOrders.detail}</p>
        {display.heldOrders.splitText ? <p className="mt-1">{display.heldOrders.splitText}</p> : null}
        {display.heldOrders.withheldText ? <p className="mt-1">{display.heldOrders.withheldText}</p> : null}
        {display.heldOrders.rows.length > 0 ? (
          <div className="mt-2">
            <DenseDataTable<InterventionHeldOrderRow>
              ariaLabel="Orders of this run waiting for risk approval"
              columns={HELD_ORDER_COLUMNS}
              rows={display.heldOrders.rows}
              getRowId={(row) => row.escalationId}
              getRowAriaLabel={(row) => `${row.side} ${row.symbol}, ${row.quantityText}, ${row.status}`}
              emptyText="No held orders are listed."
              maxVisibleRows={null}
            />
          </div>
        ) : null}
      </div>

      <div>
        <h3 className="font-semibold text-foreground">Positions</h3>
        <p className="mt-1">{display.positions.detail}</p>
        {display.positions.rows.length > 0 ? (
          <ul aria-label="Open positions for this run" className="mt-1 space-y-0.5 font-mono text-xs">
            {display.positions.rows.map((row) => <li key={row.symbol}>{row.symbol} {row.quantityText}</li>)}
          </ul>
        ) : null}
      </div>

      {display.authorizationText ? (
        <div>
          <h3 className="font-semibold text-foreground">Live authorization</h3>
          <p className="mt-1">{display.authorizationText}</p>
        </div>
      ) : null}

      {display.warnings.length > 0 ? (
        <ul aria-label="Preview warnings" className="list-disc space-y-1 pl-5 text-warning">
          {display.warnings.map((warning) => <li key={warning}><span className="font-semibold">Warning: </span>{warning}</li>)}
        </ul>
      ) : null}
    </section>
  );
}
