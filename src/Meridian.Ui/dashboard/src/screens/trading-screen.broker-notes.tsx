import { useCallback, useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TimeText } from "@/components/ui/time-text";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { describeApiError } from "@/lib/api-errors";
import { getBrokerNotes, recordBrokerNote, utcInputToInstant } from "@/lib/api/execution-operator-notes.api";
import type { BrokerNoteSource, BrokerOutcomeNotes, TradingBrokerageOrderAwaitingEvidence } from "@/types";

const SOURCE_LABELS: Record<string, string> = { Phone: "By phone", Portal: "On the broker's portal" };

/**
 * What the broker said about an order whose outcome is unknown. A note is the operator's word, not
 * broker evidence: the order stays in the list above and trading stays blocked until the broker's own
 * answer is synchronized.
 */
export function BrokerNotes({ accountId, orders }: { accountId: string; orders: TradingBrokerageOrderAwaitingEvidence[] }) {
  const [read, setRead] = useState<{ accountId: string; notes?: BrokerOutcomeNotes; error?: string } | null>(null);
  const [chosen, setChosen] = useState("");
  const [source, setSource] = useState<BrokerNoteSource>("Phone");
  const [observedAt, setObservedAt] = useState("");
  const [text, setText] = useState("");
  const [saving, setSaving] = useState(false);
  const [outcome, setOutcome] = useState<{ tone: "status" | "alert"; text: string } | null>(null);
  const orderId = orders.some((order) => order.orderId === chosen) ? chosen : orders.length === 1 ? orders[0]!.orderId : "";

  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      const notes = await getBrokerNotes(accountId, { signal });
      if (!signal?.aborted) setRead({ accountId, notes });
    } catch (reason) {
      if (!signal?.aborted) setRead({ accountId, error: describeApiError(reason, "Broker notes could not be read.").summary });
    }
  }, [accountId]);
  useEffect(() => {
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [load]);

  async function save() {
    const at = utcInputToInstant(observedAt);
    if (!at) return;
    setSaving(true);
    setOutcome(null);
    try {
      await recordBrokerNote({ accountId, orderId, source, observedAt: at, text: text.trim() });
      setText("");
      setOutcome({ tone: "status", text: `Note added to ${orderId}. The order is still unresolved.` });
      await load();
    } catch (reason) {
      setOutcome({ tone: "alert", text: describeApiError(reason, "The note was not saved.").summary });
    } finally {
      setSaving(false);
    }
  }

  const current = read?.accountId === accountId ? read : null;
  const missing = !orderId ? "Choose an order." : !observedAt ? "Enter when the broker said it." : !text.trim() ? "Enter what the broker said." : null;
  return <section aria-label="Broker notes for unresolved orders" className="mt-3 space-y-3 text-xs">
    <h5 className="font-semibold">What the broker said</h5>
    <p className="text-muted-foreground">Keep a note of a call or what the portal shows. A note does not settle the order or lift the trading block.</p>
    {orders.length > 0 ? <form className="flex flex-wrap items-end gap-3" onSubmit={(event) => { event.preventDefault(); void save(); }}>
      <label className="grid gap-1">Order
        <Select value={orderId} onChange={(event) => setChosen(event.target.value)}>
          <option value="">Choose an order</option>
          {orders.map((order) => <option key={order.orderId} value={order.orderId}>{order.symbol} {order.side} · {order.orderId}</option>)}
        </Select>
      </label>
      <label className="grid gap-1">How you heard
        <Select value={source} onChange={(event) => setSource(event.target.value as BrokerNoteSource)}>
          {Object.entries(SOURCE_LABELS).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
        </Select>
      </label>
      <label className="grid gap-1">When (UTC)<Input type="datetime-local" value={observedAt} onChange={(event) => setObservedAt(event.target.value)} /></label>
      <label className="grid min-w-[16rem] flex-1 gap-1">What the broker said
        <Input maxLength={1000} value={text} onChange={(event) => setText(event.target.value)} />
      </label>
      <Button type="submit" size="sm" variant="outline" disabled={saving || missing !== null} disabledReason={missing} busy={saving} busyLabel="Saving…">Add note</Button>
    </form> : null}
    {outcome ? <p role={outcome.tone}>{outcome.text}</p> : null}
    {!current ? <p role="status">Loading broker notes…</p> : null}
    {current?.error ? <p role="alert">{current.error}</p> : null}
    {current?.notes ? <>
      <DenseDataTable rows={current.notes.notes} getRowId={(note) => note.auditId} maxVisibleRows={20} ariaLabel="Broker notes"
        emptyText="No notes are kept for this account."
        columns={[
          { id: "observed", label: "Broker said it", className: "whitespace-nowrap", render: (note) => <TimeText value={note.observedAt} precision="minute" /> },
          { id: "order", label: "Order", className: "font-mono", render: (note) => note.orderId },
          { id: "source", label: "How", render: (note) => SOURCE_LABELS[note.source] ?? note.source },
          { id: "text", label: "What was said", render: (note) => <span className="whitespace-pre-wrap">{note.text}</span> },
          { id: "actor", label: "Noted by", render: (note) => <>{note.actor}, <TimeText value={note.recordedAt} precision="minute" /></> }
        ]} />
      {current.notes.hasMore ? <p>Older notes are in the audit trail.</p> : null}
    </> : null}
  </section>;
}
