import { useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { workstationRouteWithQuery } from "@/lib/workspace";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { PanelReload } from "@/components/ui/panel-reload";
import { TimeText } from "@/components/ui/time-text";
import { getOrderTimeline } from "@/lib/api/execution-workflows.api";
import type { OrderBooking, OrderTimeline, OrderTimelineStep } from "@/types/order-timeline";

const STAGE_LABELS: Record<string, string> = {
  Intent: "Intent",
  Controls: "Pre-trade controls",
  Approval: "Approval",
  Submission: "Submission",
  BrokerAcknowledgement: "Broker acknowledgement",
  Fills: "Fills",
  Booking: "Booking"
};

const STATUS_LABELS: Record<string, string> = {
  Recorded: "Recorded",
  InProgress: "In progress",
  Refused: "Refused",
  Failed: "Failed",
  Unknown: "Outcome unknown",
  NotRecorded: "No evidence retained",
  NotApplicable: "Not applicable",
  NotChecked: "Not checked here"
};

// The booking stage answers "is it in the ledger", so it uses its own words for the shared statuses.
const BOOKING_STATUS_LABELS: Record<string, string> = {
  Recorded: "Booked",
  InProgress: "Waiting to be posted",
  Failed: "Posting failed",
  NotRecorded: "Not booked",
  NotChecked: "Not checked"
};

const FILL_BOOKING_LABELS: Record<string, string> = {
  Booked: "Booked",
  HandedOff: "Waiting to be posted",
  Failed: "Posting failed",
  NotBooked: "Not booked",
  NotChecked: "Not checked"
};

export const OUTCOME_LABELS: Record<string, string> = {
  OutcomeUnknown: "Outcome unknown at broker",
  RefusedBeforeDispatch: "Refused before dispatch",
  NotRecorded: "Status not recorded",
  PendingNew: "Sent, not yet acknowledged",
  Accepted: "Working",
  PartiallyFilled: "Partially filled",
  Filled: "Filled",
  PendingCancel: "Cancellation requested",
  Cancelled: "Cancelled",
  Rejected: "Rejected",
  Expired: "Expired",
  AwaitingApproval: "Awaiting approval"
};

function StepMarker({ status }: { status: string }) {
  // Shape and text carry the state; colour is never the only cue.
  const glyph = status === "Recorded" ? "●" : status === "Unknown" ? "?" : status === "Refused" || status === "Failed" ? "✕" : status === "InProgress" ? "◐" : "○";
  return <span aria-hidden="true" className="absolute -left-[1.45rem] top-0.5 w-3 text-center font-mono text-xs">{glyph}</span>;
}

function Step({ step }: { step: OrderTimelineStep }) {
  const label = STAGE_LABELS[step.stage] ?? step.stage;
  const status = (step.stage === "Booking" ? BOOKING_STATUS_LABELS[step.status] : undefined) ?? STATUS_LABELS[step.status] ?? step.status;
  const emphasis = step.status === "Unknown" || step.status === "Refused" || step.status === "Failed";
  return <li className="relative" data-stage={step.stage} data-status={step.status}>
    <StepMarker status={step.status} />
    <div className="flex flex-wrap items-baseline gap-x-2">
      <span className="font-medium">{label}</span>
      <span className={emphasis ? "text-xs font-semibold text-foreground" : "text-xs text-muted-foreground"}>{status}</span>
      {step.at ? <span className="text-xs tabular-nums text-muted-foreground"><TimeText value={step.at} precision="second" /></span> : null}
    </div>
    <p className="text-xs text-muted-foreground">{step.detail}</p>
  </li>;
}

/** How each fill stands in the ledger. Only a posted entry that is still in effect reads as booked. */
function FillBookings({ booking, orderId }: { booking: OrderBooking; orderId: string }) {
  return <section aria-label="Fill booking" className="space-y-1">
    <p className="text-xs font-semibold">Fills in the ledger</p>
    <p className="text-xs tabular-nums text-muted-foreground">
      {booking.bookedQuantity} booked · {booking.unbookedQuantity == null ? "not booked: unknown" : `${booking.unbookedQuantity} not booked`}
    </p>
    <DenseDataTable rows={booking.fills} getRowId={(fill) => fill.fillId ?? `rest:${fill.quantity}`} maxVisibleRows={20}
      ariaLabel={`Fill booking for ${orderId}`} emptyText="No fill was found."
      columns={[
        { id: "quantity", label: "Quantity", align: "right", className: "tabular-nums", render: (fill) => fill.quantity },
        { id: "status", label: "Ledger", render: (fill) => FILL_BOOKING_LABELS[fill.status] ?? fill.status },
        { id: "detail", label: "Detail", render: (fill) => <span className="whitespace-normal">{fill.detail}</span> },
        { id: "entries", label: "Journal entry", render: (fill) => fill.entries.length === 0 ? "None" : <ul>{fill.entries.map((entry) => <li key={entry.journalEntryId}>
          <Link className="break-all font-mono underline underline-offset-4" to={workstationRouteWithQuery("accountingJournalEntryDetail", { journalEntryId: entry.journalEntryId, periodId: entry.periodId })}>{entry.journalEntryId}</Link>
          {entry.reversedBy ? " (reversed)" : ""}
        </li>)}</ul> }
      ]} />
  </section>;
}

/**
 * One order's retained life, read from the shared server timeline: intent, controls, approval,
 * submission, broker acknowledgement, fills and booking. When the broker outcome is not
 * established, the outcome reads "Outcome unknown at broker" and is never shown as finished.
 */
export function OrderTimelinePanel({ accountId, orderId, attemptId }: { accountId: string; orderId: string; attemptId?: string }) {
  const [read, setRead] = useState<{ key: string; timeline?: OrderTimeline; error?: string } | null>(null);
  const [revision, setRevision] = useState(0);
  const key = `${accountId}:${orderId}:${attemptId ?? ""}`;
  useEffect(() => {
    const controller = new AbortController();
    let current = true;
    getOrderTimeline(accountId, orderId, { signal: controller.signal }, attemptId).then((timeline) => {
      if (current) setRead({ key, timeline });
    }).catch((error: unknown) => {
      if (current) setRead({ key, error: error instanceof Error ? error.message : "Order timeline unavailable." });
    });
    return () => { current = false; controller.abort(); };
  }, [accountId, orderId, attemptId, key, revision]);
  const scoped = read?.key === key ? read : null;
  const timeline = scoped?.timeline;
  const unknown = timeline?.outcome === "OutcomeUnknown";

  return <Card aria-label={`Order timeline for ${orderId}`}>
    <CardHeader>
      <div className="flex items-start justify-between gap-2">
        <CardTitle className="text-base">Order timeline · {orderId}</CardTitle>
        <PanelReload reload={() => setRevision((value) => value + 1)} failed={Boolean(scoped?.error)} what="the order timeline" />
      </div>
      <CardDescription>What the kept records establish, from intent to booking. Reading it changes nothing.</CardDescription>
    </CardHeader>
    <CardContent className="space-y-3 text-sm">
      {!scoped ? <p role="status">Loading the order timeline…</p> : null}
      {scoped?.error ? <p role="alert">Order timeline unavailable: {scoped.error}. Nothing is known from this view about the order's outcome.</p> : null}
      {timeline ? <>
        <div role={unknown ? "alert" : "status"} className={unknown ? "rounded-md border border-border px-3 py-2" : undefined}>
          <p className="font-semibold">{OUTCOME_LABELS[timeline.outcome] ?? timeline.outcome}</p>
          <p className="text-xs text-muted-foreground">{timeline.outcomeDetail}</p>
          {unknown ? <p className="mt-1 text-xs">Do not resend this order. Check it at the broker, then reconcile it from "Orders awaiting broker evidence" on this page.</p> : null}
        </div>
        <p className="text-xs tabular-nums text-muted-foreground">
          {timeline.side} {timeline.quantity} {timeline.symbol} · filled {timeline.filledQuantity} · read <TimeText value={timeline.asOf} precision="second" />
        </p>
        <ol className="space-y-2 border-l border-border pl-5" aria-label={`Stages for ${orderId}`}>
          {timeline.steps.map((step) => <Step key={step.stage} step={step} />)}
        </ol>
        {timeline.booking ? <FillBookings booking={timeline.booking} orderId={orderId} /> : null}
        {timeline.unresolved.length > 0 ? <section aria-label="Still open">
          <p className="text-xs font-semibold">Still open</p>
          <ul className="list-disc pl-5 text-xs">{timeline.unresolved.map((item) => <li key={item}>{item}</li>)}</ul>
        </section> : null}
      </> : null}
    </CardContent>
  </Card>;
}
