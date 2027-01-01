import { useEffect, useState } from "react";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { PanelReload } from "@/components/ui/panel-reload";
import { Select } from "@/components/ui/select";
import { TimeText } from "@/components/ui/time-text";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { getJournal, type JournalOrder } from "@/lib/api/execution-workflows.api";

const WINDOW_DAYS = 7;
/** The journal read returns at most this many orders, newest first. */
const READ_LIMIT = 100;

type RefusedBy = "Meridian" | "Broker";
export interface RefusedOrder { order: JournalOrder; by: RefusedBy; reason: string; duplicate: boolean }

const rowId = (order: JournalOrder) => `${order.orderId}:${order.attemptId ?? ""}`;

/** A broker report on the order means it reached the broker; without one Meridian's own checks stopped it. */
export function describeRefusal(order: JournalOrder): RefusedOrder {
  const by: RefusedBy = order.events.some((event) => event.report) ? "Broker" : "Meridian";
  const refusals = order.events.filter((event) => event.kind === "Rejected" || event.kind === "DuplicateSubmission");
  const reason = refusals.map((event) => event.report?.rejectReason || event.detail).filter(Boolean).at(-1);
  return { order, by, reason: reason ?? "No reason recorded", duplicate: order.events.some((event) => event.kind === "DuplicateSubmission") };
}

/** What the detail pane says about the selected refusal. It speaks for this attempt only: an order ID can be used again. */
export function refusedOrderNote({ order, by, duplicate }: RefusedOrder): string {
  if (duplicate) return `Refused copy of order ${order.orderId}. The original order with this ID is separate and may still be working. The timeline below is for the refused copy; the journey also shows the original.`;
  return `Refused order ${order.orderId}. ${by === "Broker" ? "The broker refused it." : "This attempt was never sent to the broker."} If the ID was used again, the journey below also shows that order.`;
}

/** Orders that were refused recently. They never join the open orders or fills, so they are opened from here. */
export function RefusedOrdersPanel({ accountId, selected, onSelect, detailPanelId }: {
  accountId: string; selected: RefusedOrder | null; onSelect: (refused: RefusedOrder) => void; detailPanelId: string;
}) {
  const [read, setRead] = useState<{ accountId: string; from: string; orders?: JournalOrder[]; error?: string } | null>(null);
  const [revision, setRevision] = useState(0);
  const [by, setBy] = useState<RefusedBy | "">("");
  useEffect(() => {
    const controller = new AbortController();
    const from = new Date(Date.now() - WINDOW_DAYS * 86_400_000).toISOString();
    getJournal(accountId, { status: "Rejected", from }, { signal: controller.signal }).then((orders) => {
      if (!controller.signal.aborted) setRead({ accountId, from, orders });
    }).catch((reason: unknown) => {
      if (!controller.signal.aborted) setRead({ accountId, from, error: reason instanceof Error ? reason.message : "Refused orders could not be read." });
    });
    return () => controller.abort();
  }, [accountId, revision]);

  const current = read?.accountId === accountId ? read : null;
  const refused = (current?.orders ?? []).map(describeRefusal);
  const rows = by ? refused.filter((row) => row.by === by) : refused;
  const capped = refused.length >= READ_LIMIT;

  return <Card className="panel-surface" role="region" aria-label="Refused orders">
    <CardHeader>
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <CardTitle className="text-base">Refused orders</CardTitle>
          <CardDescription className="mt-1">Select one to see its timeline and the rule that stopped it.</CardDescription>
        </div>
        <PanelReload reload={() => setRevision((value) => value + 1)} failed={Boolean(current?.error)} what="refused orders" />
      </div>
    </CardHeader>
    <CardContent className="space-y-3">
      {!current ? <p role="status">Loading refused orders…</p> : null}
      {current?.error ? <p role="alert">Refused orders unavailable: {current.error}</p> : null}
      {current?.orders ? <>
        <div className="flex flex-wrap items-end gap-3 text-xs">
          <label className="grid gap-1">Refused by
            <Select aria-label="Refused by filter" value={by} onChange={(event) => setBy(event.target.value as RefusedBy | "")}>
              <option value="">Anyone</option><option value="Meridian">Meridian checks</option><option value="Broker">The broker</option>
            </Select>
          </label>
          <p role="status" className="text-muted-foreground">
            {capped ? `The newest ${refused.length} refusals` : `${refused.length} refused`} in the last {WINDOW_DAYS} days, since <TimeText value={current.from} precision="minute" />.
            {by ? ` ${rows.length} shown.` : ""}
          </p>
        </div>
        <TableWorkbench workbenchId="trading-refused-orders" sourceKey={accountId}
          sourceDescription={`Refused orders kept in the execution journal for this account in the last ${WINDOW_DAYS} days, newest first, at most ${READ_LIMIT}.`}
          completePopulation={!capped && !by} getSearchText={(row) => `${row.order.orderId} ${row.order.symbol} ${row.order.side} ${row.reason}`}
          ariaLabel="Refused orders" emptyText={by ? "No refusals match this filter." : `No refused orders are kept from the last ${WINDOW_DAYS} days.`}
          rows={rows} getRowId={(row) => rowId(row.order)}
          getRowSelectAriaLabel={(row) => `Open refused order ${row.order.orderId}, ${row.order.symbol}`}
          getRowAriaControls={() => detailPanelId}
          getRowAriaExpanded={(row) => !!selected && rowId(selected.order) === rowId(row.order)}
          selectedRowId={selected ? rowId(selected.order) : null}
          onRowSelect={onSelect}
          columns={[
            { id: "when", label: "Refused", className: "whitespace-nowrap", render: (row) => <TimeText value={row.order.updatedAt} precision="second" />, exportValue: (row) => row.order.updatedAt },
            { id: "order", label: "Order", className: "font-mono", render: (row) => row.order.orderId, exportValue: (row) => row.order.orderId },
            { id: "symbol", label: "Symbol", render: (row) => row.order.symbol, exportValue: (row) => row.order.symbol },
            { id: "side", label: "Side", render: (row) => row.order.side, exportValue: (row) => row.order.side },
            { id: "quantity", label: "Quantity", align: "right", className: "tabular-nums", render: (row) => row.order.quantity, exportValue: (row) => row.order.quantity },
            { id: "by", label: "Refused by", render: (row) => row.by === "Broker" ? "The broker" : "Meridian checks", exportValue: (row) => row.by },
            { id: "reason", label: "Reason", render: (row) => <span className="whitespace-normal">{row.reason}</span>, exportValue: (row) => row.reason }
          ]} />
      </> : null}
    </CardContent>
  </Card>;
}
