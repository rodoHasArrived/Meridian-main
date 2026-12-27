import { useEffect, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { Input } from "@/components/ui/input";
import { changeBrokerRefresh, orderIntents, reviewBrokerLinks, type BrokerageReview, type OrderIntent } from "@/lib/api/brokerage-refresh.api";
import { formatTimestamp } from "@/lib/format";

type ChangeTime = (account: BrokerageReview, time: string | null) => void;

function Schedule({ row, change, busy }: { row: BrokerageReview; change: ChangeTime; busy: boolean }) {
  const { schedule } = row;
  const [time, setTime] = useState(schedule.utcTime ?? "");
  return <div className="grid min-w-44 gap-1">
    <span>{schedule.utcTime ? schedule.utcTime + " UTC daily" : "Off"}</span>
    {schedule.utcTime && schedule.owner && <span className="break-all">Owner · {schedule.owner}</span>}
    {schedule.nextAt && <span>Next · {formatTimestamp(schedule.nextAt)}</span>}
    {schedule.attemptedAt && <span>Last attempt · {formatTimestamp(schedule.attemptedAt)}</span>}
    {schedule.outcome && <span>{schedule.outcome}</span>}
    {row.canSchedule && <details>
      <summary className="cursor-pointer underline underline-offset-4">{schedule.utcTime ? "Edit time" : "Set daily time"}</summary>
      <label className="mt-2 block">Time in UTC
        <Input aria-label={"Daily UTC time for " + row.name} type="time" step={60} value={time} disabled={busy}
          onChange={event => setTime(event.target.value)} />
      </label>
      <p className="my-1 text-xs text-muted-foreground">Saving makes you the owner of this read.</p>
      <Button onClick={() => change(row, time)} disabled={busy || !time} size="sm">Save time</Button>
    </details>}
    {row.canDisable && schedule.utcTime && <Button size="sm" variant="outline" disabled={busy}
      aria-label={"Stop daily refresh for " + row.name} onClick={() => change(row, null)}>Stop daily refresh</Button>}
  </div>;
}

const columns = (change: ChangeTime, busy: boolean): DenseDataTableColumn<BrokerageReview>[] => [
  { id: "account", label: "Linked account", rowHeader: true, render: row => <>
    {row.name}<span className="block font-normal">{row.providerId} · {row.externalAccountSuffix}</span>
    <span className="block break-all font-normal text-muted-foreground">{row.connectionId ?? "Default connection"} · {row.environment ?? "Environment unknown"}</span>
  </> },
  { id: "daily", label: "Portfolio refresh", render: row => <Schedule key={row.schedule.revision ?? row.linkId}
    row={row} change={change} busy={busy} /> },
  { id: "terms", label: "Order terms", render: ({ order }) => <div className="grid min-w-44 gap-1">
    <strong>{order.state}</strong>
    <span>Declared · {order.declared ?? "Unknown"}</span>
    <span>Setup · {order.configured ?? "Unknown"}</span>
    <span>{order.reported ?? "No broker report for this link"}</span>
    {order.reportedAt && <span className="text-muted-foreground">{formatTimestamp(order.reportedAt)}</span>}
    {order.reasons.map(reason => <span key={reason}>{reason}</span>)}
  </div> },
  { id: "impact", label: "If disconnected", render: row => <ul className="min-w-32 list-disc space-y-1 pl-4">
    {row.dependencies.map(item => <li key={item}>{item}</li>)}
  </ul> }
];

export function BrokerageRefresh() {
  const [intent, setIntent] = useState<OrderIntent>("equity");
  const [rows, setRows] = useState<BrokerageReview[] | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");
  const controller = useRef<AbortController | null>(null);
  useEffect(() => () => controller.current?.abort(), []);

  async function load(next: OrderIntent, change?: { row: BrokerageReview; time: string | null }) {
    if (busy) return;
    controller.current?.abort();
    const request = new AbortController();
    controller.current = request;
    setError("");
    setNotice("");
    setIntent(next);
    setBusy(true);
    if (!change) setRows(null);
    let saved = false;
    try {
      if (change) {
        await changeBrokerRefresh(change.row, change.time);
        if (request.signal.aborted) return;
        saved = true;
        setNotice(change.row.name + (change.time ? " will refresh daily at " + change.time + " UTC." : " daily refresh stopped."));
      }
      const data = await reviewBrokerLinks(next, request.signal);
      if (!request.signal.aborted) setRows(data);
    } catch {
      if (request.signal.aborted) return;
      setRows(null);
      setError(change && !saved ? "The schedule change is unconfirmed. Refresh and check the current link and time before trying again."
        : "Broker links could not be loaded. Check your account access and try again.");
    } finally {
      if (!request.signal.aborted) setBusy(false);
    }
  }

  return <section aria-label="Broker link review" className="grid gap-3 border-t border-border pt-3 text-sm">
    <div className="flex flex-wrap items-center gap-3">
      <Button size="sm" variant="outline" disabled={busy} onClick={() => void load(intent)}>
        {rows || error ? "Refresh broker links" : "Review broker links"}
      </Button>
      {rows && <label className="flex flex-wrap items-center gap-2">Compare terms for
        <Select value={intent}
          disabled={busy} onChange={event => void load(event.target.value as OrderIntent)}>
          {Object.entries(orderIntents).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
        </Select>
      </label>}
    </div>
    {busy && <p role="status">Checking broker links…</p>}
    {error && <p role="alert">{error}</p>}
    {notice && <p role="status">{notice}</p>}
    {rows && <>
      <p className="text-muted-foreground">Compare saved broker reports and see which reads depend on each connection. Account routing and permissions require order preflight. This view cannot authorize or route orders.</p>
      <DenseDataTable rows={rows} columns={columns((row, time) => void load(intent, { row, time }), busy)}
        ariaLabel="Daily refresh and broker terms" getRowId={row => row.accountId} maxVisibleRows={null}
        emptyText="No active broker links are visible for your accounts." />
    </>}
  </section>;
}
